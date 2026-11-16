using System.ComponentModel;
using System.Globalization;

namespace pxdUpdateFixer.Core;

/// <summary>What helps most with an error: the fix page offers the matching step first.</summary>
public enum FixKind { None, Reset, Repair, Network, Space, Restart, Policy, Admin, Drivers, Retry }

public sealed record ErrorInfo(uint Code, FixKind Kind, string Meaning, string Fix, bool Known)
{
    public string Hex => ErrorCodes.Hex(Code);
}

/// <summary>
/// The common Windows Update, servicing and upgrade error codes in plain English. The same table is in the PowerShell
/// edition (cli\pxdUpdateFixer.ps1), so both explain a code the same way.
/// </summary>
public static class ErrorCodes
{
    // code | what helps | what it means | what to do
    private const string Table = """
        0x80070002|Reset|A file the update needs is missing, usually because a download was cut off.|Reset Windows Update components so the update downloads again.
        0x80070003|Reset|A folder the update needs is missing.|Reset Windows Update components.
        0x80070005|Admin|Access denied: something blocked Windows Update from changing a file or setting.|Restart, pause third-party antivirus for a moment, then reset Windows Update components.
        0x8007000D|Reset|The update data is damaged (invalid data).|Reset Windows Update components; if it comes back, run DISM RestoreHealth.
        0x8007000E|Restart|Windows ran out of memory while installing.|Close other programs or restart, then try again.
        0x80070020|Restart|A file is in use by another program (often antivirus or a backup tool).|Restart and try again; pause third-party antivirus if it keeps happening.
        0x80070057|Reset|Windows Update got a value it didn't expect (invalid parameter).|Reset Windows Update components.
        0x80070070|Space|The disk is full.|Free up space on C: (Disk Cleanup, Storage Sense) and try again.
        0x80070422|Policy|The Windows Update service is disabled.|Set the service back to Manual (the reset does this) and try again.
        0x8007045B|Restart|Windows was shutting down when the update tried to install.|Restart and try again.
        0x80070490|Repair|Windows couldn't find a component the update needs (element not found).|Run DISM RestoreHealth and SFC, then try again.
        0x800704C7|Retry|The install was cancelled (a restart, a shutdown or someone stopped it).|Try again.
        0x8007054F|Reset|An internal error happened in Windows Update.|Reset Windows Update components.
        0x800705B4|Network|It timed out.|Check the internet connection and try again.
        0x800705B9|Repair|An update file couldn't be read (XML error).|Run DISM RestoreHealth, then reset Windows Update components.
        0x80070643|Retry|The installer hit a fatal error. Common with .NET, Defender and recovery-partition (WinRE) updates.|Restart and try again; for a WinRE update, Microsoft's fix is a bigger recovery partition.
        0x80070652|Restart|Another installation is already running.|Wait for it to finish (or restart) and try again.
        0x80070BC2|Restart|The update needs a restart to finish.|Restart Windows.
        0x80070BC9|Restart|A restart from an earlier update is still waiting.|Restart Windows, then try again.
        0x8007001F|Drivers|A device isn't working (often a driver update).|Update or roll back the device's driver, then try again.
        0x80072EE2|Network|The connection to the update server timed out.|Check the internet connection, VPN and firewall.
        0x80072EE7|Network|The update server's name couldn't be found (DNS).|Check the internet connection and DNS settings.
        0x80072EFD|Network|Couldn't connect to the update server.|Check the firewall, proxy and VPN.
        0x80072EFE|Network|The connection to the update server was cut off.|Check the internet connection and try again.
        0x80072F8F|Network|A secure connection failed, often because the PC's date and time are wrong.|Set the correct date, time and time zone, then try again.
        0x80072F76|Network|The server's answer was cut or changed on the way (often a proxy or web filter).|Check the proxy or web filter.
        0x80240016|Restart|Another install is running, or a restart is waiting.|Restart and try again.
        0x80240017|None|The update doesn't apply to this PC.|Nothing to do.
        0x8024000B|Retry|The operation was cancelled.|Try again.
        0x8024001E|Restart|The update service stopped or Windows was shutting down.|Restart and try again.
        0x8024001F|Network|No network connection.|Connect to the internet and try again.
        0x80240020|Retry|The update needs someone signed in.|Sign in and try again.
        0x80240022|Reset|Every update in the batch failed.|Reset Windows Update components and try again.
        0x8024002E|Policy|Windows Update is blocked by a policy.|Check the group policy settings listed under Services and settings.
        0x80240034|Reset|The download failed.|Reset Windows Update components so it downloads again.
        0x80240438|Network|The update server can't be reached (blocked or offline).|Check the internet connection, the proxy and any policy that blocks Microsoft's servers.
        0x80242006|Reset|The update's description data is damaged.|Reset Windows Update components.
        0x8024200B|Repair|The installer reported a failure.|Reset Windows Update components, then run DISM RestoreHealth.
        0x8024200D|Retry|More of the update has to be downloaded first.|Try again; it carries on with the download.
        0x80242016|Restart|After the restart the update wasn't in the state it expected.|Restart once more and try again.
        0x80244007|Network|The update server (WSUS) refused the request.|Ask whoever runs the WSUS server, or check the server address under Services and settings.
        0x80244010|Retry|Too many round trips to the update server.|Try again.
        0x80244018|Network|The server said forbidden (HTTP 403), often a proxy or web filter.|Check the proxy or web filter.
        0x80244019|Network|The server said not found (HTTP 404), often a wrong WSUS address.|Check the WSUS server address under Services and settings.
        0x80244022|Network|The update server is busy (HTTP 503).|Try again later.
        0x8024401C|Network|The request to the update server timed out.|Check the internet connection and try again.
        0x8024402C|Network|The proxy or server name couldn't be found.|Check the proxy settings (netsh winhttp reset proxy) and DNS.
        0x8024402F|Network|Update lists were changed on the way, often by a firewall or web filter.|Check the firewall or web filter.
        0x80246007|Reset|The update hasn't been downloaded.|Reset Windows Update components so it downloads again.
        0x80246008|Reset|The download service (BITS) failed.|Reset Windows Update components (it also clears the BITS queue).
        0x80246017|Admin|The download needs administrator rights.|Run it from an administrator account.
        0x8024A10A|Restart|The update service was shutting down.|Restart and try again.
        0x80073D02|Retry|A Store app couldn't update because it (or something it changes) was open.|Close the app, then update it again from the Microsoft Store.
        0x80D02002|Network|Delivery Optimization timed out downloading the update.|Check the internet connection and try again.
        0x800F081F|Repair|The files needed to repair or install the update couldn't be found.|Run DISM RestoreHealth (needs internet), then try again.
        0x800F0831|Repair|A part of an earlier update is missing from the component store.|Run DISM RestoreHealth, or install the latest cumulative update by hand.
        0x800F0900|Repair|An update file couldn't be read (XML error in servicing).|Run DISM RestoreHealth and SFC.
        0x800F0922|Space|The update couldn't finish: often the System Reserved partition is too small, a VPN is connected, or .NET is damaged.|Disconnect VPNs, free some space and try again; check the System Reserved partition.
        0x800F0923|Drivers|A driver or program on this PC isn't compatible with the update.|Update drivers (graphics first) and try again.
        0x800F0982|Repair|A component the update changes wasn't found (often a language pack).|Reset Windows Update components and run DISM RestoreHealth.
        0x800F0986|Repair|An update delta couldn't be applied.|Reset Windows Update components and run DISM RestoreHealth.
        0x800F0988|Repair|Old component versions are in the way.|Run DISM /Online /Cleanup-Image /StartComponentCleanup, then try again.
        0x80073701|Repair|A component the update needs is missing from the component store.|Run DISM RestoreHealth and SFC.
        0x80073712|Repair|The component store is damaged.|Run DISM RestoreHealth, then SFC, then try again.
        0x8007371B|Repair|A set of components couldn't be installed together.|Run DISM RestoreHealth.
        0x800736CC|Repair|A system file doesn't match what it should be.|Run DISM RestoreHealth and SFC.
        0xC1900101|Drivers|A driver failed during the Windows upgrade, so it rolled back.|Update drivers, unplug extra USB devices and try again.
        0xC1900107|Restart|Clean-up from an earlier upgrade is still waiting.|Restart, run Disk Cleanup, then try again.
        0xC1900200|None|This PC doesn't meet the minimum requirements for that Windows version.|Check the Windows version's requirements.
        0xC1900208|Drivers|A program on this PC blocks the upgrade.|Uninstall or update the program named in the upgrade report.
        0xC190020E|Space|Not enough free space for the upgrade.|Free up space on C: and try again.
        """;

