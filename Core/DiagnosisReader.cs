using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace pxdUpdateFixer.Core;

/// <summary>
/// The read-only diagnosis of this PC: services, update history, restart, space, policies, pause, metered, last
/// scan and install, servicing errors. Nothing is changed. Each part fails on its own (a note says which).
/// </summary>
public static class DiagnosisReader
{
    public static bool IsElevated { get; } = CheckElevated();

    private static bool CheckElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static Diagnosis Read(FixEnv env, int historyDays = 90)
    {
        var d = new Diagnosis { Elevated = IsElevated, Taken = env.Now() };
        void Part(string what, Action a)
        {
            try { a(); }
            catch (Exception ex) { d.Notes.Add($"{what} couldn't be read: {ex.Message}"); }
        }

        Part("Windows version", () => d.Windows = WindowsVersion());
        Part("Services", () => d.Services = Services(env.Services));
        Part("Update history", () => d.History = Rules.History(ReadUpdateEvents(historyDays)));
        Part("Servicing errors", () => d.Servicing = ServicingErrors(env.WindowsDir));
        Part("Restart", () => d.RestartReasons = RestartReasons(env.WindowsDir));
        Part("Disk space", () =>
        {
            var drive = new DriveInfo(Path.GetPathRoot(env.WindowsDir)!);
            d.FreeBytes = drive.AvailableFreeSpace;
            d.TotalBytes = drive.TotalSize;
        });
        Part("Folder sizes", () =>
        {
            d.DownloadCacheBytes = FolderSize(env.DownloadCache);
            d.CatrootBytes = FolderSize(env.Catroot2);
            d.OldCopies = Fixer.OldCopies(env).Select(p => (p, FolderSize(p) ?? 0)).ToList();
        });
        Part("Policies", () => d.Policies = Policies());
        Part("Pause", () => d.PausedUntil = PausedUntil());
        Part("Metered connection", () => (d.Metered, d.MeteredDownloadsAllowed) = Metered());
        Part("Last scan and install", () =>
        {
            (d.LastScan, d.LastInstall) = LastResults();
            d.LastInstall ??= d.History.Where(h => h.Success && !h.StoreApp).Select(h => (DateTime?)h.When).FirstOrDefault();
        });
        return d;
    }

