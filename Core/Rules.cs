using System.Globalization;
using System.Text.RegularExpressions;

namespace pxdUpdateFixer.Core;

/// <summary>A raw event as read from the log (or made up by the self-test): id, time and its data fields.</summary>
public sealed record UpdateEvent(int Id, DateTime When, object?[] Data);

/// <summary>Turns raw events and log text into history and findings. Pure functions, so the self-test can feed them canned data.</summary>
public static partial class Rules
{
    public const long GB = 1024L * 1024 * 1024;

    /// <summary>The Windows services the reset touches or the diagnosis checks, with the start type Windows 10 and 11 ship with.</summary>
    public static readonly (string Name, string Display, StartMode Default, bool Protected)[] KnownServices =
    [
        ("wuauserv", "Windows Update", StartMode.Manual, false),
        ("bits", "Background Intelligent Transfer Service", StartMode.Manual, false),
        ("cryptsvc", "Cryptographic Services", StartMode.Automatic, false),
        ("msiserver", "Windows Installer", StartMode.Manual, false),
        ("UsoSvc", "Update Orchestrator Service", StartMode.AutomaticDelayed, false),
        ("TrustedInstaller", "Windows Modules Installer", StartMode.Manual, false),
        ("WaaSMedicSvc", "Windows Update Medic Service", StartMode.Manual, true),
    ];

    /// <summary>The four the reset stops and starts again.</summary>
    public static readonly string[] ResetServices = ["wuauserv", "bits", "cryptsvc", "msiserver"];

    [GeneratedRegex("^[0-9A-Z]{12}-")]
    private static partial Regex StoreId();

    /// <summary>Event 20 data: [0] error code, [1] title. Event 19: [0] title. Newest first.</summary>
    public static List<HistoryEntry> History(IEnumerable<UpdateEvent> events)
    {
        var list = new List<HistoryEntry>();
        foreach (var e in events)
        {
            if (e.Id == 20 && e.Data.Length >= 2)
            {
                uint? code = e.Data[0] switch
                {
                    int i => (uint)i,
                    uint u => u,
                    long l => (uint)(l & 0xFFFFFFFF),
                    string s => ErrorCodes.Parse(s),
                    _ => null,
                };
                list.Add(new HistoryEntry(e.When, Title(e.Data[1]), false, code));
            }
            else if (e.Id == 19 && e.Data.Length >= 1)
            {
                list.Add(new HistoryEntry(e.When, Title(e.Data[0]), true, null));
            }
        }

        return list.OrderByDescending(h => h.When).ToList();
    }

    /// <summary>"9WZDNCRFJ3PS-Microsoft.SecHealthUI" → "Store app Microsoft.SecHealthUI".</summary>
    public static string Title(object? o)
    {
        var t = (Convert.ToString(o, CultureInfo.InvariantCulture) ?? "").Trim();
        return StoreId().IsMatch(t) ? "Store app " + t[13..] : t;
    }

    [GeneratedRegex(@"(?i)\b(?:hr|hresult|error|status|code)\s*[:=]?\s*(0x[0-9a-f]{8})\b")]
    private static partial Regex CbsCode();

    [GeneratedRegex(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})")]
    private static partial Regex CbsTime();

