using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using SwordUnlock.Core;

int pass = 0, fail = 0; object gate = new();
void Check(bool ok, string name) { lock (gate!) { if (ok) pass++; else { fail++; Console.WriteLine("FAIL  " + name); } } }
void Throws(Action a, string name) { try { a(); Check(false, name); } catch (Exception) { Check(true, name); } }
string repo = args.Length > 0 ? args[0] : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
byte[] F(string p) => File.ReadAllBytes(Path.Combine(repo, "firmware", p));
var pl = new Payloads(F("samg55/capscan.bin"), F("samg55/hook.bin"), F("samg55/rftap_hook.bin"), F("samg55/rfpace_hook.bin"), F("samg55/bmvrc_hook.bin"), F("nrf52832/nrfscan.bin"), F("nrf52832/nrf_hook.bin"), F("attiny1617/attiny1617_capsense_64p.bin"));

JsonObject Cfg(string role, string model, string sn, string fw = "{\"trackpad_z_on\":1400}") => WatchmanConfig.Parse($$"""
 {"device_serial_number":"{{sn}}","tracked_controller_role":"{{role}}","model_number":"{{model}}","lighthouse_config":{"x":[0.123456789012345678]},
  "imu":{"plus_x":[-0.21936,-0.10911,0.96952],"plus_z":[0.97564,-0.02111,0.21836],"acc_bias":[0.1,0,0],"acc_scale":[1,1,1],"gyro_bias":[0,0,0]},"firmware_config":{{fw}}}
 """);

void Patcher()
{
    var vr = SteamVr.Locate();
    if (vr is null) { Console.WriteLine("SKIP  patcher vs reference (no SteamVR)"); return; }
    byte[] app = vr.Firmware(FirmwarePatcher.AppFile), radio = vr.Firmware(FirmwarePatcher.RadioFile);
    byte[] refFw = F("samg55/watchmanv3_app_20181109_capscan.fw"), mine = FirmwarePatcher.BuildAppFw(app, pl);
    Check(FirmwarePatcher.Inflate(refFw[..^56]).AsSpan().SequenceEqual(FirmwarePatcher.BuildAppRaw(app, pl)), "main image equals the hardware-verified build");
    Check(FirmwarePatcher.Inflate(mine[..^56]).AsSpan().SequenceEqual(FirmwarePatcher.BuildAppRaw(app, pl)), "main .fw round trips");
    var a = mine.AsSpan(mine.Length - 56); var b = refFw.AsSpan(refFw.Length - 56);
    Check(a[..8].SequenceEqual(b[..8]) && a[16..].SequenceEqual(b[16..]) && BitConverter.ToUInt32(a[8..]) == mine.Length - 56 && BitConverter.ToUInt32(a[12..]) == FirmwarePatcher.Crc32(mine.AsSpan(0, mine.Length - 56)), "main .fw footer");
    Check(F("nrf52832/watchmanv3_module_nrfscan_raw.bin").AsSpan().SequenceEqual(FirmwarePatcher.BuildRadio(radio, pl)), "radio image equals the hardware-verified build byte for byte");
    FirmwarePatcher.VerifyStockApp(vr.Firmware(FirmwarePatcher.StockAppFile));
    app[1000] ^= 1; Throws(() => FirmwarePatcher.BuildAppRaw(app, pl), "altered stock main image refused");
    radio[1000] ^= 1; Throws(() => FirmwarePatcher.BuildRadio(radio, pl), "altered stock radio image refused");
}

void Policy()
{
    var r = Cfg("right_hand", "Pimax Right", "LHR-TEST0001");
    var s = Safety.ApplySafeConfig(r, HoverMode.Software);
    Check(!Safety.GuardApplied(r) && Safety.GuardApplied(s) && Safety.GuardApplied(WatchmanConfig.Parse(WatchmanConfig.ToText(s))), "guard detected before and after a round trip");
    Check(WatchmanConfig.ToText(s).Contains("0.123456789012345678"), "calibration digits survive exactly");
    Safety.AssertUploadable(s, "LHR-TEST0001", Hand.Right); Check(true, "own config accepted");
    Throws(() => Safety.AssertUploadable(s, "LHR-TEST0001", Hand.Left), "opposite hand refused");
    Throws(() => Safety.AssertUploadable(s, "LHR-TEST0002", Hand.Right), "other serial refused");
    Throws(() => Safety.AssertUploadable(r, "LHR-TEST0001", Hand.Right), "config without guard refused");
    foreach (var (k, v) in new (string, JsonNode)[] { ("charge_voltage_limit_mv", 4400), ("trigger", true), ("debug", false), ("charge_current_ma", 1024) })
    { var c = Safety.ApplySafeConfig(r, HoverMode.Software); c["firmware_config"]![k] = v; Throws(() => Safety.AssertUploadable(c, "LHR-TEST0001", Hand.Right), $"unsafe {k} refused"); }
    Check(WatchmanConfig.HandOf(Cfg("left_hand", "Pimax Right", "x")) == Hand.Unknown, "contradictory hand is unknown");
    Throws(() => Safety.AssertBattery(new(3449, 1, 20, 400, "")), "3449 mV blocked"); Safety.AssertBattery(new(3450, 1, 20, 400, ""));
    Check(Enum.GetNames<Safety.FlashTarget>().Length == 2 && Enum.GetValues<Safety.FlashTarget>().All(t => !string.Join(' ', Safety.FlashArgs("LHR-X", t, "f")).Contains("bootloader")), "bootloader target cannot be expressed");
    Throws(() => Safety.FlashArgs("", Safety.FlashTarget.Application, "f"), "flash without serial refused");
    Throws(() => Safety.BoardRevisionArgs("0x12345678"), "unknown HWID refused");
    // Recovery against scripted USB: each entry is (seconds, in bootloader, normal) and starts after a command; the last one lasts.
    (string sent, string result) Recover((double s, int boot, int normal) before, params (double s, int boot, int normal)[][] after)
    {
        var sent = new List<string>(); double t = 0; (double s, int boot, int normal)[] now = [before];
        (int, int) Usb() { double left = t; foreach (var x in now) { if (left < x.s) return (x.boot, x.normal); left -= x.s; } return (now[^1].boot, now[^1].normal); }
        string r; try { r = Recovery.Run(a => { sent.Add(string.Join(' ', a)); now = after[sent.Count - 1]; t = 0; }, Usb, ms => t += ms / 1000.0, _ => { }).ToString(); } catch (Exception e) when (e is IOException or InvalidOperationException) { r = e.GetType().Name; }
        return (string.Join(',', sent), r);
    }
    (double, int, int) boot = (2, 1, 0), gone = (4, 0, 0), up = (9, 0, 1);
    Check(Recover(boot, [boot, gone, up, (2.5, 0, 0), up]) == ("-Rw3", "Restarted"), "recovery: a restart that comes and goes writes nothing");
    Check(Recover(boot, [boot, gone, boot], [boot, gone, up]) == ("-Rw3,-Bw3 0x81020006", "IdWritten"), "recovery: hardware ID written once, only after the bootloader is back");
    Check(Recover(boot, [boot, gone]) == ("-Rw3", "IOException") && Recover(boot, [.. Enumerable.Repeat(new[] { gone, up, boot }, 10).SelectMany(x => x)]) == ("-Rw3", "IOException"), "recovery: missing or endlessly restarting controller gets no write");
    Check(Recover((9, 2, 0)) == ("", "InvalidOperationException") && Recover((9, 1, 1)) == ("", "InvalidOperationException") && Recover(boot, [boot, (9, 2, 0)]) == ("-Rw3", "InvalidOperationException"), "recovery: refuses when a second controller is attached");
    Check(Recover(boot, [boot], [boot, gone, boot]) == ("-Rw3,-Bw3 0x81020006", "IOException"), "recovery: never writes twice");
    foreach (string c in new[] { "set_gpio_level PA20 low", "set_gpio_mode PA5 none out", "flash_reset", "user_flash", "wdt", "audio rf 5 8 60000", "audio rf 3 5 6", "info\rwdt", "audio peek 0x00000000 32", "audio peek 0x2001ae 4", "audio f 1", "audio g extra", "audio info extra", "shutdown" }) Check(!DebugShell.IsAllowed(c), $"blocked: {c}");
    // Damaged pieces are erased before Enter, so the controller only ever runs commands we meant.
    var early = new EchoShell(i => i is 0 or 4); using (var sh = new DebugShell(early)) { string t = sh.Send("audio peek 0x2001aef4 32"); Check(t.Contains("ok audio peek 0x2001aef4 32") && early.Ran.Where(DebugShell.IsAllowed).SequenceEqual(["audio peek 0x2001aef4 32"]) && early.Ran.All(x => x.Length == 4 || DebugShell.IsAllowed(x)) && sh.Garbled == 2, "a damaged line is erased and sent again"); }
    var late = new EchoShell(i => i == 1); using (var sh = new DebugShell(late)) Check(sh.Send("audio rf 13 1 0").Contains("ok audio rf 13 1 0") && late.Ran.Count == 2, "a damaged last piece is repeated for reads");
    var once = new EchoShell(i => i == 3); using (var sh = new DebugShell(once)) { sh.Send("audio rf 20 128 0"); Check(once.Ran.Count == 1, "a write is never repeated blindly"); }
    var tail = new EchoShell(i => i == 2); using (var sh = new DebugShell(tail)) { sh.Send("audio rf 20 128 0"); Check(tail.Ran.Count(x => x.StartsWith("audio")) == 1 && tail.Ran[^1] == "audio rf 20 128 0", "a write is checked in full before Enter"); }
    var hopeless = new EchoShell(i => true); using (var sh = new DebugShell(hopeless)) Check(sh.Send("audio rf 20 128 0") == "" && !hopeless.Ran.Any(DebugShell.IsAllowed) && DebugShell.LineLength("ek\r\nUnknown\r\n# au") == 2 && DebugShell.LineLength("ek\r\nUnknown capscan") == 0, "nothing runs when the line never arrives intact");
    foreach (string c in new[] { "info", "audio", "audio info", "audio f", "audio g", "audio p", "audio rf 13 1 0", "audio rf 20 128 0", "audio peek 0x2001aef4 32" }) Check(DebugShell.IsAllowed(c), $"allowed: {c}");
}

