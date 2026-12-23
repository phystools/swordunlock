using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwordUnlock.Core;

public enum Hand { Unknown = 0, Left = 1, Right = 2 }

public enum HoverMode { Software, Hardware, TouchOnly }

public sealed record ImuCal(double[] Px, double[] Py, double[] Pz, double[] AccBias, double[] AccScale, double[] GyroBias)
{
    /// <summary>Orthonormal IMU-to-controller columns from this controller's own plus_x / plus_z.</summary>
    public static ImuCal From(double[] plusX, double[] plusZ, double[]? ab = null, double[]? asc = null, double[]? gb = null)
    {
        double[] px = Norm(plusX), py = Norm(Cross(Norm(plusZ), px)), pz = Norm(Cross(px, py));
        return new(px, py, pz, ab ?? [0, 0, 0], asc ?? [1, 1, 1], gb ?? [0, 0, 0]);
    }
    static double[] Norm(double[] v) { double m = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]); return m > 1e-9 ? [v[0] / m, v[1] / m, v[2] / m] : [0, 0, 0]; }
    static double[] Cross(double[] a, double[] b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
    public double[] Rotate(double x, double y, double z) =>
        [Px[0] * x + Py[0] * y + Pz[0] * z, Px[1] * x + Py[1] * y + Pz[1] * z, Px[2] * x + Py[2] * y + Pz[2] * z];
}

/// <summary>A controller's own Watchman JSON. Numbers keep their original text, so calibration survives a round trip exactly.</summary>
public static class WatchmanConfig
{
    public static JsonObject Parse(string json) => JsonNode.Parse(json) as JsonObject ?? throw new InvalidDataException("Controller configuration is not a JSON object.");

    public static string Serial(JsonObject c) => ((string?)c["device_serial_number"] ?? "").ToUpperInvariant();

    public static Hand HandOf(JsonObject c)
    {
        Hand Of(string? s) => s is null ? Hand.Unknown : s.Contains("left", StringComparison.OrdinalIgnoreCase) ? Hand.Left : s.Contains("right", StringComparison.OrdinalIgnoreCase) ? Hand.Right : Hand.Unknown;
        Hand role = Of((string?)c["tracked_controller_role"]), model = Of((string?)c["model_number"]);
        if (role != Hand.Unknown && model != Hand.Unknown && role != model) return Hand.Unknown; // contradictory: never guess
        return role != Hand.Unknown ? role : model;
    }

    public static ImuCal? Imu(JsonObject c)
    {
        if (c["imu"] is not JsonObject imu) return null;
        double[]? V(string k) => imu[k] is JsonArray { Count: 3 } a ? [.. a.Select(x => x!.GetValue<double>())] : null;
        return V("plus_x") is { } x && V("plus_z") is { } z ? ImuCal.From(x, z, V("acc_bias"), V("acc_scale"), V("gyro_bias")) : null;
    }