    public static readonly IReadOnlyDictionary<uint, ErrorInfo> All = Load();

    private static Dictionary<uint, ErrorInfo> Load()
    {
        var d = new Dictionary<uint, ErrorInfo>();
        foreach (var line in Table.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split('|');
            var code = uint.Parse(p[0][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            d[code] = new ErrorInfo(code, Enum.Parse<FixKind>(p[1]), p[2], p[3], true);
        }

        return d;
    }

    /// <summary>An HRESULT as Windows shows it: -2147024894 → 0x80070002.</summary>
    public static string Hex(long hr) => "0x" + ((uint)(hr & 0xFFFFFFFF)).ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>"0x80070002", "80070002", "-2147024894" or "2147942402" → the code; null when it isn't one.</summary>
    public static uint? Parse(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : null;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= int.MinValue and <= uint.MaxValue && (n < 0 || n > 0xFFFF))
            return (uint)(n & 0xFFFFFFFF);
        return s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var x) ? x : null;
    }

    /// <summary>The table's entry, or a best guess from the code's family for one that isn't in it.</summary>
    public static ErrorInfo Explain(uint code)
    {
        if (All.TryGetValue(code, out var known)) return known;
        var family = code >> 16;
        if (family == 0x8024)
            return new(code, FixKind.Reset, "A Windows Update error that isn't one of the common ones.", "Reset Windows Update components and try again.", false);
        if (family == 0x800F)
            return new(code, FixKind.Repair, "A Windows servicing (component store) error.", "Run DISM RestoreHealth and SFC, then try again.", false);
        if (code >> 20 == 0xC19)
            return new(code, FixKind.Drivers, "A Windows upgrade (setup) error.", "Free space, update drivers and try the upgrade again.", false);
        if (family == 0x8007)
        {
            var win32 = (int)(code & 0xFFFF);
            if (win32 is >= 12000 and < 12200)
                return new(code, FixKind.Network, "A network error while talking to the update server.", "Check the internet connection, proxy and firewall.", false);
            var msg = "";
            try { msg = new Win32Exception(win32).Message; } catch { /* none */ }
            if (msg.Length == 0 || msg.StartsWith("Unknown error", StringComparison.OrdinalIgnoreCase))
                msg = $"Windows error {win32}.";
            return new(code, FixKind.Reset, $"Windows says: {msg.TrimEnd('.')}.", "If it keeps failing, reset Windows Update components.", false);
        }

        return new(code, FixKind.Reset, "Not one of the common Windows Update errors.", "If it keeps failing, reset Windows Update components; search the code on Microsoft's site.", false);
    }

    public static string KindText(FixKind k) => k switch
    {
        FixKind.Reset => "Reset helps",
        FixKind.Repair => "DISM / SFC",
        FixKind.Network => "Network",
        FixKind.Space => "Disk space",
        FixKind.Restart => "Restart",
        FixKind.Policy => "Settings",
        FixKind.Admin => "Permissions",
        FixKind.Drivers => "Drivers",
        FixKind.Retry => "Try again",
        _ => "Nothing to do",
    };
}