void Parsing()
{
    var c = ShellQueries.ParseConfig(" 33: trigger                         \t(0xc3afd061) = 0:13:26.863 FALSE\r\n 36: charge_voltage_limit_mv         \t(0xb7bcb271) = 0:13:26.867 4208.0\r\n  8: trigger_field_min  \t(0x5ef100fe) = 0:13:26.820 650 (0x0000028a)\r\n 35: debug (0x0addd94c) = TRUE\r\n");
    Check(c is { ChargeLimitMv: 4208, Trigger: false, Debug: true }, "config parser");
    var b = ShellQueries.ParseBattery("battery:\r\n0:1:2.3 \tstate of charge:    44 %\r\n \tvoltage:            3875 mv\r\n \taverage current:    -12 mA\r\n \texternal temp:      23.6 C\r\ncharger:\r\n \tconnected: yes\r\n \tstate:              fast charging\r\n");
    Check(b is { VoltageMv: 3875, Percent: 44, CurrentMa: -12, TempC: 23.6, Charger: "fast charging" }, "battery parser, 2018-11");
    var o = ShellQueries.ParseBattery("voltage_mv: 3978\ncurrent_ma: 403\ncharge_state: 63\ntemp: 25"); Check(o is { VoltageMv: 3978, Percent: 63, CurrentMa: 403 }, "battery parser, 2018-06");
    var f = ShellQueries.ParseFirmware("S/N: LHR-TEST0001\r\nHWID: 0x81020006 (MIRAGE_CONTROLLER)\r\nApp ver: 0x5be6196a 1541806442 / 2018-11-09 15:34:02 git: c76f6726\r\nRadio ver: 0x5a873a13 1518811667\r\nFPGA ver: 0x213 531\r\n");
    Check(f is { IsNov2018: true, HasNrfScan: true, Fpga: 531, Hwid: "0x81020006" }, "firmware parser");
    // RSTC_SR parsing from `audio info` (present on updated capscan, absent on legacy capscan v1).
    var rWdt = ShellQueries.ParseResetCause("CAPSCAN v1 | MCLK=120 MHz\r\nRSTC_SR=0x00000201 (rsttyp=2)\r\n# ");
    var rGen = ShellQueries.ParseResetCause("RSTC_SR=0x00010000 (rsttyp=0)\n");
    var rBare = ShellQueries.ParseResetCause("RSTC_SR=0x301\n");
    var rNone = ShellQueries.ParseResetCause("CAPSCAN v1 | MCLK=120 MHz\r\nPIOA=0x00000000\r\n# ");
    Check(rWdt is { Raw: 0x00000201u, RstTyp: 2, Hex: "0x00000201", TypeName: "Watchdog" }
        && rGen is { Raw: 0x00010000u, RstTyp: 0, TypeName: "General" }
        && rBare is { Raw: 0x00000301u, RstTyp: 3, TypeName: "Software" }
        && rNone is null && ShellQueries.ParseResetCause("") is null, "RSTC_SR parser");
}