    /// <summary>MI_00 feature 0x10 resets the cursor; repeated 0x11 returns 62-byte zlib chunks. Needs PM level 0.</summary>
    public static JsonObject? ReadOnboard(HidDevice mi00)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (Retry(() => mi00.GetFeature(0x10)) is not null)
            {
                Thread.Sleep(15);
                using var ms = new MemoryStream();
                bool done = false;
                for (int step = 0; step < 512; step++)
                {
                    byte[]? r = Retry(() => mi00.GetFeature(0x11));
                    if (r is null || (r[0] != 0x11 && step > 0)) break;
                    if (r[0] != 0x11) { Thread.Sleep(10); continue; }
                    if (r[1] == 0) { done = true; break; }
                    ms.Write(r, 2, Math.Min((int)r[1], 62));
                }
                if (done && ms.Length > 0)
                    try
                    {
                        ms.Position = 0;
                        using var z = new ZLibStream(ms, CompressionMode.Decompress);
                        using var rd = new StreamReader(z, Encoding.UTF8);
                        return Parse(rd.ReadToEnd());
                    }
                    catch (Exception e) when (e is InvalidDataException or JsonException) { }
            }
            Thread.Sleep(150);
        }
        return null;
    }

    static byte[]? Retry(Func<byte[]?> f)
    {
        for (int i = 0; i < 5; i++) { if (f() is { } r) return r; Thread.Sleep(8); }
        return null;
    }

    public static string ToText(JsonNode n)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true })) n.WriteTo(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>The invariants every write must satisfy. All config uploads and firmware commands go through here.</summary>
public static class Safety
{
    public const int ChargeLimitMv = 4208, MinFlashMv = 3450;
    public const string HwidUnlocked = "0x81020006", HwidStock = "0x90030006";

    public static JsonObject ApplySafeConfig(JsonObject own, HoverMode hover)
    {
        var c = (JsonObject)own.DeepClone();
        if (c["firmware_config"] is not JsonObject fc) c["firmware_config"] = fc = [];
        fc["debug"] = true;
        fc["trigger"] = false;
        fc["charge_voltage_limit_mv"] = ChargeLimitMv;
        fc["recharge_voltage_mv"] = 100;
        fc["charge_current_ma"] = 512;
        fc["charge_term_current_ma"] = 128;
        fc["imu_rate"] = 1000;
        fc["imu_accel_scale"] = 16;
        fc["trackpad_z_on"] = hover == HoverMode.Hardware ? 500 : 1200;
        fc["trackpad_z_off"] = hover == HoverMode.Hardware ? 350 : 1000;
        fc["batt_auto_off_disable"] = true;
        return c;
    }

    public static bool GuardApplied(JsonObject c)
    {
        if (c["firmware_config"] is not JsonObject f) return false;
        bool N(string k, double v) => f[k] is JsonValue n && n.GetValueKind() == JsonValueKind.Number && double.Parse(n.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture) == v;
        bool B(string k, JsonValueKind v) => f[k] is JsonValue n && n.GetValueKind() == v;
        return N("charge_voltage_limit_mv", ChargeLimitMv) && N("recharge_voltage_mv", 100) && N("charge_current_ma", 512) && N("charge_term_current_ma", 128)
            && N("imu_rate", 1000) && N("imu_accel_scale", 16)
            && B("trigger", JsonValueKind.False) && B("debug", JsonValueKind.True) && B("batt_auto_off_disable", JsonValueKind.True);
    }

    /// <summary>Last check before any upload. Throws unless the file belongs to this exact controller and hand and is battery safe.</summary>
    public static void AssertUploadable(JsonObject c, string serial, Hand hand)
    {
        AssertIdentity(c, serial, hand);
        if (!GuardApplied(c)) throw new InvalidOperationException("Refusing to upload a configuration without the 4208 mV battery guard and trigger=false.");
        if (WatchmanConfig.Imu(c) is null || c["lighthouse_config"] is null) throw new InvalidOperationException("Refusing to upload a configuration with missing tracking calibration.");
    }

    public static void AssertIdentity(JsonObject c, string serial, Hand hand)
    {
        if (hand == Hand.Unknown || WatchmanConfig.HandOf(c) != hand)
            throw new InvalidOperationException($"Hand lock: this configuration is for the {WatchmanConfig.HandOf(c)} hand, not {hand}. Nothing was changed.");
        if (serial == "" || !WatchmanConfig.Serial(c).Equals(serial, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This configuration belongs to a different controller. Nothing was changed.");
    }

    public static void AssertBattery(BatteryInfo b)
    {
        if (!b.OkToFlash) throw new InvalidOperationException($"Battery is at {b.VoltageMv} mV. It must reach {MinFlashMv} mV before flashing; leave it on USB for a minute or two.");
    }

    // The bootloader target is deliberately not representable.
    public enum FlashTarget { Application, Nrf52 }

    public static string[] FlashArgs(string serial, FlashTarget t, string file)
    {
        if (!serial.StartsWith("LHR-", StringComparison.Ordinal)) throw new ArgumentException("A controller serial is required for flashing.");
        return ["-s", serial, t == FlashTarget.Application ? "--target=application" : "--target=nrf52", "--force-update", file];
    }

    /// <summary>Leaves the bootloader for the main firmware. Writes nothing.</summary>
    public static string[] RestartArgs() => ["-Rw3"];

    public static string[] BoardRevisionArgs(string hwid) =>
        (hwid is HwidUnlocked or HwidStock) ? ["-Bw3", hwid] : throw new ArgumentException("Unexpected hardware ID.");
}
