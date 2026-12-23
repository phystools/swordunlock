namespace SwordUnlock.Core;

/// <summary>
/// Brings back a controller that is parked in its bootloader. A plain restart, which writes nothing, comes first. The hardware ID is
/// written only when the controller has clearly gone back into the bootloader after that.
/// </summary>
public static class Recovery
{
    public enum Outcome { Restarted, IdWritten }
    public const int StepMs = 500, UpMs = 15_000, BackMs = 8_000, LimitMs = 60_000;
    enum Seen { Up, Bootloader, Unclear }

    /// <param name="tool">Runs Valve's updater with these arguments.</param>
    /// <param name="usb">Counts attached controllers: in the bootloader, and started normally.</param>
    public static Outcome Run(Action<string[]> tool, Func<(int Boot, int Normal)> usb, Action<int> sleep, Action<string> log)
    {
        if (usb() != (1, 0)) throw new InvalidOperationException("Connect only the controller that is in bootloader mode.");
        log("Restarting the controller. Nothing is written.");
        tool(Safety.RestartArgs());
        var seen = Settle(usb, sleep);
        if (seen == Seen.Up) return Outcome.Restarted;
        if (seen == Seen.Unclear) throw new IOException("The controller did not stay connected, so nothing was written. Plug it straight into the PC with another cable, then try again.");
        log("It went back into bootloader mode. Writing the hardware ID.");
        tool(Safety.BoardRevisionArgs(Safety.HwidUnlocked));
        if (Settle(usb, sleep) == Seen.Up) return Outcome.IdWritten;
        throw new IOException("The hardware ID was written, but the controller still does not start. Unplug it, remove the battery for 2 seconds, and try again.");
    }

    // A restarting controller comes and goes for several seconds: one was seen to start, leave after 9 seconds and come back. So
    // only an unbroken stretch in one state counts.
    static Seen Settle(Func<(int Boot, int Normal)> usb, Action<int> sleep)
    {
        for (int t = 0, up = 0, back = 0; t < LimitMs; t += StepMs)
        {
            sleep(StepMs); var (boot, normal) = usb();
            if (boot + normal > 1) throw new InvalidOperationException("Another controller was connected. Leave only one plugged in, then try again.");
            up = normal == 1 ? up + StepMs : 0; back = boot == 1 ? back + StepMs : 0;
            if (up >= UpMs) return Seen.Up;
            if (back >= BackMs) return Seen.Bootloader;
        }
        return Seen.Unclear;
    }
}