void CompactAndHealth()
{
    // 1. Exact firmware test vectors for compact `audio g` and `audio f` + CRC-8/SMBUS validation.
    const string vecG0 = "G 00 0000000000000000000000000000000000000000000000000000000000000000 c0";
    const string vecF0 = "F 00 0000000000000000000000000000000000000000000000000000000000000000 00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000 7f";
    const string vecG1 = "G 2a e803f9030a041b042c043d044e045f04700481049204a304b404c504d604e704 f3";
    const string vecF1 = "F 2a e803f9030a041b042c043d044e045f04700481049204a304b404c504d604e704 8084888c9094989ca0a4a8acb0b4b8bcc0c4c8ccd0d4d8dce0e4e8ecf0f4f8fc0004080c1014181c2024282c3034383c4044484c5054585c6064686c7074787c 01";
    const string vecP0 = "P 00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000 41";
    const string vecP1 = "P 8084888c9094989ca0a4a8acb0b4b8bcc0c4c8ccd0d4d8dce0e4e8ecf0f4f8fc0004080c1014181c2024282c3034383c4044484c5054585c6064686c7074787c 06";

    var g0 = CapLink.ParseCompactG(vecG0);
    Check(g0 is { Seq: 0 } && g0.Raw.Length == 16 && g0.Raw.All(v => v == 0), "compact audio g all-zero vector");
    var f0 = CapLink.ParseCompactF(vecF0);
    Check(f0 is { Seq: 0, Pad: { Length: 64 } } && f0.Raw.All(v => v == 0) && f0.Pad.All(v => v == 0), "compact audio f all-zero vector");
    var p0 = CapLink.ParseCompactP(vecP0);
    Check(p0 is { Length: 64 } && p0.All(v => v == 0), "compact audio p all-zero vector");
    var g1 = CapLink.ParseCompactG("audio g\r\n" + vecG1 + "\r\n# ");
    Check(g1 is { Seq: 0x2a } && Enumerable.Range(0, 16).All(i => g1.Raw[i] == 1000 + 17 * i), "compact audio g non-zero vector");
    var f1 = CapLink.ParseCompactF("audio f\r\n" + vecF1 + "\r\n# ");
    short[] expectedRawPad = [.. Enumerable.Range(0, 64).Select(i => (short)((i - 32) * 16))];
    short[] expectedRotPad = ShellQueries.RotateCirque(expectedRawPad);
    Check(f1 is { Seq: 0x2a, Pad: { Length: 64 } }
        && Enumerable.Range(0, 16).All(i => f1.Raw[i] == 1000 + 17 * i)
        && f1.Pad.SequenceEqual(expectedRotPad)
        && f1.Pad[0 * 8 + 7] == -512 && f1.Pad[7 * 8 + 0] == 496, "compact audio f non-zero vector + 90 deg CW pad restore");
    var p1 = CapLink.ParseCompactP("audio p\r\n" + vecP1 + "\r\n# ");
    Check(p1 is { Length: 64 } && p1.SequenceEqual(expectedRotPad) && CapLink.ParseCompactP(vecP1[..^2] + "07") is null && CapLink.ParseCompactP("P ERR\r\n# ") is null, "compact audio p non-zero vector + CRC rejection");

    // 2. CRC-8 rejection and malformed-line rejection.
    Check(CapLink.ParseCompactG(vecG1[..^2] + "f2") is null
        && CapLink.ParseCompactG(vecG1.Replace("e803", "e903")) is null
        && CapLink.ParseCompactG("ek" + vecG1) is null
        && CapLink.ParseCompactG(vecG1 + "0") is null
        && CapLink.ParseCompactG("G ERR\r\n# ") is null
        && CapLink.ParseCompactG("Unknown capscan cmd: g\r\n# ") is null, "compact audio g rejects bad CRC and damaged lines");
    Check(CapLink.ParseCompactF(vecF1[..^2] + "00") is null
        && CapLink.ParseCompactF(vecF1.Replace("8084", "8184")) is null
        && CapLink.ParseCompactF(vecF1.Replace("e803", "e903")) is null
        && CapLink.ParseCompactF("ek" + vecF1) is null
        && CapLink.ParseCompactF("F ERR\r\n# ") is null
        && CapLink.ParseCompactF("Unknown capscan cmd: f\r\n# ") is null, "compact audio f rejects bad CRC and damaged lines");

    // 3. Quantized int8 pad values (*4 -> int16) preserve noise filter & thumb hover thresholds.
    short[] stripes = [26, 72, 93, 93, 12, 22, -7, 12, -28, -44, -51, -55, -20, -26, -9, -2, 36, 94, 99, 91, 24, 36, 31, 2, -10, -50, -65, -49, -8, -16, -7, -4, 2, -36, -45, -47, 12, -14, -1, 8, 0, -64, -63, -69, 4, 2, 3, 6, 14, -38, -59, -33, 4, -12, -15, 10, 0, -58, -85, -59, 12, -20, -11, -4];
    short[] blob = [.. Enumerable.Range(0, 64).Select(i => (short)(230 * Math.Exp(-(Math.Pow(i / 8 - 3, 2) + Math.Pow(i % 8 - 4, 2)) / 5) - 15))];
    short[] QuantRoundTrip(short[] src) => [.. src.Select(v => (short)((sbyte)Math.Clamp(v / 4, -128, 127) * 4))];
    short[] qStripes = QuantRoundTrip(stripes), qBlob = QuantRoundTrip(blob);
    Check(PadView.Interference(qStripes) && !PadView.Interference(qBlob) && FingerModel.HoverZ(qStripes) < ThumbTracker.NearPad && FingerModel.HoverZ(qBlob) > 1000, "quantized int8*4 pad preserves interference filter and hover thresholds");

    // 4. End-to-end auto-detect, single-chunk audio f/g polling, CRC rejection, and capscan v1 fallback on SimController.
    var simV2 = new SimController { Compact = true, App = true, RstcSr = 0x00000201u };
    for (int i = 0; i < 64; i++) simV2.Pad[i] = expectedRawPad[i];
    using (var shV2 = new DebugShell(simV2))
    {
        var linkV2 = new CapLink(shV2) { Delay = _ => { } };
        Check(shV2.HasCapscan() && shV2.ReadResetCause() is { Raw: 0x00000201u, RstTyp: 2 }, "capscan v2 banner + audio info RSTC_SR");
        Check(linkV2.DetectCompact() && linkV2.CompactSupported == true, "capscan v2 compact capability detected");
        int w0 = simV2.WriteCount;
        var cf = linkV2.ReadPoll(wantPad: true);
        int writesF = simV2.WriteCount - w0;
        Check(cf is { Pad: { Length: 64 } } && cf.Raw[3] == 9003 && cf.Pad.SequenceEqual(expectedRotPad) && simV2.Commands[^1] == "audio f" && writesF == 1 && simV2.MaxChunk == 8, "hover ON uses single-chunk audio f (1 write, 0 chunk gap)");
        int w1 = simV2.WriteCount;
        var cg = linkV2.ReadPoll(wantPad: false);
        int writesG = simV2.WriteCount - w1;
        Check(cg is { Pad: null } && cg.Raw[3] == 9003 && simV2.Commands[^1] == "audio g" && writesG == 1, "hover OFF uses single-chunk audio g (1 write, 0 chunk gap)");
        int w2 = simV2.WriteCount;
        var cp = linkV2.ReadCompactP();
        int writesP = simV2.WriteCount - w2;
        Check(cp is { Length: 64 } && cp.SequenceEqual(expectedRotPad) && simV2.Commands[^1] == "audio p" && writesP == 1, "single-chunk audio p returns rotated pad in 1 write");
        simV2.InjectCompactCrcError = true;
        Check(linkV2.ReadPoll(wantPad: true) is null && linkV2.ReadPoll(wantPad: false) is null && linkV2.CompactSupported == true, "bad CRC rejected without disabling compact mode");
        simV2.InjectCompactCrcError = false;
        // Single-chunk RX echo garbles are retried transparently by DebugShell and never downgrade compact mode.
        int gBefore = shV2.Garbled;
        simV2.ScriptedReplies.Enqueue("ekaudio f\r\nUnknown Command\r\n# ");
        var retriedTopF = linkV2.ReadPoll(wantPad: true);
        simV2.ScriptedReplies.Enqueue("audio fek\r\nUnknown capscan cmd: fek\r\n# ");
        var retriedSubF = linkV2.ReadPoll(wantPad: true);
        simV2.ScriptedReplies.Enqueue("ekaudio g\r\nUnknown Command\r\n# ");
        var retriedTopG = linkV2.ReadPoll(wantPad: false);
        simV2.ScriptedReplies.Enqueue("audio gek\r\nUnknown capscan cmd: gek\r\n# ");
        var retriedSubG = linkV2.ReadPoll(wantPad: false);
        Check(retriedTopF is { Pad: { Length: 64 } } && retriedSubF is { Pad: { Length: 64 } }
            && retriedTopG is { Pad: null } && retriedSubG is { Pad: null }
            && shV2.Garbled == gBefore + 4 && linkV2.CompactSupported == true, "transient single-chunk RX echo garbles retry cleanly without dropping frames");
        // Even if every retry attempt is garbled, CapLink returns null without downgrading compact mode.
        for (int k = 0; k < 5; k++) simV2.ScriptedReplies.Enqueue("ekaudio f\r\nUnknown Command\r\n# ");
        var allGarbled = linkV2.ReadPoll(wantPad: true);
        Check(allGarbled is null && linkV2.CompactSupported == true
            && !CapLink.IsUnsupportedCompactReply("ekaudio f\r\nUnknown Command\r\n# ", 'f')
            && !CapLink.IsUnsupportedCompactReply("audio fek\r\nUnknown capscan cmd: fek\r\n# ", 'f')
            && !CapLink.IsUnsupportedCompactReply("ekaudio f\r\nUnknown capscan cmd: f\r\n# ", 'f')
            && CapLink.IsUnsupportedCompactReply("audio f\r\nUnknown capscan cmd: f\r\n# ", 'f')
            && CapLink.IsUnsupportedCompactReply("Unknown capscan cmd: g\r\n# ", 'g'), "persistent garbled Unknown replies never downgrade compact mode");
        // Mid-session exact capscan v1 refusal (`Unknown capscan cmd: f`) downgrades cleanly to legacy capscan v1.
        simV2.Compact = false;
        var fellBack = linkV2.ReadPoll(wantPad: true);
        Check(fellBack is { Pad: null } && fellBack.Raw[3] == 9003 && linkV2.CompactSupported == false, "mid-session exact capscan v1 refusal falls back immediately to legacy audio rf");
    }

    var simV1 = new SimController { Compact = false, App = true, RstcSr = null };
    for (int i = 0; i < 64; i++) simV1.Pad[i] = expectedRawPad[i];
    using (var shV1 = new DebugShell(simV1))
    {
        var linkV1 = new CapLink(shV1) { Delay = _ => { } };
        Check(shV1.HasCapscan() && shV1.ReadResetCause() is null, "legacy capscan v1 banner + absent RSTC_SR");
        Check(!linkV1.DetectCompact() && linkV1.CompactSupported == false, "legacy capscan v1 detected without compact");
        var lf1 = linkV1.ReadPoll(wantPad: true);
        var lf2 = linkV1.ReadPoll(wantPad: false);
        var legacyPad = shV1.ReadCirque();
        Check(lf1 is { Pad: null } && lf1.Raw[3] == 9003 && lf2 is { Pad: null } && lf2.Raw[3] == 9003
            && !simV1.Commands.Contains("audio f") && !simV1.Commands.Contains("audio g")
            && simV1.Commands.Contains("audio rf 13 1 0") && legacyPad is { Length: 64 } && legacyPad.SequenceEqual(expectedRotPad), "legacy capscan v1 falls back cleanly to audio rf + audio peek");
    }

    // 5. Persisted 15-minute crash cooldown across simulated app/service restarts + RSTC_SR persistence & logging.
    string dir = Path.Combine(Path.GetTempPath(), "swu_health_" + Guid.NewGuid().ToString("N"));
    string healthFile = Path.Combine(dir, "pad_health.json");
    const long Sec = 1_000_000;
    try
    {
        var nowUtc = new DateTimeOffset(2026, 12, 22, 20, 0, 0, TimeSpan.Zero);
        var logs = new List<string>();
        var d1 = new TelemetryEngine.Dropouts(healthFile, () => nowUtc, logs.Add);
        // Normal unplug (> 8s) does not trigger cooldown.
        d1.Lost("LHR-UNPLUG01", 0);
        Check(!d1.Calm("LHR-UNPLUG01", 20 * Sec) && d1.Get("LHR-UNPLUG01") is null, "normal unplug does not persist cooldown");
        // Spontaneous restart (< 8s) triggers 15-minute cooldown and persists atomically.
        d1.Lost("LHR-CRASH01", 0);
        Check(d1.Calm("LHR-CRASH01", 3 * Sec), "spontaneous restart activates cooldown");
        d1.RecordResetCause("LHR-CRASH01", new(0x00000201u, 2));
        Check(File.Exists(healthFile) && Directory.GetFiles(dir, "*.tmp").Length == 0, "pad_health.json written atomically with no leftover temp files");
        var json = WatchmanConfig.Parse(File.ReadAllText(healthFile));
        var rec = json["LHR-CRASH01"] as JsonObject;
        Check(rec is not null && (int)rec["crash_count"]! == 1 && (string?)rec["last_rstc_sr"] == "0x00000201" && (string?)rec["pad_pause_until_utc"] is { Length: > 0 }, "pad_health.json contains pad_pause_until_utc, crash_count, last_rstc_sr");
        Check(logs.Any(l => l.Contains("RSTC_SR=0x00000201") && l.Contains("Watchdog")) && File.ReadAllText(Path.ChangeExtension(healthFile, ".log")).Contains("RSTC_SR=0x00000201"), "RSTC_SR logged on connect");

        // Simulated restart #1: 5 minutes later, fresh process and fresh monotonic clock (nowUs = 0).
        nowUtc = nowUtc.AddMinutes(5);
        var d2 = new TelemetryEngine.Dropouts(healthFile, () => nowUtc);
        Check(d2.Calm("LHR-CRASH01", 0) && !d2.Calm("LHR-OTHER02", 0), "restarted app remembers active 15-minute cooldown per serial");
        var loaded = d2.Get("LHR-CRASH01");
        Check(loaded is { CrashCount: 1, LastRstcSr: "0x00000201" } && loaded.PadPauseUntilUtc == new DateTimeOffset(2026, 12, 22, 20, 15, 0, TimeSpan.Zero), "restarted app restores crash_count, last_rstc_sr, and exact UTC expiry");

        // Advance past 15-minute mark (total 16 minutes): cooldown expires cleanly.
        nowUtc = nowUtc.AddMinutes(11);
        Check(!d2.IsCalm("LHR-CRASH01", 0) && !d2.Calm("LHR-CRASH01", 0), "persisted cooldown expires after 15 minutes");

        // Simulated restart #2 after expiry: cooldown inactive, history preserved; bootloader persists without double-counting.
        var d3 = new TelemetryEngine.Dropouts(healthFile, () => nowUtc);
        Check(!d3.Calm("LHR-CRASH01", 0) && d3.Get("LHR-CRASH01") is { CrashCount: 1, LastRstcSr: "0x00000201" }, "expired cooldown stays inactive after restart while preserving crash_count and last_rstc_sr");
        d3.InBootloader("LHR-BOOT01", 0);
        d3.InBootloader("LHR-BOOT01", 2 * Sec); // repeated discovery poll while sitting in bootloader
        var d4 = new TelemetryEngine.Dropouts(healthFile, () => nowUtc.AddMinutes(2));
        Check(d4.Calm("LHR-BOOT01", 0) && d4.Get("LHR-BOOT01") is { CrashCount: 1 }, "bootloader cooldown persists across restart without double-counting");

        // Corrupt JSON file on startup is tolerated cleanly.
        File.WriteAllText(healthFile, "{ not valid json");
        var d5 = new TelemetryEngine.Dropouts(healthFile, () => nowUtc);
        Check(!d5.Calm("LHR-CRASH01", 0), "corrupt pad_health.json does not crash startup");
    }
    finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
}