    /// <summary>Failure lines in CBS.log text (the end of it): "HRESULT = 0x800f081f", "Failed ... [HRESULT = 0x80073712 - ...]".</summary>
    public static List<ServicingError> CbsErrors(string text, int max = 20)
    {
        var found = new Dictionary<uint, ServicingError>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.Contains("Error", StringComparison.OrdinalIgnoreCase) && !line.Contains("Failed", StringComparison.OrdinalIgnoreCase)) continue;
            var m = CbsCode().Match(line);
            if (!m.Success) continue;
            var code = ErrorCodes.Parse(m.Groups[1].Value);
            if (code is null or 0 || (code.Value & 0x80000000) == 0) continue;   // S_OK and other success codes
            DateTime? when = null;
            var t = CbsTime().Match(line);
            if (t.Success && DateTime.TryParseExact(t.Groups[1].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d))
                when = d;
            found[code.Value] = new ServicingError(when, code.Value, "CBS.log", line.Trim().Length > 220 ? line.Trim()[..220] + "..." : line.Trim());
        }

        return found.Values.OrderByDescending(e => e.When ?? DateTime.MinValue).Take(max).ToList();
    }

    public static string Size(long? bytes)
    {
        if (bytes is not { } b) return "?";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = b;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{b} B" : v >= 100 ? $"{v:0} {units[i]}" : $"{v:0.#} {units[i]}";
    }

    public static string Ago(DateTime when, DateTime now)
    {
        var d = now - when;
        if (d.TotalMinutes < 2) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} minutes ago";
        if (d.TotalHours < 48) return $"{(int)d.TotalHours} hours ago";
        return $"{(int)d.TotalDays} days ago";
    }

    /// <summary>What the diagnosis means, worst first. The PowerShell edition has the same rules.</summary>
    public static List<Finding> Judge(Diagnosis d)
    {
        var f = new List<Finding>();
        var now = d.Taken;

        foreach (var s in d.Services.Where(s => s.Exists && s.Disabled))
            f.Add(s.Protected
                ? new(Level.Warn, $"{s.Display} ({s.Name}) is disabled.", "It repairs Windows Update when it breaks. Windows protects it, so the reset leaves it alone; a tweak tool usually turned it off on purpose.", FixKind.None)
                : new(Level.Bad, $"{s.Display} ({s.Name}) is disabled.", "Windows Update can't work without it. The reset sets it back to " + ServiceState.StartText(s.Default) + ".", FixKind.Reset));
        foreach (var s in d.Services.Where(s => !s.Exists && s.Name is "wuauserv" or "bits" or "cryptsvc"))
            f.Add(new(Level.Bad, $"The {s.Display} service ({s.Name}) is missing.", "This needs an in-place repair of Windows (a repair install).", FixKind.Repair));

        var recent = d.History.Where(h => h.When > now.AddDays(-30)).ToList();
        var failed = recent.Where(h => !h.Success && !h.StoreApp).ToList();
        foreach (var g in failed.GroupBy(h => h.Code ?? 0).OrderByDescending(g => g.Count()))
        {
            var e = ErrorCodes.Explain(g.Key);
            var titles = g.Select(h => h.Title).Distinct().ToList();
            var stillFailing = titles.Any(t => !recent.Any(h => h.Success && h.Title == t && h.When > g.Where(x => x.Title == t).Max(x => x.When)));
            if (!stillFailing) continue;   // it failed, then installed later
            var what = titles.Count == 1 ? Short(titles[0]) : $"{titles.Count} updates";
            f.Add(new(g.Count() >= 3 ? Level.Bad : Level.Warn, $"{what} failed {Times(g.Count())} with {e.Hex}: {e.Meaning}", e.Fix, e.Kind));
        }

        var storeFails = recent.Count(h => !h.Success && h.StoreApp);
        if (storeFails > 0)
            f.Add(new(Level.Info, $"{storeFails} Store app update(s) failed in the last 30 days.", "Store apps update through the Microsoft Store; open it and choose Get updates. The reset doesn't affect them.", FixKind.Retry));

        if (d.RestartReasons.Count > 0)
            f.Add(new(Level.Warn, "A restart is waiting: " + string.Join(", ", d.RestartReasons) + ".", "Restart Windows before trying anything else; updates often finish then.", FixKind.Restart));

        if (d.FreeBytes is { } free)
        {
            if (free < 4 * GB)
                f.Add(new(Level.Bad, $"Only {Size(free)} free on the system drive.", "Updates need room to download and unpack. Free at least 10 GB (Disk Cleanup, Storage Sense).", FixKind.Space));
            else if (free < 10 * GB)
                f.Add(new(Level.Warn, $"{Size(free)} free on the system drive.", "A big update or a Windows upgrade needs 10 to 20 GB free.", FixKind.Space));
        }

        if (d.DownloadCacheBytes is > 4 * GB)
            f.Add(new(Level.Info, $"The update download cache (SoftwareDistribution) is {Size(d.DownloadCacheBytes)}.", "The reset moves it aside so Windows starts a clean one.", FixKind.Reset));
        if (d.OldCopies.Count > 0)
            f.Add(new(Level.Info, $"{d.OldCopies.Count} {(d.OldCopies.Count == 1 ? "copy" : "copies")} from an earlier reset {(d.OldCopies.Count == 1 ? "is" : "are")} still there ({Size(d.OldCopies.Sum(o => o.Bytes))}).", "The fix can delete them once updates work again.", FixKind.None));

        if (d.Policies.TryGetValue("NoAutoUpdate", out var nau) && nau == "1")
            f.Add(new(Level.Warn, "Automatic updates are turned off by a policy (NoAutoUpdate).", "Updates only install when someone starts them. Ask whoever manages this PC, or change the policy.", FixKind.Policy));
        if (d.Policies.TryGetValue("DisableWindowsUpdateAccess", out var dwa) && dwa == "1")
            f.Add(new(Level.Warn, "Windows Update is blocked by a policy (DisableWindowsUpdateAccess).", "Ask whoever manages this PC, or change the policy.", FixKind.Policy));
        if (d.WsusServer is { Length: > 0 } wsus)
        {
            var use = !d.Policies.TryGetValue("UseWUServer", out var u) || u == "1";
            if (use)
                f.Add(new(d.Policies.GetValueOrDefault("DoNotConnectToWindowsUpdateInternetLocations") == "1" ? Level.Warn : Level.Info,
                    $"Updates come from a WSUS server ({wsus}), not straight from Microsoft.", "If that server is gone or offline, updates fail with network errors. Ask whoever runs it.", FixKind.Policy));
        }

        if (d.Policies.TryGetValue("TargetReleaseVersionInfo", out var trv) && trv.Length > 0)
            f.Add(new(Level.Info, $"This PC is held at Windows version {trv} by a policy (TargetReleaseVersion).", "Feature updates past that version won't be offered.", FixKind.Policy));
        var deferFeature = d.Policies.GetValueOrDefault("DeferFeatureUpdatesPeriodInDays");
        var deferQuality = d.Policies.GetValueOrDefault("DeferQualityUpdatesPeriodInDays");
        if (deferFeature is { Length: > 0 } && deferFeature != "0" || deferQuality is { Length: > 0 } && deferQuality != "0")
            f.Add(new(Level.Info, $"Updates are deferred by policy (feature {deferFeature ?? "0"} days, quality {deferQuality ?? "0"} days).", "They arrive later than on other PCs; that's on purpose.", FixKind.Policy));

        if (d.PausedUntil is { } p && p > now)
            f.Add(new(Level.Warn, $"Updates are paused until {p:yyyy-MM-dd}.", "Resume them in Settings > Windows Update.", FixKind.Policy));
        if (d.Metered == true && !d.MeteredDownloadsAllowed)
            f.Add(new(Level.Warn, "This connection is set as metered, so updates don't download on their own.", "Turn off Metered connection for this network, or allow updates over metered connections in Settings > Windows Update > Advanced options.", FixKind.Network));

        if (d.LastInstall is { } li && li < now.AddDays(-45))
            f.Add(new(Level.Warn, $"No update has installed for {(int)(now - li).TotalDays} days.", "Windows releases updates monthly. Check the history and the errors above.", FixKind.Reset));
        if (d.LastScan is { } ls && ls < now.AddDays(-7))
            f.Add(new(Level.Warn, $"Windows hasn't checked for updates successfully for {(int)(now - ls).TotalDays} days.", "Look at the errors above; the reset and a new check usually clear this.", FixKind.Reset));

        foreach (var e in d.Servicing.Take(3))
        {
            var info = ErrorCodes.Explain(e.Code);
            f.Add(new(Level.Info, $"Component servicing logged {info.Hex}: {info.Meaning}", info.Fix, info.Kind));
        }

        if (d.ComponentStore is { } cs && d.ComponentStoreLevel >= Level.Warn)
            f.Add(new(d.ComponentStoreLevel, "Component store: " + cs, "Run DISM RestoreHealth, then SFC (both are on the Fix page).", FixKind.Repair));

        if (d.Pending is { Count: > 0 } pend)
            f.Add(new(Level.Info, $"{pend.Count} update(s) are waiting to install.", "Install them in Settings > Windows Update.", FixKind.None));

        if (f.Count == 0)
            f.Add(new(Level.Good, "Nothing wrong found.", "Windows Update looks healthy on this PC.", FixKind.None));
        return f.OrderByDescending(x => x.Level).ToList();
    }

    private static string Times(int n) => n == 1 ? "once" : n == 2 ? "twice" : $"{n} times";

    public static string Short(string title) => title.Length > 90 ? title[..87] + "..." : title;
}