    public static string WindowsVersion()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var name = k?.GetValue("ProductName") as string ?? "Windows";
        var build = k?.GetValue("CurrentBuildNumber") as string ?? "";
        if (int.TryParse(build, out var b) && b >= 22000) name = name.Replace("Windows 10", "Windows 11");
        var ubr = k?.GetValue("UBR") is int u ? "." + u : "";
        var display = k?.GetValue("DisplayVersion") as string;
        return $"{name} {display} (build {build}{ubr})".Replace("  ", " ");
    }

    public static List<ServiceState> Services(IServiceControl sc) =>
        Rules.KnownServices.Select(k =>
        {
            var s = sc.Get(k.Name);
            return new ServiceState(k.Name, k.Display, s?.Status ?? "Missing", s?.Start ?? StartMode.Unknown, k.Default, s is not null, k.Protected);
        }).ToList();

    /// <summary>Events 19 (installed) and 20 (failed) of the Windows Update client, from the System log (as pxd Report reads them).</summary>
    public static List<UpdateEvent> ReadUpdateEvents(int days, int max = 300)
    {
        var ms = (long)TimeSpan.FromDays(days).TotalMilliseconds;
        var query = new EventLogQuery("System", PathType.LogName,
            $"*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (EventID=19 or EventID=20) and TimeCreated[timediff(@SystemTime) <= {ms}]]]")
        { ReverseDirection = true };
        var list = new List<UpdateEvent>();
        using var reader = new EventLogReader(query);
        for (var e = reader.ReadEvent(); e is not null && list.Count < max; e = reader.ReadEvent())
        {
            using (e)
                list.Add(new UpdateEvent(e.Id, e.TimeCreated ?? DateTime.MinValue, e.Properties.Select(p => p.Value).ToArray()));
        }

        return list;
    }

    /// <summary>Servicing errors: the end of CBS.log (often readable only as administrator) and Setup log errors.</summary>
    public static List<ServicingError> ServicingErrors(string windowsDir)
    {
        var list = new List<ServicingError>();
        var cbs = Path.Combine(windowsDir, "Logs", "CBS", "CBS.log");
        try
        {
            if (File.Exists(cbs))
            {
                using var fs = new FileStream(cbs, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const int tail = 2 * 1024 * 1024;
                if (fs.Length > tail) fs.Seek(-tail, SeekOrigin.End);
                using var sr = new StreamReader(fs);
                list.AddRange(Rules.CbsErrors(sr.ReadToEnd()).Where(e => e.When is null || e.When > DateTime.Now.AddDays(-30)));
            }
        }
        catch
        {
            /* not allowed without administrator rights */
        }

        try
        {
            var ms = (long)TimeSpan.FromDays(30).TotalMilliseconds;
            var q = new EventLogQuery("Setup", PathType.LogName, $"*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= {ms}]]]") { ReverseDirection = true };
            using var reader = new EventLogReader(q);
            var n = 0;
            for (var e = reader.ReadEvent(); e is not null && n < 40; e = reader.ReadEvent(), n++)
            {
                using (e)
                {
                    string text;
                    try { text = e.FormatDescription() ?? ""; } catch { text = ""; }
                    // Without a formatted message (invariant culture), the code is in the event's data.
                    var data = string.Join(" ", e.Properties.Select(p => p.Value switch
                    {
                        int i => ErrorCodes.Hex(i),
                        uint u => ErrorCodes.Hex(u),
                        var v => Convert.ToString(v, CultureInfo.InvariantCulture),
                    }));
                    if (text.Length == 0) text = data;
                    var hex = System.Text.RegularExpressions.Regex.Match(text + " " + data, @"0x[0-9a-fA-F]{8}");
                    if (hex.Success && ErrorCodes.Parse(hex.Value) is { } code && (code & 0x80000000) != 0 && list.All(x => x.Code != code))
                        list.Add(new ServicingError(e.TimeCreated, code, "Setup log", text.Split('\n')[0].Trim()));
                }
            }
        }
        catch
        {
            /* no Setup log */
        }

        return list;
    }

    public static List<string> RestartReasons(string windowsDir)
    {
        var r = new List<string>();
        bool KeyExists(string path)
        {
            using var k = Registry.LocalMachine.OpenSubKey(path);
            return k is not null;
        }

        if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired")) r.Add("Windows Update");
        if (KeyExists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending")) r.Add("component servicing");
        try
        {
            if (File.Exists(Path.Combine(windowsDir, "WinSxS", "pending.xml"))) r.Add("pending.xml waiting in WinSxS");
        }
        catch
        {
            /* not readable */
        }

        return r;
    }

    /// <summary>Bytes in a folder (what can be read of it); null when it doesn't exist.</summary>
    public static long? FolderSize(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        long total = 0;
        var opt = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opt))
                try { total += f.Length; } catch { /* gone */ }
        }
        catch
        {
            /* the rest isn't readable */
        }

        return total;
    }

    public static Dictionary<string, string> Policies()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Read(string path)
        {
            using var k = Registry.LocalMachine.OpenSubKey(path);
            if (k is null) return;
            foreach (var n in k.GetValueNames())
                if (n.Length > 0)
                    d[n] = Convert.ToString(k.GetValue(n), CultureInfo.InvariantCulture) ?? "";
        }

        Read(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
        Read(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU");
        return d;
    }

    /// <summary>The policy names worth showing, with what they mean.</summary>
    public static readonly (string Name, string Meaning)[] PolicyNames =
    [
        ("WUServer", "WSUS server updates come from"),
        ("WUStatusServer", "WSUS reporting server"),
        ("UseWUServer", "Use the WSUS server (1 = yes)"),
        ("NoAutoUpdate", "Automatic updates off (1 = off)"),
        ("AUOptions", "How updates install (2 notify, 3 download, 4 schedule)"),
        ("DisableWindowsUpdateAccess", "Windows Update blocked for users"),
        ("DoNotConnectToWindowsUpdateInternetLocations", "Microsoft's servers blocked"),
        ("TargetReleaseVersion", "Hold at a Windows version"),
        ("TargetReleaseVersionInfo", "Version held at"),
        ("ProductVersion", "Product held at"),
        ("DeferFeatureUpdates", "Defer feature updates"),
        ("DeferFeatureUpdatesPeriodInDays", "Feature update delay (days)"),
        ("DeferQualityUpdates", "Defer quality updates"),
        ("DeferQualityUpdatesPeriodInDays", "Quality update delay (days)"),
        ("PauseFeatureUpdatesStartTime", "Feature updates paused (policy)"),
        ("PauseQualityUpdatesStartTime", "Quality updates paused (policy)"),
    ];

    public static DateTime? PausedUntil()
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings");
        DateTime? best = null;
        foreach (var n in new[] { "PauseUpdatesExpiryTime", "PauseQualityUpdatesEndTime", "PauseFeatureUpdatesEndTime" })
            if (k?.GetValue(n) is string s && DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
            {
                var local = t.ToLocalTime();
                if (best is null || local > best) best = local;
            }

        return best;
    }

    [ComImport, Guid("DCB00008-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INetworkCostManager
    {
        void GetCost(out uint cost, IntPtr destination);
    }

    public static (bool? Metered, bool Allowed) Metered()
    {
        bool allowed;
        using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings"))
            allowed = k?.GetValue("AllowAutoWindowsUpdateDownloadOverMeteredNetwork") is int a && a == 1;
        try
        {
            var t = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (t is null || Activator.CreateInstance(t) is not INetworkCostManager m) return (null, allowed);
            m.GetCost(out var cost, IntPtr.Zero);
            Marshal.ReleaseComObject(m);
            // NLM_CONNECTION_COST_FIXED (2) or VARIABLE (4) = metered; UNKNOWN (0) = can't tell
            return (cost == 0 ? null : (cost & 0x6) != 0, allowed);
        }
        catch
        {
            return (null, allowed);
        }
    }

    /// <summary>When Windows last checked for updates and last installed one successfully (the update agent's own record).</summary>
    public static (DateTime? Scan, DateTime? Install) LastResults()
    {
        var t = Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate");
        if (t is null) return (null, null);
        dynamic? au = null;
        try
        {
            au = Activator.CreateInstance(t);
            var results = au!.Results;
            DateTime? D(object? o) => o is DateTime x && x.Year > 1990 ? x.ToLocalTime() : null;
            return (D(results.LastSearchSuccessDate), D(results.LastInstallationSuccessDate));
        }
        finally
        {
            if (au is not null) Marshal.ReleaseComObject(au);
        }
    }

    /// <summary>
    /// Updates that are offered but not installed (IsInstalled=0), from the update agent. This asks the update
    /// server, so it can take minutes: it gives up after <paramref name="limit"/> and says so.
    /// </summary>
    public static async Task<(List<PendingUpdate>? List, string Note)> PendingAsync(TimeSpan limit, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<(List<PendingUpdate>?, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var t = Type.GetTypeFromProgID("Microsoft.Update.Session") ?? throw new InvalidOperationException("Microsoft.Update.Session isn't available.");
                dynamic session = Activator.CreateInstance(t)!;
                session.ClientApplicationID = "pxd Update Fixer";
                var searcher = session.CreateUpdateSearcher();
                var result = searcher.Search("IsInstalled=0 and IsHidden=0");
                var list = new List<PendingUpdate>();
                for (var i = 0; i < (int)result.Updates.Count; i++)
                {
                    var u = result.Updates.Item(i);
                    var kb = "";
                    try { kb = (int)u.KBArticleIDs.Count > 0 ? "KB" + u.KBArticleIDs.Item(0) : ""; } catch { /* none */ }
                    long size = 0;
                    try { size = Convert.ToInt64(u.MaxDownloadSize); } catch { /* unknown */ }
                    list.Add(new PendingUpdate((string)u.Title, kb, size, (bool)u.IsDownloaded));
                }

                tcs.TrySetResult((list, list.Count == 0 ? "No updates are waiting." : $"{list.Count} update(s) waiting."));
            }
            catch (Exception ex)
            {
                var code = ex is COMException ce ? " (" + ErrorCodes.Hex(ce.HResult) + ")" : "";
                tcs.TrySetResult((null, $"The search failed{code}: {ErrorCodes.Explain((uint)ex.HResult).Meaning}"));
            }
        }) { IsBackground = true, Name = "pending-updates" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var done = await Task.WhenAny(tcs.Task, Task.Delay(limit, ct));
        if (done == tcs.Task) return await tcs.Task;
        return (null, $"The search took longer than {limit.TotalSeconds:0} seconds and was left to finish on its own. Try again later.");
    }
}