void Flashing()
{
    Check(pl.AttinyPages.Length > 0 && pl.AttinyPages.Length % CapLink.PageSize == 0 && pl.AttinyPages.Length <= 0x4000 - CapLink.AppBase, $"ATtiny payload size valid ({pl.AttinyPages.Length} B / {pl.AttinyPages.Length / CapLink.PageSize} pages)");
    // Chunk pacing is real time, so only a few pages are exercised here with real delays.
    var sim = new SimController { CorruptEvery = 2, App = false }; var sh = new DebugShell(sim); var link = new CapLink(sh) { Delay = _ => { } };
    var img = pl.AttinyPages[..192]; var log = new List<string>(); var reported = new List<CapLink.Progress>();
    link.Flash(img, new Prog(reported.Add), log.Add, default);
    Check(sim.Flash.AsSpan(0x800, 192).SequenceEqual(img) && reported.Select(p => p.Page).SequenceEqual([1, 2, 3]), "flash with an injected bit error ends bit exact and reports monotonic progress");
    // Reverse-order programming: high pages (0x0880, 0x0840) must be written before Page 0 (0x0800 LAST).
    var distinctOrder = sim.ProgrammedAddrs.Distinct().ToList();
    Check(distinctOrder.SequenceEqual([0x0880, 0x0840, 0x0800]) && sim.ProgrammedAddrs[^1] == 0x0800, "pages program in reverse order with Page 0 (0x0800) written last");
    Check(log.Any(l => l.Contains("1 bytes differ")), "mismatch repaired by patching only the bad byte");
    Check(sim.Flash.AsSpan(0, 0x800).IndexOfAnyExcept((byte)0xFF) < 0, "factory bootloader region untouched");
    // Resume after an interrupted reverse-order flash: pre-programmed upper page (0x0880) is skipped while remaining pages finish with 0x0800 last.
    var simResume = new SimController { App = false };
    img.AsSpan(128, 64).CopyTo(simResume.Flash.AsSpan(0x0880));
    var linkResume = new CapLink(new DebugShell(simResume)) { Delay = _ => { } };
    var resProg = new List<CapLink.Progress>();
    linkResume.Flash(img, new Prog(resProg.Add), null, default);
    Check(simResume.Flash.AsSpan(0x0800, 192).SequenceEqual(img)
        && simResume.ProgrammedAddrs.SequenceEqual([0x0840, 0x0800])
        && resProg.Select(p => (p.Page, p.Skipped)).SequenceEqual([(1, true), (2, false), (3, false)]), "interrupted reverse-order flash resumes by skipping matched high pages and writing 0x0800 last");
    int before = sim.Programs; var skips = new List<bool>();
    link.Flash(img, new Prog(p => skips.Add(p.Skipped)), null, default);
    Check(sim.Programs == before && skips.All(s => s), "second run verifies without rewriting");
    Check(sim.MaxChunk <= 8 && sim.MinGapMs >= 32, $"chunks <= 8 bytes and >= 32 ms apart (measured {sim.MinGapMs:0.00} ms)");
    Check(link.SetGuard(true) && link.ReadFrame() is { } fr && fr.Raw[3] == 9003, "guard ack and scan frame");
    Throws(() => link.ProgramPage(0x7C0, img.AsSpan(0, 64)), "page below 0x0800 refused");
    sim.Streaming = true; Check(link.Probe() == CapStatus.BusyStreaming, "stuck streaming detected");
    Throws(() => link.EnterBootloader(), "stuck streaming asks for a battery pop");
    var bad = new byte[37]; Check(CapLink.ParseFrame(bad) is null, "bad frame rejected");
}

void Motion()
{
    var right = ImuCal.From([-0.21936, -0.10911, 0.96952], [0.97564, -0.02111, 0.21836]); var left = ImuCal.From([0.21936, -0.10911, 0.96952], [-0.97564, -0.02111, 0.21836]);
    bool Near(double[] a, double[] b) => a.Zip(b).All(t => Math.Abs(t.First - t.Second) < 1e-3);
    Check(Near(right.Py, [0.00336, -0.99381, -0.11109]) && Near(left.Py, [0.00336, 0.99381, 0.11109]), "plus_y matches the verified values on both hands");
    var m = new Mahony(); for (int i = 0; i < 8000; i++) m.Update(0, 0, 0, 0, Math.Cos(.5), -Math.Sin(.5), .001);
    var q = m.Q; double pitch = Math.Asin(2 * (q.W * q.X - q.Y * q.Z)); Check(Math.Abs(Math.Abs(pitch) - .5) < .01, "tilt converges to gravity");
    var r = new byte[65]; r[3] = 1; BitConverter.TryWriteBytes(r.AsSpan(9), 1u << 20); BitConverter.TryWriteBytes(r.AsSpan(21), (short)-32767);
    var b = ButtonState.Parse(r)!; Check(b.PadY == 1 && b.PadX == 0 && b.Mask == ButtonState.PadTouch, "top of the pad reads +Y");
    // A resting gyro that reads 1 deg/s must not turn the hand once it has been still for a second; a real slow turn must.
    var cal = new ImuCal(right.Px, right.Py, right.Pz, [0, 0, 0], [1, 1, 1], [0, 0, 0]);
    double Turned(Func<int, short> gyro)
    {
        var dec = new ImuDecoder(cal); var p = new byte[52]; double y0 = 0; double Y() { var o = dec.Filter.Q; return Math.Atan2(2 * (o.W * o.Y + o.X * o.Z), 1 - 2 * (o.X * o.X + o.Y * o.Y)) * 180 / Math.PI; }
        for (int i = 0; i < 6000; i++)
        {
            p[0] = 0x20;
            for (int k = 0; k < 3; k++) { int o = 1 + k * 17, n = Math.Max(0, i - k); BitConverter.TryWriteBytes(p.AsSpan(o + 2), (short)-2048); BitConverter.TryWriteBytes(p.AsSpan(o + 8), gyro(i)); BitConverter.TryWriteBytes(p.AsSpan(o + 12), (uint)n * 48000u); p[o + 16] = (byte)n; }
            dec.Feed(p); if (i == 3000) y0 = Y();
        }
        return Math.Abs(Y() - y0);
    }
    double rest = Turned(i => (short)(16 + i % 3)), moving = Turned(i => (short)(160 + 40 * Math.Sin(i * .01)));
    Check(rest < .2, $"resting gyro offset is learned ({rest:0.00} deg in 3 s)"); Check(moving > 20, $"a real turn is kept ({moving:0} deg in 3 s)");
}

void Fingers()
{
    ushort[] open = [.. Enumerable.Repeat((ushort)9000, 16)]; ushort[] fist = [.. open]; fist[1] += 375; fist[6] += 672; for (int i = 9; i <= 13; i++) fist[i] += 75; fist[5] += 86;
    var m = new FingerModel(null); m.Update(open); var v = m.Update(fist); Check(v[..4].All(x => x > .95) && v[4] == 0, "right-hand peaks reach full curl");
    var g = new FingerModel(null); g.Update(fist); for (int i = 0; i < 30; i++) g.Update(open); v = g.Update(fist); Check(v[..4].All(x => x > .9), "starting while gripping recovers after release");
    var (cal, weak) = FingerCal.FromCapture([.. open.Select(x => (double)x)], [.. fist.Select(x => (double)x)]); Check(weak.Count == 0, "calibration from capture");
    var (_, w2) = FingerCal.FromCapture([.. open.Select(x => (double)x)], [.. open.Select(x => (double)x)]); Check(w2.Count == 4, "calibration notices fingers that did not move");
    // Per-finger fit on an invented hand where the middle sensor also feels the index and ring fingers, and the ring finger drags the pinky.
    var mix = new (int Ch, double[] G)[] { (1, [330, 25, 0, 0]), (6, [170, 480, 110, 0]), (9, [0, 15, 65, 10]), (10, [0, 10, 75, 10]), (11, [0, 5, 80, 15]), (12, [0, 0, 75, 20]), (13, [0, 0, 60, 30]), (5, [0, 0, 15, 80]), (8, [0, 0, 20, 60]), (14, [0, 0, 5, 60]) };
    var rnd = new Random(5); double[] Hand(params double[] c) { var x = Enumerable.Repeat(9000.0, 16).ToArray(); foreach (var (ch, g) in mix) x[ch] += g.Zip(c).Sum(t => t.First * t.Second) + rnd.NextDouble() * 6 - 3; return x; }
    var (fit, fw) = FingerFit.Fit([Hand(0, 0, 0, 0), Hand(1, 1, 1, 1), Hand(0, 1, 1, 1), Hand(1, 0, .8, 1), Hand(1, .8, .1, .6), Hand(1, 1, .8, 0)]);
    double[] See(FingerCal k, params double[] c) { var q2 = new FingerModel(k); return q2.Update([.. Hand(c).Select(x => (ushort)x)])[..4]; }
    double Worst(FingerCal k) => new[] { new double[] { 0, 1, 1, 1 }, [1, 0, 1, 1], [1, 1, 0, 1], [1, 1, 1, 0], [0, 0, 1, 1], [1, 0, 0, 0], [0, 0, 0, 0], [1, 1, 1, 1] }.Max(c => See(k, c).Zip(c).Max(t => Math.Abs(t.First - t.Second)));
    var plainCal = FingerCal.FromCapture(Hand(0, 0, 0, 0), Hand(1, 1, 1, 1)).cal; double e1 = Worst(fit), e0 = Worst(plainCal);
    Console.WriteLine($"personal calibration: worst finger error {e1:0.00}, plain ranges {e0:0.00}"); Check(fw.Count == 0 && fit.Weights!.All(x => x is not null) && e1 < .3 && e1 < e0, $"personal calibration separates the fingers (worst error {e1:0.00}, plain ranges {e0:0.00})");
    fit.Save("LHR-TESTFIT"); var back = FingerCal.Load("LHR-TESTFIT"); Check(back is not null && See(back, 1, 0, 1, 1).Zip(See(fit, 1, 0, 1, 1)).All(t => Math.Abs(t.First - t.Second) < .06) && back.Poses!.Length == 6, "calibration survives saving"); File.Delete(Paths.Calibration("LHR-TESTFIT"));
    var (_, fw2) = FingerFit.Fit([.. Enumerable.Range(0, 6).Select(_ => Hand(0, 0, 0, 0))]); Check(fw2.Count == 4, "a hand that never moved is reported");
    var f = new CurlFilter(); f.Push(0, 1); double t = 0, max = 0, last = 0, step = 0; f.Push(1, 130_000);
    for (int i = 0; i < 60; i++) { double x = f.Step(.008, 130_000 + i * 8000); max = Math.Max(max, x); step = Math.Max(step, x - last); last = x; t = x; }
    Check(t > .98 && max <= 1 && step < .2, "sparse samples become smooth motion");
    Check(FingerModel.Thumb(null, true, 500) is > .4 and < .5 && FingerModel.Thumb(new(ButtonState.PadTouch, 0, 0), false, 0) == 1 && FingerModel.Thumb(new(0, 0, 0), false, 900) == 0, "thumb hover on and off");
    int Every(bool viewer, bool hover, ThumbAt at) => TelemetryEngine.MatrixEvery(viewer, hover, at);
    Check(Every(false, true, ThumbAt.Pad) == 0 && Every(false, true, ThumbAt.Button) == 0 && Every(false, false, ThumbAt.Near) == 0 && Every(false, true, ThumbAt.Near) < Every(false, true, ThumbAt.Away), "pad pictures are read most while a thumb hovers");
    Check(Enum.GetValues<ThumbAt>().All(a => Every(true, false, a) == 0 && Every(false, false, a) == 0), "hover off stops every pad picture, also in the live view");
    Check(new[] { ThumbAt.Away, ThumbAt.Near, ThumbAt.Pad, ThumbAt.Button }.All(a => Every(true, true, a) >= 2 && Every(false, true, a) != 1) && TelemetryEngine.PadRestMs >= 32, "pad pictures never crowd out the firmware's own tasks");
    var drop = new TelemetryEngine.Dropouts(); drop.Lost("A", 0); drop.Lost("B", 0); drop.InBootloader("C", 0); const long Sec = 1_000_000;
    Check(drop.Calm("A", 3 * Sec) && drop.Calm("A", 600 * Sec) && !drop.Calm("A", 1000 * Sec) && !drop.Calm("B", 20 * Sec) && drop.Calm("C", 60 * Sec) && !drop.Calm("D", 0), "pad pictures pause after a crash, not after unplugging");
    // The thumb follows touches at once, rests on Menu and System, and hovers over all three.
    (double Down, double X, double Y) Thumb(ButtonState? b, double z, (double, double) over, double menu, double sys, bool left = false, double seconds = .5) { var k = new ThumbTracker(); double d = 0; for (double q = 0; q < seconds; q += .005) d = k.Step(b, true, z, over, menu, sys, left, .005); return (d, k.X, k.Y); }
    bool Is((double Down, double X, double Y) a, double d, double x, double y) => Math.Abs(a.Down - d) < .02 && Math.Abs(a.X - x) < .03 && Math.Abs(a.Y - y) < .03;
    var none = new ButtonState(0, 0, 0);
    Check(Is(Thumb(new(ButtonState.PadTouch, .6f, -.3f), 0, (0, 0), 0, 0, false, .06), .85, .6, -.3) && Is(Thumb(new(ButtonState.PadTouch, .6f, -.3f), 0, (0, 0), 0, 0, true), .85, -.6, -.3), "a touch moves the thumb within 60 ms, mirrored on the left hand");
    Check(Is(Thumb(none, 0, (0, 0), .5, 0), .85, HandSkeleton.MenuX, HandSkeleton.MenuY) && Is(Thumb(none, 0, (0, 0), 0, .5), .85, HandSkeleton.SystemX, HandSkeleton.SystemY) && Is(Thumb(new(ButtonState.System, 0, 0), 0, (0, 0), 0, 0), 1, HandSkeleton.SystemX, HandSkeleton.SystemY), "the thumb rests on Menu and System");
    var hov = Thumb(none, 500, (-.5, .6), 0, 0); var hovMenu = Thumb(none, 0, (0, 0), .2, 0); var idle = Thumb(none, 30, (.9, .9), .05, 0);
    Check(hov.Down is > .4 and < .6 && Math.Abs(hov.X + .5) < .03 && hovMenu.Down is > .3 and < .6 && Math.Abs(hovMenu.X - HandSkeleton.MenuX) < .03 && idle.Down == 0 && idle.X < 0, "hover follows the thumb over the pad and over Menu, and ignores noise");
    Check(Math.Abs(HandSkeleton.Unpack(HandSkeleton.Pack(-1.53)) + 1.53) < .013, "thumb position survives packing");
    // Menu and System ranges: a hard grip leaks 9 counts into System on a real hand, and that must not read as a thumb.
    double[] P(double m, double y2) { var q = new double[16]; Array.Fill(q, 9000); q[4] += m; q[7] += y2; return q; }
    var six = new[] { P(0, 0), P(1, 9), P(1, 8), P(1, 8), P(1, 6), P(1, 5) }; var (dz, sp, bw) = FingerCal.Buttons([.. six, P(24, 9), P(3, 21)]); var old = FingerCal.Buttons(six);
    Check(dz[1] >= 12 && (24 - dz[0]) / sp[0] > 1 && (21 - dz[1]) / sp[1] > 1 && bw.Count == 0 && (20 - old.Dead[1]) / old.Span[1] >= ThumbTracker.Contact && FingerCal.Buttons([.. six, P(2, 9), P(3, 21)]).Weak is ["Menu"], "Menu and System use the recorded thumb");
    // The pad picture is moved under the live touch.
    var pic = new short[64]; for (int i = 0; i < 9; i++) pic[(1 + i / 3) * 8 + 1 + i % 3] = 100; pic[2 * 8 + 2] = 300; var mv = new double[64]; PadView.Live(pic, 5 / 3.5 - 1, -(5 / 3.5 - 1), mv); Check(Math.Abs(mv[5 * 8 + 5] - 300) < 1 && mv[2 * 8 + 2] == 0, "the pad picture follows the live touch");
    // One picture of interference recorded from a real pad with no thumb near it, and a thumb-shaped blob.
    short[] stripes = [26, 72, 93, 93, 12, 22, -7, 12, -28, -44, -51, -55, -20, -26, -9, -2, 36, 94, 99, 91, 24, 36, 31, 2, -10, -50, -65, -49, -8, -16, -7, -4, 2, -36, -45, -47, 12, -14, -1, 8, 0, -64, -63, -69, 4, 2, 3, 6, 14, -38, -59, -33, 4, -12, -15, 10, 0, -58, -85, -59, 12, -20, -11, -4];
    short[] blob = [.. Enumerable.Range(0, 64).Select(i => (short)(230 * Math.Exp(-(Math.Pow(i / 8 - 3, 2) + Math.Pow(i % 8 - 4, 2)) / 5) - 15))];
    var grain = new Random(3); short[] noise = [.. Enumerable.Range(0, 64).Select(i => (short)(12 + 13 * Math.Sqrt(-2 * Math.Log(1 - grain.NextDouble())) * Math.Cos(6.283 * grain.NextDouble())))];
    Check(FingerModel.HoverZ(stripes) < ThumbTracker.NearPad && FingerModel.HoverZ(noise) < ThumbTracker.NearPad && FingerModel.HoverZ(blob) > 1000 && PadView.Interference(stripes) && !PadView.Interference(blob) && !PadView.Interference(new short[64]), "pad interference is not mistaken for a thumb");
    PadView.Live(new short[64], 1, 1, mv); Check(mv[7] > 250 && mv[56] < 1, "a touch shows before the first picture");
    // Exact text from a controller at rest: every line starts with an address that must not be read as data.
    string dump = "audio peek 0x2001aef4 32\r\n" + string.Concat(Enumerable.Range(0, 8).Select(i => $"{0x2001aef4 + i * 16:x8}: 000cffea 000cfff6 0004ffee {(i == 2 ? "00640002" : "001c0002")}\r\n")) + "\r\n# ";
    var pad = ShellQueries.ParseCirque(dump); Check(pad is { Length: 64 } && pad[0 * 8 + 7] == -22 && pad.Count(v => v == 100) == 1 && pad[7 * 8 + 5] == 100, "pad matrix parses the controller's real output");
    Check(ShellQueries.ParseCirque(dump[..150]) is null && FingerModel.Thumb(new(ButtonState.Menu, 0, 0), true, 0) == 1, "short pad reads are rejected; pressing Menu lowers the thumb");
    var st = AppSettings.FromJson(null); Check(st.Passthrough && st.PadNoiseGuard && AppSettings.FromJson((st with { Passthrough = false, PadNoiseGuard = false }).ToJson()) is { Passthrough: false, PadNoiseGuard: false }, "games get everything and pad noise guard by default, and both can be turned off");

    // ---- Trackpad Noise Guard tests ----
    short[] MakeBlob(double qx, double qy, double amp, short[]? baseGrid = null)
    {
        double cc = 3.5 + qx * 3.5, rr = 3.5 - qy * 3.5;
        var outG = new short[64];
        for (int r = 0; r < 8; r++) for (int c = 0; c < 8; c++)
        {
            double bVal = baseGrid is null ? 0 : baseGrid[r * 8 + c];
            outG[r * 8 + c] = (short)Math.Round(bVal + amp * Math.Exp(-(Math.Pow(r - rr, 2) + Math.Pow(c - cc, 2)) / 4.5));
        }
        return outG;
    }
    // 1. Resting baseline drift subtraction (including static negative cells like live Right hardware + slow thermal drift).
    var ng = new PadNoiseGuard();
    short[] restDc = [.. Enumerable.Range(0, 64).Select(i => (short)(i is >= 9 and <= 54 ? -48 + (i % 7) * 5 : 14 - (i % 5) * 4))];
    bool allZeroAtRest = true;
    for (int fIdx = 0; fIdx < 20; fIdx++)
    {
        short[] drifted = [.. restDc.Select(v => (short)(v + fIdx))]; // slow +1/frame thermal drift up to +19
        var ps = ng.Process(drifted);
        if (ps.HoverZ != 0 || ps.HoverActive || ps.Grid.Any(v => v != 0)) allZeroAtRest = false;
    }
    Check(allZeroAtRest && ng.BaselineReady, "PadNoiseGuard: resting DC offsets and slow drift subtract cleanly to zero");

    // 2. Negative-stripe, alternating-row stripe (+90/-40), and diffuse common-mode shift (+55): 5+ consecutive frames NEVER accepted.
    short[] altRow = [.. Enumerable.Range(0, 64).Select(i => (short)(restDc[i] + ((i / 8) % 2 == 0 ? 90 : -40)))];
    short[] diffuseShift = [.. restDc.Select(v => (short)(v + 60))];
    var ngEmi = new PadNoiseGuard();
    for (int k = 0; k < 5; k++) ngEmi.Process(restDc);
    bool neverAccepted = true;
    foreach (var badGrid in new[] { stripes, altRow, diffuseShift })
    {
        Check(PadView.Interference(badGrid), "PadView.Interference detects all 3 EMI patterns");
        for (int k = 0; k < 5; k++)
        {
            var ps = ngEmi.Process(badGrid);
            if (!ps.Rejected || ps.HoverZ != 0 || ps.HoverActive || ps.Grid.Any(v => v != 0)) neverAccepted = false;
        }
    }
    Check(neverAccepted && ngEmi.RejectedFrames == 15, "PadNoiseGuard: 5+ consecutive interference frames of every pattern are NEVER accepted");

    // 3. Interference arriving during active hover holds briefly (<=2 frames) then decays cleanly without leaking stripes.
    var ngMid = new PadNoiseGuard();
    for (int k = 0; k < 5; k++) ngMid.Process(restDc);
    short[] midBlob = MakeBlob(0.5, 0.5, 110, restDc);
    ngMid.Process(midBlob);
    var activeBefore = ngMid.Process(midBlob);
    var hold1 = ngMid.Process(stripes);
    var hold2 = ngMid.Process(stripes);
    var decay3 = ngMid.Process(stripes);
    var decayLater = decay3;
    for (int k = 0; k < 15; k++) decayLater = ngMid.Process(stripes);
    Check(activeBefore.HoverActive && activeBefore.HoverZ > 400
        && hold1.Rejected && Math.Abs(hold1.HoverZ - activeBefore.HoverZ) < 1e-6
        && hold2.Rejected && Math.Abs(hold2.HoverZ - activeBefore.HoverZ) < 1e-6
        && decay3.Rejected && decay3.HoverZ < hold2.HoverZ
        && decayLater.Rejected && !decayLater.HoverActive && decayLater.HoverZ == 0 && decayLater.Grid.All(v => v == 0),
        "PadNoiseGuard: EMI during active hover holds 2 frames then decays cleanly to zero");

    // 4. Single-frame spike rejection (even giant localized 1-frame spike) vs 2-frame onset confirmation + hysteresis.
    var ngSp = new PadNoiseGuard();
    for (int k = 0; k < 5; k++) ngSp.Process(restDc);
    short[] spike = MakeBlob(0.0, 0.0, 220, restDc);
    var sp1 = ngSp.Process(spike);
    var spBack = ngSp.Process(restDc);
    Check(!sp1.HoverActive && sp1.HoverZ == 0 && sp1.Grid.All(v => v == 0) && !spBack.HoverActive && spBack.HoverZ == 0, "PadNoiseGuard: single-frame localized spike is rejected");
    // Real localized floating thumb passes on frame 2 and stays active through hysteresis band (ExitZ < z < EnterZ) until lifting away.
    short[] realFloat = MakeBlob(0.6, -0.6, 55, restDc);
    short[] lightStay = MakeBlob(0.6, -0.6, 31, restDc); // below EnterPeak/EnterZ, above ExitPeak/ExitZ
    var f1 = ngSp.Process(realFloat);
    var f2 = ngSp.Process(realFloat);
    var fStay = ngSp.Process(lightStay);
    var fOff = ngSp.Process(restDc);
    Check(!f1.HoverActive && f2.HoverActive && f2.HoverZ > ThumbTracker.NearPad && f2.Center.X > 0.45 && f2.Center.Y < -0.45
        && fStay.HoverActive && fStay.HoverZ > 0 && !fOff.HoverActive && fOff.HoverZ == 0,
        "PadNoiseGuard: 2-frame onset confirmation, accurate floating centroid over negative baseline, and hysteresis exit");

    // 5. Noise Guard OFF bypass passes raw grid cleanly without baseline subtraction or onset delay.
    var ngOff = new PadNoiseGuard();
    var rawOut = ngOff.Process(blob, touching: false, enabled: false);
    Check(!rawOut.Rejected && rawOut.HoverZ > 1000 && rawOut.Grid.SequenceEqual(blob), "PadNoiseGuard: OFF mode bypasses filtering cleanly");
    // 6. Cold start onto a pad that only shows diffuse offsets / EMI (seen live on Right): no baseline is guessed and nothing hovers.
    var ngCold = new PadNoiseGuard(); bool coldQuiet = true;
    for (int k = 0; k < 30; k++) { var ps = ngCold.Process(k % 3 == 0 ? diffuseShift : MakeBlob(0, -0.3, 40, diffuseShift)); if (ps.HoverActive || ps.HoverZ != 0) coldQuiet = false; }
    Check(coldQuiet && !ngCold.BaselineReady, "PadNoiseGuard: cold start without a clean resting frame never reports a phantom hover");

    // ---- Floating Thumb Tracking tests ----
    // 1. Unified NearPad/HoverFloor: light floating thumb (z=80, MI_02 touch=0) tracks all 4 quadrants smoothly with zero dead-zone gap.
    bool allQuadsOk = true;
    foreach (var (qx, qy) in new[] { (-0.65, 0.65), (0.65, 0.65), (-0.65, -0.65), (0.65, -0.65) })
    {
        var ft = Thumb(none, 80, (qx, qy), 0, 0, left: false, seconds: 0.8);
        var ftL = Thumb(none, 80, (qx, qy), 0, 0, left: true, seconds: 0.8);
        if (!(ft.Down is > 0.02 and < 0.10 && Math.Abs(ft.X - qx) < 0.05 && Math.Abs(ft.Y - qy) < 0.05
            && Math.Abs(ftL.X + qx) < 0.05 && Math.Abs(ftL.Y - qy) < 0.05)) allQuadsOk = false;
    }
    Check(allQuadsOk, "floating thumb: light high-hover (z=80, touch=0) tracks all 4 quadrants on both hands with zero dead-zone");

    // 2. Smooth monotonic floating height interpolation: 0 (away) -> 0.04..0.78 (floating) -> 0.85 (touch) -> 1.0 (click).
    double[] zSteps = [0, 45, 80, 150, 300, 500, 700, 900];
    double[] cSteps = [.. zSteps.Select(z => FingerModel.Thumb(none, true, z))];
    bool mono = cSteps[0] == 0 && cSteps[1] == 0 && cSteps[2] > 0.03 && cSteps[^1] <= 0.7801 && cSteps[^1] >= 0.779;
    for (int i = 2; i < cSteps.Length; i++) if (cSteps[i] <= cSteps[i - 1]) mono = false;
    Check(mono && FingerModel.Thumb(new(ButtonState.PadTouch, 0, 0), true, 900) == 0.85 && FingerModel.Thumb(new(ButtonState.PadClick, 0, 0), true, 900) == 1.0,
        "floating thumb: smooth monotonic height interpolation 0 -> 0.78 -> 0.85 -> 1.0");

    // 3. Confidence-weighted EMA: strong near-hover converges faster than light high-hover.
    var kLight = new ThumbTracker(); var kNear = new ThumbTracker();
    for (int i = 0; i < 12; i++) { kLight.Step(none, true, 70, (0.8, -0.6), 0, 0, false, 0.005); kNear.Step(none, true, 500, (0.8, -0.6), 0, 0, false, 0.005); }
    Check(kNear.X > kLight.X + 0.15 && kLight.X > -0.4, "floating thumb: confidence-weighted EMA is smoother at high float and crisper near pad");

    // 4. Smooth handoff: floating over pad <-> hovering over Menu <-> hovering over System <-> touching pad (no snap to RestX/RestY).
    var tr = new ThumbTracker();
    for (int i = 0; i < 60; i++) tr.Step(none, true, 300, (0.4, 0.2), 0, 0, false, 0.01);
    double xPad = tr.X, yPad = tr.Y;
    for (int i = 0; i < 40; i++) tr.Step(none, true, 120, (-0.3, -0.1), 0.22, 0, false, 0.01);
    double xMidMenu = tr.X;
    for (int i = 0; i < 60; i++) tr.Step(none, true, 0, (0, 0), 0.30, 0, false, 0.01);
    double xMenu = tr.X;
    for (int i = 0; i < 60; i++) tr.Step(none, true, 0, (0, 0), 0, 0.30, false, 0.01);
    double xSys = tr.X, ySys = tr.Y;
    double dTouch = 0;
    for (int i = 0; i < 20; i++) dTouch = tr.Step(new(ButtonState.PadTouch, 0.5f, -0.4f), true, 900, (0.5, -0.4), 0, 0, false, 0.01);
    Check(xPad > 0.3 && xMidMenu < xPad && xMidMenu > xMenu && Math.Abs(xMenu - HandSkeleton.MenuX) < 0.08
        && Math.Abs(xSys - HandSkeleton.SystemX) < 0.08 && Math.Abs(ySys - HandSkeleton.SystemY) < 0.08
        && Math.Abs(dTouch - 0.85) < 1e-6 && Math.Abs(tr.X - 0.5) < 0.05 && Math.Abs(tr.Y + 0.4) < 0.05,
        "floating thumb: smooth handoff pad float <-> Menu hover <-> System hover <-> pad touch");

    // 5. Hover OFF remains strictly touch-only (never tracks floating hoverZ or button hover).
    var tOff = new ThumbTracker();
    double dOff = 0;
    for (int i = 0; i < 60; i++) dOff = tOff.Step(none, false, 500, (0.7, -0.7), 0.25, 0, false, 0.01);
    Check(dOff == 0 && Math.Abs(tOff.X + 0.4) < 1e-6 && Math.Abs(tOff.Y - 0.5) < 1e-6, "floating thumb: Hover OFF stays strictly touch-only");

    // ---- Index-style Menu (CH4) / System (CH7) cap button guard ----
    var cr = new Random(11); double G() => Math.Sqrt(-2 * Math.Log(1 - cr.NextDouble())) * Math.Cos(2 * Math.PI * cr.NextDouble());
    ushort[] R16(double menu, double sys, double grip = 0) { var r = new ushort[16]; Array.Fill(r, (ushort)9000); r[4] = (ushort)Math.Round(12437 + menu); r[6] = (ushort)Math.Round(9000 + grip); r[7] = (ushort)Math.Round(12767 + sys); return r; }
    double Old(FingerModel fm, int ch) => Math.Clamp((fm.Delta[ch] - (ch == 4 ? FingerCal.Dead[4] : FingerCal.Dead[5])) / (ch == 4 ? FingerCal.DefaultSpan[4] : FingerCal.DefaultSpan[5]), 0, 1);
    // (a) 50/60 Hz mains hum aliased at the ~29.7 Hz scan rate (~4.4 RMS on System like live Right, 0.7 RMS on Menu) never reads as a thumb.
    var mh = new FingerModel(null); int falseSys = 0, falseMenu = 0, oldSys = 0, humFrames = 3000; double humSq = 0;
    for (int k = 0; k < humFrames; k++)
    {
        double tt = k / 29.7, n7 = 3.5 * Math.Sin(2 * Math.PI * 50 * tt + .3) + 3.5 * Math.Sin(2 * Math.PI * 60 * tt + 1.1) + 2.67 * G();
        humSq += n7 * n7; var o = mh.Update(R16(.7 * G(), n7));
        if (o[5] > 0) falseSys++; if (o[4] > 0) falseMenu++; if (Old(mh, 7) >= ThumbTracker.Hint) oldSys++;
    }
    double humRms = Math.Sqrt(humSq / humFrames);
    Console.WriteLine($"cap buttons: {humRms:0.00} RMS System hum -> {falseSys}/{humFrames} false System (plain range: {oldSys}/{humFrames}), idle_rms {mh.SystemGuard.IdleRms:0.00}, dead {mh.SystemGuard.DeadZone:0.0}");
    Check(humRms is > 4.0 and < 4.8 && falseSys == 0 && falseMenu == 0 && oldSys > 0, $"cap buttons: {humRms:0.00} RMS 50/60 Hz System hum gives 0 false System / Menu hover or touch (got {falseSys}, {falseMenu}; plain range {oldSys})");
    // (b) A hard grip (CH6 +650) leaking +9 into System and +1 into Menu never reads as a thumb, with built-in ranges and with a recorded grip.
    int GripFalse(FingerModel fm)
    {
        int bad = 0; for (int k = 0; k < 30; k++) fm.Update(R16(.7 * G(), 1.5 * G()));
        for (int k = 0; k < 600; k++) { double gs = Math.Min(1, k / 10.0); var o = fm.Update(R16(gs + .7 * G(), 9 * gs + 1.5 * G(), 650 * gs)); if (o[4] > 0 || o[5] > 0) bad++; }
        return bad;
    }
    double[] Pose(double menu, double sys, double grip) => [.. R16(menu, sys, grip).Select(x => (double)x)];
    var gripCal = new FingerCal(Pose(0, 0, 0), [.. FingerCal.DefaultSpan]) { Poses = [Pose(0, 0, 0), Pose(1, 9, 650), Pose(1, 8, 640), Pose(1, 8, 300), Pose(1, 7, 620), Pose(1, 6, 600), Pose(31, 9, 650), Pose(1, 40, 650)] };
    var leakFit = FingerCal.GripLeak(gripCal.Poses);
    int gripBuiltIn = GripFalse(new FingerModel(null)), gripLearned = GripFalse(new FingerModel(gripCal));
    Check(leakFit is { Menu: 1, System: 9, GripSpan: 650 } && gripBuiltIn == 0 && gripLearned == 0 && new FingerModel(null).GripLeak(650) is { System: > 7.7 and <= 10 } && new FingerModel(null).GripLeak(5000).System == FingerCal.SystemLeakMax,
        $"cap buttons: hard grip (+650 grip, +9 System leak) gives 0 false System / Menu (built-in {gripBuiltIn}, learned {gripLearned})");
    // (c) A real thumb hovering then resting on System (and Menu) triggers cleanly, with Schmitt hysteresis and no chatter at the boundary.
    (int Changes, double Hover, double Touch, bool Button) Press(int ch, FingerModel fm, double hoverAt, double touchAt, double grip = 0)
    {
        var gd = ch == 4 ? fm.MenuGuard : fm.SystemGuard; int idx = ch == 4 ? 4 : 5, changes = 0; var prevState = gd.State; double hoverOut = 1, touchOut = 1; bool button = true;
        double[] Step(double val) { var o = fm.Update(ch == 4 ? R16(val + 1.2 * G(), 1.2 * G(), grip) : R16(1.2 * G(), val + 1.2 * G(), grip)); if (gd.State != prevState) { changes++; prevState = gd.State; } return o; }
        for (int k = 0; k < 60; k++) Step(0);
        for (int k = 0; k < 10; k++) Step(hoverAt * k / 10);
        for (int k = 0; k < 90; k++) { var o = Step(hoverAt); if (k >= 3) { hoverOut = Math.Min(hoverOut, o[idx] >= ThumbTracker.Hint && o[idx] < ThumbTracker.Contact ? 1 : 0); } }
        for (int k = 0; k < 120; k++) { var o = Step(touchAt); if (k >= 3) { touchOut = Math.Min(touchOut, o[idx]); button &= ThumbTracker.Where(null, null, o[4], o[5]) == ThumbAt.Button; } }
        for (int k = 0; k < 30; k++) Step(0);
        return (changes, hoverOut, touchOut, button && gd.State == CapButtonGuard.Level.Idle);
    }
    var sysPress = Press(7, new FingerModel(null), 15, 32); var menuPress = Press(4, new FingerModel(null), 16, 38); var sysGrip = Press(7, new FingerModel(gripCal), 9 + 13, 40, 650);
    Check(sysPress is { Changes: 3, Hover: 1, Touch: >= ThumbTracker.Contact, Button: true } && menuPress is { Changes: 3, Hover: 1, Touch: >= ThumbTracker.Contact, Button: true } && sysGrip is { Changes: 3, Touch: >= ThumbTracker.Contact, Button: true },
        $"cap buttons: real thumb hover -> touch -> release on System / Menu is clean (changes {sysPress.Changes}/{menuPress.Changes}/{sysGrip.Changes}, touch {sysPress.Touch:0.00}/{menuPress.Touch:0.00}/{sysGrip.Touch:0.00})");
    var edge = new FingerModel(null); int edgeChanges = 0, plainFlips = 0; var edgeLast = CapButtonGuard.Level.Idle; bool plainOn = false;
    for (int k = 0; k < 60; k++) edge.Update(R16(1.2 * G(), 1.2 * G()));
    for (int k = 0; k < 600; k++)
    {
        edge.Update(R16(1.2 * G(), 19 + 1.2 * G()));   // thumb parked right at the System contact boundary
        if (edge.SystemGuard.State != edgeLast) { edgeChanges++; edgeLast = edge.SystemGuard.State; }
        bool on = Old(edge, 7) >= ThumbTracker.Contact; if (on != plainOn) { plainFlips++; plainOn = on; }
    }
    Check(edgeChanges <= 2 && plainFlips > 10, $"cap buttons: a thumb parked at the contact boundary does not chatter ({edgeChanges} changes in 600 frames; plain range flips {plainFlips})");
    // (d) While the thumb is on the trackpad (MI_02 PadTouch / PadClick), its proximity is never a Menu / System hover hint.
    var mp = new FingerModel(null); int padHints = 0; for (int k = 0; k < 60; k++) mp.Update(R16(1.2 * G(), 1.2 * G()));
    for (int k = 0; k < 120; k++) { var o = mp.Update(R16(16 + 1.2 * G(), 15 + 1.2 * G()), padTouch: true); if (o[4] > 0 || o[5] > 0) padHints++; }
    double afterPad = 0; for (int k = 0; k < 4; k++) afterPad = mp.Update(R16(16 + 1.2 * G(), 15 + 1.2 * G())).Max();
    Check(padHints == 0 && afterPad >= ThumbTracker.Hint, $"cap buttons: active PadTouch suppresses Menu / System hover ({padHints} hints), which returns once the thumb leaves the pad");
}

void Shm()
{
    string n = @"Local\SwordUnlockTest" + Environment.ProcessId; using var w = ShmFile.Create(n, 648); using var r = ShmFile.Open(n)!; bool stop = false; int torn = 0, ok = 0;
    var t = new Thread(() => { for (uint i = 1; !Volatile.Read(ref stop); i++) { var s = new SwordShm { Flags = i }; s.Left.BtnMask = i; s.Right.BtnMask = i; w.Publish(s); } }); t.Start();
    for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < 700;) if (r.TryRead(out var s)) { ok++; if (s.Flags != s.Left.BtnMask || s.Flags != s.Right.BtnMask) torn++; }
    stop = true; t.Join(); Check(ok > 1000 && torn == 0, $"seqlock: {ok} reads, {torn} torn");
    byte[] o = TelemetryEngine.Osc("/sword/fingers", 1f, 0f); Check(o.Length % 4 == 0 && o[16] == ',' && o[20] == 0x3F, "OSC encoding");
}

void Files()
{
    string d = Path.Combine(Path.GetTempPath(), "swu_" + Guid.NewGuid().ToString("N"));
    try
    {
        var stock = WatchmanConfig.ToText(Cfg("left_hand", "Pimax Left", "LHR-TEST0003")); var b = Backups.Save(stock, "LHR-TEST0003", Hand.Left, d);
        Check(b.Factory && File.ReadAllText(b.Path) == stock && File.GetAttributes(b.Path).HasFlag(FileAttributes.ReadOnly), "backup is exact and read-only");
        var cur = Backups.Save(WatchmanConfig.ToText(Safety.ApplySafeConfig(WatchmanConfig.Parse(stock), HoverMode.Software)), "LHR-TEST0003", Hand.Left, d);
        Check(!cur.Factory && Backups.List("LHR-TEST0003", d)[0].Path == b.Path, "an unlocked copy is never labelled factory");
        Throws(() => Backups.Save(stock, "LHR-TEST0003", Hand.Right, d), "backup hand lock");
    }
    finally { foreach (string f in Directory.GetFiles(d)) File.SetAttributes(f, 0); Directory.Delete(d, true); }
}

// Real vrpathreg, but against an isolated path registry and a throwaway HKCU branch.
void InstallUninstall()
{
    var vr = SteamVr.Locate(); if (vr is null) { Console.WriteLine("SKIP  install / uninstall (no SteamVR)"); return; }
    string d = Path.Combine(Path.GetTempPath(), "swu i_" + Guid.NewGuid().ToString("N")), root = $@"Software\SwordUnlockTest{Environment.ProcessId}"; Directory.CreateDirectory(Path.Combine(d, "config"));
    string reg = Path.Combine(d, "openvrpaths.vrpath"), set = Path.Combine(d, "config", "steamvr.vrsettings");
    File.WriteAllText(reg, new JsonObject { ["config"] = new JsonArray(Path.Combine(d, "config")), ["external_drivers"] = null, ["jsonid"] = "vrpathreg", ["log"] = new JsonArray(d), ["runtime"] = new JsonArray(vr.Root), ["version"] = 1 }.ToJsonString());
    Environment.SetEnvironmentVariable("VR_PATHREG_OVERRIDE", reg);
    try
    {
        var g = new Integration { Dir = Path.Combine(d, "app"), StateFile = Path.Combine(d, "state.json"), OpenXrKey = root + @"\OpenXR\1\ApiLayers\Implicit", RunKey = root + @"\Run" };
        using (var _ = Registry.CurrentUser.CreateSubKey(root + @"\Run")) { }
        (string, byte[])[] files = [(@"drivers\swordunlock\driver.vrdrivermanifest", "{}"u8.ToArray()), (@"openxr\" + Integration.LayerJson, "{}"u8.ToArray()), (Integration.ServiceExe, [1]), ("THIRD_PARTY_NOTICES.txt", [2])];
        foreach (string? original in new[] { null, "{\n\t\"steamvr\" : { \"supersampleManualOverride\" : true }\n}", "{\"steamvr\":{\"activateMultipleDrivers\":false,\"x\":1}}" })
        {
            string tag = original is null ? "no settings file" : original.Contains("false") ? "option was off" : "existing settings";
            if (original is null) File.Delete(set); else File.WriteAllText(set, original);
            g.Install(vr, files, true, _ => { });
            using (var k = Registry.CurrentUser.OpenSubKey(g.OpenXrKey)) Check(k?.GetValue(g.LayerPath) is 0, $"{tag}: OpenXR layer registered");
            Check(File.ReadAllText(reg).Contains("swordunlock") && WatchmanConfig.Parse(File.ReadAllText(set))["steamvr"]!["activateMultipleDrivers"]!.GetValue<bool>(), $"{tag}: driver registered");
            g.Install(vr, files, true, _ => { }); // reinstall must not lose the original state
            g.Uninstall(vr, _ => { });
            Check(original is null ? !File.Exists(set) : File.ReadAllText(set) == original, $"{tag}: settings restored exactly");
            Check(!File.ReadAllText(reg).Contains("swordunlock") && !Directory.Exists(g.Dir) && Registry.CurrentUser.OpenSubKey(root + @"\OpenXR") is null, $"{tag}: driver, files and registry keys gone");
        }
        File.WriteAllText(set, "{\"steamvr\":{\"x\":1}}"); g.Install(vr, files, true, _ => { });
        File.WriteAllText(set, "{\"steamvr\":{\"x\":2,\"activateMultipleDrivers\":true},\"driver_swordunlock\":{\"enable\":true}}"); g.Uninstall(vr, _ => { });
        var o = WatchmanConfig.Parse(File.ReadAllText(set)); Check(o["driver_swordunlock"] is null && o["steamvr"]!["activateMultipleDrivers"] is null && (int)o["steamvr"]!["x"]! == 2, "settings changed since install: only our keys removed");
        File.WriteAllText(set, "{ broken"); Throws(() => g.Install(vr, files, true, _ => { }), "unreadable settings are not overwritten"); Check(File.ReadAllText(set) == "{ broken", "unreadable settings left alone");
    }
    finally { Environment.SetEnvironmentVariable("VR_PATHREG_OVERRIDE", null); Registry.CurrentUser.DeleteSubKeyTree(root, false); Directory.Delete(d, true); }
}

// The viewer's hand must be the same hand the drivers send to games.
void HandParity()
{
    string exe = Path.Combine(repo, "build", "drivers", "bin", "native_test.exe"); if (!File.Exists(exe)) { Console.WriteLine("SKIP  hand model parity (drivers not built)"); return; }
    using var p = Process.Start(new ProcessStartInfo(exe, "bones") { RedirectStandardOutput = true, UseShellExecute = false })!;
    var rows = p.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(' ').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray()).ToArray();
    float[][] curls = [[0, 0, 0, 0, 0], [1, 1, 1, 1, 1], [.8f, .1f, .5f, .9f, .3f]]; var j = new System.Numerics.Quaternion[HandSkeleton.Count]; float worst = 0; int n = 0;
    foreach (var c in curls)
    {
        var (tx, ty) = n == 0 ? (0, 0) : n == 26 ? (HandSkeleton.MenuX, HandSkeleton.MenuY) : (.4, -.6);
        HandSkeleton.Compute(c, tx, ty, j);
        foreach (var q in j)
        {
            var r = rows[n++]; float s = r[0] * q.X + r[1] * q.Y + r[2] * q.Z + r[3] * q.W < 0 ? -1 : 1;
            foreach (float d in new[] { r[0] - s * q.X, r[1] - s * q.Y, r[2] - s * q.Z, r[3] - s * q.W }) worst = Math.Max(worst, Math.Abs(d));
        }
    }
    Check(n == 78 && rows.Length == n && worst < 1e-4, $"viewer hand equals driver hand (worst {worst:0.000000})");
}

var clock = Stopwatch.StartNew();
Parallel.Invoke(new Action[] { Patcher, Policy, Parsing, CompactAndHealth, Flashing, Motion, Fingers, Shm, Files, HandParity, InstallUninstall }.Select(a => new Action(() => { try { a(); } catch (Exception e) { Check(false, $"{a.Method.Name}: {e}"); } })).ToArray());
Console.WriteLine($"{pass} passed, {fail} failed in {clock.Elapsed.TotalSeconds:0.0} s");
return fail == 0 ? 0 : 1;

sealed class Prog(Action<CapLink.Progress> a) : IProgress<CapLink.Progress> { public void Report(CapLink.Progress p) => a(p); }
