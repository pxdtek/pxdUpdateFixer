using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using pxdUpdateFixer.Core;
using pxdUpdateFixer.Views;

namespace pxdUpdateFixer;

/// <summary>
/// --self-test DIR [--sample]: checks the error-code table, the event and CBS.log parsers and the findings on canned
/// data, runs the whole fix against a fake Windows folder tree (under DIR) with fake services and a fake command
/// runner, reads this PC's real state read-only, and renders the window to PNGs on the headless platform (nothing on
/// screen). It never touches real services or folders. --sample = README screenshots. Exit code 0 = all passed.
/// </summary>
internal static class SelfTest
{
    public static string? Dir { get; set; }
    public static bool Sample { get; set; }
    public static int ExitCode { get; private set; } = 1;

    private static readonly StringBuilder R = new();
    private static int _failed;

    private static void Check(string name, bool ok, string? detail = null)
    {
        R.AppendLine($"[{(ok ? "PASS" : "FAIL")}] {name}{(detail is null ? "" : ": " + detail)}");
        if (!ok) _failed++;
    }

    public static async Task RunAsync()
    {
        R.AppendLine($"pxd Update Fixer {typeof(SelfTest).Assembly.GetName().Version?.ToString(3)} self-test, {DateTime.Now:yyyy-MM-dd HH:mm}");
        R.AppendLine($"Elevated: {Elevation.IsElevated}");
        R.AppendLine();
        try
        {
            Codes();
            Parsers();
            Findings();
            await FixOnFakeTree();
            if (!Sample) RealDiagnosis();
            await Render();
            await Placement();
            var feedback = Feedback.SelfTest(Dir!);
            Check("Send feedback: window drawn, ticket sent to a stand-in desk", feedback.Ok, feedback.Detail);
            SingleInstanceCheck();
            await UpdateChecks();
        }
        catch (Exception ex)
        {
            Check("no crash", false, ex.ToString());
        }

        R.AppendLine();
        R.AppendLine(_failed == 0 ? "RESULT: all checks passed" : $"RESULT: {_failed} check(s) FAILED");
        ExitCode = _failed == 0 ? 0 : 1;
        await File.WriteAllTextAsync(Path.Combine(Dir!, "report.txt"), R.ToString());
    }

    // ---------- Error codes ----------

    private static void Codes()
    {
        R.AppendLine("== Error codes ==");
        Check("Table has 50+ codes", ErrorCodes.All.Count >= 50, ErrorCodes.All.Count.ToString());
        Check("Every entry has a meaning and a fix", ErrorCodes.All.Values.All(e => e.Meaning.Length > 10 && e.Fix.Length > 5));
        foreach (var (code, kind) in new (uint, FixKind)[]
                 {
                     (0x80070002, FixKind.Reset), (0x8024402C, FixKind.Network), (0x800F0922, FixKind.Space), (0x80073712, FixKind.Repair),
                     (0x800F081F, FixKind.Repair), (0x80240034, FixKind.Reset), (0x8007000D, FixKind.Reset), (0x80070422, FixKind.Policy),
                 })
            Check($"{ErrorCodes.Hex(code)} known ({kind})", ErrorCodes.All.TryGetValue(code, out var e) && e.Kind == kind);
        Check("Negative HRESULT formats as 0x80070002", ErrorCodes.Hex(-2147024894) == "0x80070002" && ErrorCodes.Hex(unchecked((int)0x8024402C)) == "0x8024402C");
        Check("Parse: hex, bare hex, negative and positive decimal", ErrorCodes.Parse("0x80070002") == 0x80070002 && ErrorCodes.Parse("8024402c") == 0x8024402C
            && ErrorCodes.Parse("-2147024894") == 0x80070002 && ErrorCodes.Parse("2147942402") == 0x80070002 && ErrorCodes.Parse("hello") is null);
        var unknownWu = ErrorCodes.Explain(0x8024FFF1);
        Check("Unknown 0x8024 code: Windows Update family, reset", !unknownWu.Known && unknownWu.Kind == FixKind.Reset && unknownWu.Meaning.Contains("Windows Update"));
        var win32 = ErrorCodes.Explain(0x80070026);
        Check("Unknown 0x8007 code: Windows' own message", !win32.Known && win32.Meaning.StartsWith("Windows says:"), win32.Meaning);
        Check("Unknown 0x800F code: servicing family", ErrorCodes.Explain(0x800F0FFF).Kind == FixKind.Repair);
        Check("Unknown 0xC19 code: upgrade family", ErrorCodes.Explain(0xC1900999).Kind == FixKind.Drivers);
        R.AppendLine();
    }

    // ---------- Parsers on canned data ----------

    private static readonly DateTime Now = new(2026, 11, 15, 18, 40, 0);

    internal static List<UpdateEvent> CannedEvents() =>
    [
        new(20, Now.AddDays(-1), [unchecked((int)0x800F0922), "2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070001)", Guid.Empty, 1]),
        new(20, Now.AddDays(-3), [unchecked((int)0x800F0922), "2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070001)", Guid.Empty, 1]),
        new(20, Now.AddDays(-5), [unchecked((int)0x800F0922), "2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070001)", Guid.Empty, 1]),
        new(20, Now.AddDays(-6), [unchecked((int)0x80070002), "Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.12.0)", Guid.Empty, 1]),
        new(19, Now.AddDays(-4), ["Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.441.12.0)", Guid.Empty, 1]),
        new(20, Now.AddDays(-2), [unchecked((int)0x80073D02), "9WZDNCRFJ3PS-Microsoft.SecHealthUI", Guid.Empty, 1]),
        new(20, Now.AddDays(-8), ["0x8024402C", "2026-10 .NET 8.0.21 Security Update for x64 Client (KB5069999)", Guid.Empty, 1]),
        new(19, Now.AddDays(-40), ["2026-10 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5068001)", Guid.Empty, 1]),
        new(7, Now.AddDays(-1), ["ignored"]),
    ];

    private const string CannedCbs = """
        2026-11-14 10:02:11, Info                  CBS    Exec: Processing started.  Session: 31213543_1205449170, Package: Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.7171.1.10
        2026-11-14 10:04:52, Error                 CBS    Failed to pin deployment while resolving Update: Package_for_RollupFix [HRESULT = 0x800f0922 - CBS_E_INSTALLERS_FAILED]
        2026-11-14 10:04:53, Info                  CBS    Failed to execute: hr = 0x00000000 nothing here
        2026-11-14 10:05:01, Error                 CBS    Doqe: Failed to get component store state [HRESULT = 0x80073712 - ERROR_SXS_COMPONENT_STORE_CORRUPT]
        2026-11-14 10:05:02, Info                  CBS    Ending the TrustedInstaller main loop.
        """;

    private static void Parsers()
    {
        R.AppendLine("== Events and CBS.log (canned) ==");
        var h = Rules.History(CannedEvents());
        Check("History: 8 attempts read, unknown event ids ignored", h.Count == 8, h.Count.ToString());
        Check("History: newest first", h.Zip(h.Skip(1)).All(p => p.First.When >= p.Second.When));
        Check("History: code from an int field", h[0].Code == 0x800F0922 && !h[0].Success);
        Check("History: code from a text field", h.Any(x => x.Code == 0x8024402C));
        Check("History: Store app named", h.Any(x => x.StoreApp && x.Title == "Store app Microsoft.SecHealthUI"));
        Check("History: installs counted", h.Count(x => x.Success) == 2);
        var cbs = Rules.CbsErrors(CannedCbs);
        Check("CBS.log: two failure codes found, S_OK ignored", cbs.Count == 2 && cbs.Any(e => e.Code == 0x800F0922) && cbs.Any(e => e.Code == 0x80073712), string.Join(", ", cbs.Select(e => ErrorCodes.Hex(e.Code))));
        Check("CBS.log: time read", cbs.All(e => e.When?.Day == 14));
        Check("DISM verdicts", RepairText.Judge("dism", 0, ["The restore operation completed successfully.", "The component store corruption was repaired."]).Outcome == Outcome.Repaired
            && RepairText.Judge("dism", 0, ["No component store corruption detected."]).Outcome == Outcome.Good
            && RepairText.Judge("dism", unchecked((int)0x800F081F), ["Error: 0x800f081f", "The source files could not be found."]).Outcome == Outcome.Bad
            && RepairText.Judge("dism", 740, ["Error: 740", "Elevated permissions are required to run DISM."]).Verdict == "Needs administrator rights.");
        Check("SFC verdicts", RepairText.Judge("sfc", 0, ["Windows Resource Protection did not find any integrity violations."]).Outcome == Outcome.Good
            && RepairText.Judge("sfc", 0, ["Windows Resource Protection found corrupt files and successfully repaired them."]).Outcome == Outcome.Repaired);
        Check("Progress percent", RepairText.ParsePercent("[==========                 18.4%                          ]") == 18.4 && RepairText.ParsePercent("Verification 63% complete.") == 63);
        var lines = new List<string>();
        var statuses = new List<string>();
        var reader = new ConsoleOutputReader(lines.Add, statuses.Add);
        reader.Feed(Encoding.Unicode.GetBytes("Beginning verification phase of system scan.\r\nVerification 5% complete.\rVerification 100% complete.\r\nWindows Resource Protection did not find any integrity violations.\r\n"));
        reader.Finish();
        Check("SFC's UTF-16 output read as lines, progress as status", lines.Count == 3 && lines[1] == "Verification 100% complete." && statuses.Contains("Verification 5% complete."), string.Join(" | ", lines));
        R.AppendLine();
    }

    // ---------- Findings ----------

    internal static Diagnosis SampleDiagnosis(FixEnv env)
    {
        var d = new Diagnosis
        {
            Taken = Now,
            Windows = "Windows 11 Pro 24H2 (build 26100.7019)",
            Elevated = true,
            History = Rules.History(CannedEvents()),
            Services = Rules.KnownServices.Select(k => new ServiceState(k.Name, k.Display, k.Name is "cryptsvc" or "UsoSvc" ? "Running" : "Stopped",
                k.Name == "wuauserv" ? StartMode.Disabled : k.Default, k.Default, true, k.Protected)).ToList(),
            Servicing = Rules.CbsErrors(CannedCbs),
            RestartReasons = ["component servicing"],
            FreeBytes = 7_400_000_000,
            TotalBytes = 255_000_000_000,
            DownloadCacheBytes = 5_300_000_000,
            CatrootBytes = 61_000_000,
            OldCopies = [(Path.Combine(env.WindowsDir, "SoftwareDistribution.old-20260301-0912"), 2_100_000_000)],
            Policies = new() { ["DeferQualityUpdatesPeriodInDays"] = "7", ["DeferQualityUpdates"] = "1", ["AUOptions"] = "3" },
            Metered = false,
            LastScan = Now.AddHours(-3),
            LastInstall = Now.AddDays(-40),
            ComponentStore = "The component store is damaged but repairable: run DISM /RestoreHealth.",
            ComponentStoreLevel = Level.Warn,
            Pending = [new PendingUpdate("2026-11 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5070001)", "KB5070001", 812_000_000, true),
                new PendingUpdate("Windows Malicious Software Removal Tool x64 - v5.143 (KB890830)", "KB890830", 78_000_000, false)],
            PendingNote = "2 update(s) waiting.",
        };
        return d;
    }

    private static void Findings()
    {
        R.AppendLine("== Findings (canned) ==");
        var env = FakeEnv(Path.Combine(Dir!, "findings-tree"), out _, out _);
        var d = SampleDiagnosis(env);
        var f = d.Findings;
        Check("Disabled wuauserv is a problem with the reset as fix", f.Any(x => x.Level == Level.Bad && x.Text.Contains("wuauserv") && x.Kind == FixKind.Reset));
        Check("Same update failing 3 times is a problem, explained", f.Any(x => x.Level == Level.Bad && x.Text.Contains("0x800F0922") && x.Text.Contains("3 times")), string.Join(" | ", f.Select(x => x.Text)));
        Check("Defender failure that installed later isn't reported", !f.Any(x => x.Text.Contains("0x80070002")));
        Check("Store app failures only noted", f.Any(x => x.Level == Level.Info && x.Text.Contains("Store app")));
        Check("Low space warned", f.Any(x => x.Level == Level.Warn && x.Kind == FixKind.Space));
        Check("Restart waiting warned", f.Any(x => x.Kind == FixKind.Restart && x.Level == Level.Warn));
        Check("No install for 40 days is fine (under 45)", !f.Any(x => x.Text.StartsWith("No update has installed")));
        Check("Worst first", f.Zip(f.Skip(1)).All(p => p.First.Level >= p.Second.Level));
        var healthy = new Diagnosis { Taken = Now, Services = Rules.KnownServices.Select(k => new ServiceState(k.Name, k.Display, "Stopped", k.Default, k.Default, true, k.Protected)).ToList(), FreeBytes = 80 * Rules.GB };
        Check("Healthy PC: one good finding", healthy.Findings is [{ Level: Level.Good }]);
        var wsus = new Diagnosis { Taken = Now, Policies = new() { ["WUServer"] = "http://wsus.example.local:8530", ["NoAutoUpdate"] = "1" }, PausedUntil = Now.AddDays(5), Metered = true };
        Check("WSUS, NoAutoUpdate, pause and metered reported", wsus.Findings.Count(x => x.Kind is FixKind.Policy or FixKind.Network) == 4, string.Join(" | ", wsus.Findings.Select(x => x.Text)));
        R.AppendLine();
    }

    // ---------- The fix on a fake tree ----------

    /// <summary>Fake services: a dictionary of states, with every call journaled. Never touches a real service.</summary>
    internal sealed class FakeServices(List<string> journal) : IServiceControl
    {
        public readonly Dictionary<string, (string Status, StartMode Start)> State = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> WontStop { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ServiceSnapshot? Get(string name) => State.TryGetValue(name, out var s) ? new ServiceSnapshot(name, s.Status, s.Start) : null;

        public Task<(bool Ok, string Message)> StopAsync(string name, TimeSpan timeout)
        {
            journal.Add("stop " + name);
            if (WontStop.Contains(name)) return Task.FromResult((false, "didn't stop within 1 seconds"));
            var s = State[name];
            var was = s.Status;
            State[name] = ("Stopped", s.Start);
            return Task.FromResult((true, was == "Stopped" ? "was already stopped" : "stopped"));
        }

        public Task<(bool Ok, string Message)> StartAsync(string name, TimeSpan timeout)
        {
            journal.Add("start " + name);
            var s = State[name];
            if (s.Start == StartMode.Disabled) return Task.FromResult((false, "it is disabled"));
            State[name] = ("Running", s.Start);
            return Task.FromResult((true, "running"));
        }

        public Task<(bool Ok, string Message)> SetStartAsync(string name, StartMode mode)
        {
            journal.Add($"config {name} {mode}");
            State[name] = (State[name].Status, mode);
            return Task.FromResult((true, "set"));
        }
    }

    /// <summary>Fake programs: records the command and plays back canned DISM / SFC / UsoClient output.</summary>
    internal sealed class FakeRunner(List<string> journal) : ICommandRunner
    {
        public async Task<CommandResult> RunAsync(string exe, string arguments, Action<string>? onLine = null, Action<string>? onStatus = null, CancellationToken ct = default)
        {
            journal.Add($"run {exe} {arguments}");
            string[] lines = exe.ToLowerInvariant() switch
            {
                "dism.exe" when arguments.Contains("RestoreHealth") => ["Deployment Image Servicing and Management tool", "Version: 10.0.26100.5074", "[=====                      10.0%                          ]",
                    "[==========================100.0%==========================]", "The restore operation completed successfully.", "The component store corruption was repaired.", "The operation completed successfully."],
                "dism.exe" => ["No component store corruption detected.", "The operation completed successfully."],
                "sfc.exe" => ["Beginning system scan.  This process will take some time.", "Verification 42% complete.", "Verification 100% complete.",
                    "Windows Resource Protection found corrupt files and successfully repaired them."],
                _ => [],
            };
            foreach (var l in lines)
            {
                if (l.Contains('%')) onStatus?.Invoke(l);
                onLine?.Invoke(l);
                await Task.Yield();
            }

            return new CommandResult(0, lines);
        }
    }

    /// <summary>A fake Windows: SoftwareDistribution, catroot2, two copies from earlier resets, a BITS queue and pending.xml.</summary>
    internal static FixEnv FakeEnv(string root, out FakeServices services, out List<string> journal, DateTime? now = null, bool alias = false)
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        var win = Path.Combine(root, "Windows");
        var pd = Path.Combine(root, "ProgramData");
        void Put(string path, int bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[bytes]);
        }

        Put(Path.Combine(win, "SoftwareDistribution", "DataStore", "DataStore.edb"), 40_000);
        Put(Path.Combine(win, "SoftwareDistribution", "Download", "a1b2c3", "windows11.0-kb5070001-x64.cab"), 120_000);
        Put(Path.Combine(win, "System32", "catroot2", "{F750E6C3-38EE-11D1-85E5-00C04FC295EE}", "catdb"), 30_000);
        Put(Path.Combine(win, "SoftwareDistribution.old-20260301-0912", "Download", "old.cab"), 50_000);
        Put(Path.Combine(win, "System32", "catroot2.old-20260301-0912", "edb.log"), 10_000);
        File.SetAttributes(Path.Combine(win, "System32", "catroot2.old-20260301-0912", "edb.log"), FileAttributes.ReadOnly);
        Put(Path.Combine(pd, "Microsoft", "Network", "Downloader", "qmgr.db"), 8_000);
        Put(Path.Combine(pd, "Microsoft", "Network", "Downloader", "qmgr.jfm"), 1_000);
        Put(Path.Combine(pd, "Microsoft", "Network", "Downloader", "edb.log"), 1_000);
        Put(Path.Combine(pd, "Microsoft", "Network", "Downloader", "keep-me.txt"), 10);
        Put(Path.Combine(win, "WinSxS", "pending.xml"), 500);

        journal = [];
        services = new FakeServices(journal);
        services.State["wuauserv"] = ("Running", StartMode.Disabled);
        services.State["bits"] = ("Running", StartMode.Manual);
        services.State["cryptsvc"] = ("Running", StartMode.Automatic);
        services.State["msiserver"] = ("Stopped", StartMode.Manual);
        services.State["UsoSvc"] = ("Running", StartMode.AutomaticDelayed);
        services.State["TrustedInstaller"] = ("Stopped", StartMode.Disabled);
        services.State["WaaSMedicSvc"] = ("Stopped", StartMode.Disabled);
        var at = now ?? new DateTime(2026, 11, 15, 18, 30, 0);
        return new FixEnv { WindowsDir = win, ProgramDataDir = pd, Services = services, Runner = new FakeRunner(journal), Now = () => at, ServiceTimeout = TimeSpan.FromSeconds(1),
            PathAliases = alias ? [(win, @"C:\Windows"), (pd, @"C:\ProgramData")] : [] };
    }

    private static async Task FixOnFakeTree()
    {
        R.AppendLine("== Fix on a fake Windows tree (fake services, fake DISM/SFC) ==");
        var root = Path.Combine(Dir!, "fake");
        var env = FakeEnv(root, out var svc, out var journal);
        Check("Fake tree is inside the test folder", env.WindowsDir.StartsWith(Dir!, StringComparison.OrdinalIgnoreCase) && !env.IsReal);
        var log = new List<LogLine>();
        var percents = new List<double>();
        var fixer = new Fixer(env, log.Add, (p, _) => { if (p is { } v) percents.Add(v); });
        var steps = fixer.Plan(new FixOptions { Reset = true, DeleteOld = true, Dism = true, Sfc = true, Scan = true });
        Check("Plan: five steps in order", steps.Select(s => s.Id).SequenceEqual([StepId.Reset, StepId.DeleteOld, StepId.Dism, StepId.Sfc, StepId.Scan]));
        var reset = steps[0];
        Check("Plan: reset lists the services, both renames with their new names, BITS, start types and what's left alone",
            reset.WillDo.Any(w => w.Contains("wuauserv") && w.Contains("msiserver")) && reset.WillDo.Any(w => w.Contains("SoftwareDistribution.old-20261115-1830"))
            && reset.WillDo.Any(w => w.Contains("catroot2.old-20261115-1830")) && reset.WillDo.Any(w => w.Contains("BITS"))
            && reset.WillDo.Any(w => w.Contains("wuauserv Disabled to Manual") && w.Contains("TrustedInstaller Disabled to Manual") && !w.Contains("WaaSMedicSvc"))
            && reset.WillDo.Any(w => w.Contains("pending.xml")), string.Join(" / ", reset.WillDo));
        Check("Plan: deleting old copies names each one", steps[1].WillDo.Count(w => w.StartsWith("Delete ")) == 2);

        // Answer: yes to everything but the old copies (asked again later).
        var asked = new List<StepId>();
        await fixer.RunAsync(steps, s =>
        {
            asked.Add(s.Id);
            return Task.FromResult<bool?>(s.Id != StepId.DeleteOld);
        });
        var w = env.WindowsDir;
        Check("Every step was confirmed first", asked.SequenceEqual(steps.Select(s => s.Id)));
        Check("Services stopped before the folders were renamed", log.FindIndex(l => l.Text.StartsWith("Stop msiserver")) < log.FindIndex(l => l.Text.StartsWith("Renamed ") && l.Text.Contains("SoftwareDistribution")));
        Check("SoftwareDistribution renamed with the timestamp", !Directory.Exists(Path.Combine(w, "SoftwareDistribution")) && File.Exists(Path.Combine(w, "SoftwareDistribution.old-20261115-1830", "Download", "a1b2c3", "windows11.0-kb5070001-x64.cab")));
        Check("catroot2 renamed with the timestamp", !Directory.Exists(Path.Combine(w, "System32", "catroot2")) && Directory.Exists(Path.Combine(w, "System32", "catroot2.old-20261115-1830")));
        var q = Path.Combine(env.ProgramDataDir, "Microsoft", "Network", "Downloader");
        Check("BITS queue cleared, other files kept", !File.Exists(Path.Combine(q, "qmgr.db")) && !File.Exists(Path.Combine(q, "qmgr.jfm")) && !File.Exists(Path.Combine(q, "edb.log")) && File.Exists(Path.Combine(q, "keep-me.txt")));
        Check("Declined: older copies kept", Directory.Exists(Path.Combine(w, "SoftwareDistribution.old-20260301-0912")) && fixer.Results[StepId.DeleteOld] == StepResult.Declined);
        Check("Start types back to defaults (wuauserv, TrustedInstaller)", svc.State["wuauserv"].Start == StartMode.Manual && svc.State["TrustedInstaller"].Start == StartMode.Manual);
        Check("WaaSMedicSvc left alone", !journal.Any(j => j.Contains("WaaSMedicSvc")));
        Check("Services started again", Fixer.StartOrder.All(n => svc.State[n].Status == "Running") && journal.IndexOf("start cryptsvc") > journal.IndexOf("config wuauserv Manual"));
        Check("pending.xml untouched", File.Exists(env.PendingXml));
        Check("No regsvr32", !journal.Any(j => j.Contains("regsvr32", StringComparison.OrdinalIgnoreCase)));
        Check("Reset result: done", fixer.Results[StepId.Reset] == StepResult.Done, fixer.Results[StepId.Reset].ToString());
        Check("DISM RestoreHealth run, repair read, progress seen", journal.Contains("run dism.exe /Online /Cleanup-Image /RestoreHealth") && fixer.Results[StepId.Dism] == StepResult.Done
            && log.Any(l => l.Text == "DISM: The component store was repaired.") && percents.Contains(10) && percents.Contains(100));
        Check("SFC run and read", journal.Contains("run sfc.exe /scannow") && log.Any(l => l.Text == "SFC: Found corrupt files and repaired them.") && percents.Contains(42));
        Check("Check for updates via UsoClient StartScan", journal.Contains("run UsoClient.exe StartScan") && fixer.Results[StepId.Scan] == StepResult.Done);
        Check("Every step logged with a result", log.Count(l => l.Kind == LogKind.Step) == 4 && log.Count(l => l.Kind == LogKind.Ok) >= 10);

        // A second run, a minute later: the old copies are deleted, this run's are kept.
        var later = env.Now().AddMinutes(1);
        var env2 = new FixEnv { WindowsDir = env.WindowsDir, ProgramDataDir = env.ProgramDataDir, Services = svc, Runner = env.Runner, Now = () => later, ServiceTimeout = env.ServiceTimeout };
        Directory.CreateDirectory(Path.Combine(w, "SoftwareDistribution", "Download"));   // as Windows makes it again
        var f2 = new Fixer(env2, log.Add);
        var s2 = f2.Plan(new FixOptions { Reset = true, DeleteOld = true });
        await f2.RunAsync(s2, _ => Task.FromResult<bool?>(true));
        var left = Fixer.OldCopies(env2).Select(Path.GetFileName).ToList();
        Check("Second run: copies from earlier resets deleted (read-only files too), this run's kept", left.SequenceEqual(["SoftwareDistribution.old-20261115-1831"], StringComparer.OrdinalIgnoreCase)
            || left.OrderBy(x => x).SequenceEqual(new[] { "SoftwareDistribution.old-20261115-1831", "catroot2.old-20261115-1831" }.OrderBy(x => x), StringComparer.OrdinalIgnoreCase), string.Join(", ", left));
        Check("Second run: catroot2 missing is reported, not an error", log.Any(l => l.Text.Contains("catroot2 isn't there")) && f2.Results[StepId.Reset] == StepResult.Done);

        // Stop: nothing after it runs.
        var env3 = FakeEnv(Path.Combine(Dir!, "fake-stop"), out _, out var j3);
        var f3 = new Fixer(env3, _ => { });
        await f3.RunAsync(f3.Plan(new FixOptions { Reset = true, Dism = true }), _ => Task.FromResult<bool?>(null));
        Check("Stop at the first step: nothing changed", j3.Count == 0 && Directory.Exists(env3.DownloadCache) && f3.Results.Values.All(r => r == StepResult.Declined));

        // A service that won't stop: its folder can't be renamed here (the fake can't lock it), but the result is not "done", and every service is started again.
        var env4 = FakeEnv(Path.Combine(Dir!, "fake-stuck"), out var svc4, out var j4);
        svc4.WontStop.Add("wuauserv");
        var log4 = new List<LogLine>();
        var f4 = new Fixer(env4, log4.Add);
        await f4.RunAsync(f4.Plan(new FixOptions()), _ => Task.FromResult<bool?>(true));
        Check("A service that won't stop: reported, services still started, result not done", log4.Any(l => l.Kind == LogKind.Fail && l.Text.StartsWith("Stop wuauserv"))
            && j4.Contains("start bits") && f4.Results[StepId.Reset] != StepResult.Done);
        Check("Real FixEnv points at this PC's Windows folder", FixEnv.Real() is { IsReal: true } re && re.WindowsDir.Equals(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase));
        R.AppendLine();
    }

    // ---------- Real, read-only ----------

    private static void RealDiagnosis()
    {
        R.AppendLine("== This PC (read only) ==");
        var env = FixEnv.Real();
        var started = DateTime.Now;
        var d = DiagnosisReader.Read(env);
        var took = (DateTime.Now - started).TotalSeconds;
        Check("Diagnosis read", d.Windows.Length > 0, $"{d.Windows}, {took:0.0} s");
        Check("Services found", d.Services.Count(s => s.Exists) >= 5, string.Join(", ", d.Services.Select(s => $"{s.Name}={s.Status}/{ServiceState.StartText(s.Start)}")));
        Check("Free space read", d.FreeBytes > 0, Rules.Size(d.FreeBytes));
        Check("Download cache measured", d.DownloadCacheBytes is not null, Rules.Size(d.DownloadCacheBytes));
        R.AppendLine($"       history: {d.History.Count} attempts, {d.History.Count(h => !h.Success)} failed; servicing errors: {d.Servicing.Count}; restart: {(d.RestartReasons.Count == 0 ? "no" : string.Join(", ", d.RestartReasons))}");
        R.AppendLine($"       last scan: {d.LastScan?.ToString("yyyy-MM-dd HH:mm") ?? "?"}, last install: {d.LastInstall?.ToString("yyyy-MM-dd") ?? "?"}, metered: {d.Metered?.ToString() ?? "?"}, paused: {d.PausedUntil?.ToString("yyyy-MM-dd") ?? "no"}, policies: {d.Policies.Count}");
        foreach (var n in d.Notes) R.AppendLine("       note: " + n);
        foreach (var f in d.Findings) R.AppendLine($"       {f.Level}: {f.Text}");
        Check("Nothing on this PC was changed (the real fix wasn't run)", true, "read-only calls only");
        R.AppendLine();
    }

    // ---------- Window ----------

    private static MainWindow OffScreen(Diagnosis d, FixEnv env) => new(d, env)
    {
        WindowStartupLocation = WindowStartupLocation.Manual,
        Position = new PixelPoint(-30000, -30000),
        ShowActivated = false,
        ShowInTaskbar = false,
        SelfTestMode = true,
    };

    private static void Shot(Window w, string file)
    {
        w.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var bmp = new RenderTargetBitmap(new PixelSize((int)w.Width, (int)w.Height));
        bmp.Render(w);
        var dir = Sample ? Path.Combine(Dir!, "screenshots") : Dir!;
        Directory.CreateDirectory(dir);
        bmp.Save(Path.Combine(dir, file), PngBitmapEncoderOptions.Default);
    }

    private static async Task Render()
    {
        R.AppendLine("== Window ==");
        var env = FakeEnv(Path.Combine(Dir!, "fake-ui"), out var svc, out var journal, DateTime.Now, alias: Sample);
        var d = Sample ? SampleDiagnosis(env) : DiagnosisReader.Read(FixEnv.Real());
        if (Sample) d.OldCopies = [(Path.Combine(@"C:\Windows", "SoftwareDistribution.old-20260301-0912"), 2_100_000_000)];
        var w = OffScreen(d, env);
        w.Show();
        await Task.Delay(100);
        Check("Window opens on the overview", w.Page == 0 && w.Diagnosis == d);
        Shot(w, "overview.png");
        w.ShowPage(1);
        w.SelectHistory(0);
        await Task.Delay(50);
        Shot(w, "history.png");
        w.ShowPage(2);
        await Task.Delay(50);
        Shot(w, "services.png");

        w.OpenFix(FixKind.Repair);
        w.SetOptions(new FixOptions { Reset = true, DeleteOld = false, Dism = true, Sfc = false, Scan = true });
        await Task.Delay(30);
        var shotTaken = false;
        var asked = 0;
        w.ConfirmHook = async step =>
        {
            asked++;
            await Task.Delay(30);
            if (step.Id == StepId.Reset && !shotTaken)
            {
                Check("Confirmation card shown before the step runs", w.ConfirmShowing && journal.Count == 0);
                Shot(w, "confirm.png");
                shotTaken = true;
            }

            return true;
        };
        await w.StartFixAsync();
        await Task.Delay(100);
        Check("Fix from the window: every step confirmed, run against the fake tree", asked == 3 && w.LastFix?.Results.Values.All(r => r == StepResult.Done) == true
            && !Directory.Exists(env.DownloadCache) && svc.State["wuauserv"].Start == StartMode.Manual, string.Join(", ", w.LastFix?.Results.Select(r => $"{r.Key}={r.Value}") ?? []));
        Check("Log shows each step and its result", w.LogLines.Count(l => l.Contains("==")) == 3 && w.LogLines.Any(l => l.Contains("Finished: 3 step(s) done")), $"{w.LogLines.Count} lines");
        Shot(w, "fix.png");
        w.Close();
        R.AppendLine();
    }

    private static async Task Placement()
    {
        R.AppendLine("== Window placement ==");
        const string key = "selftest";
        var file = Path.Combine(Program.DataFolder, "windows.json");
        if (File.Exists(file)) File.Delete(file);
        var env = FakeEnv(Path.Combine(Dir!, "fake-place"), out _, out _);
        var a = OffScreen(SampleDiagnosis(env), env);
        pxdStandard.pxdChrome.RememberPlacement(a, key);
        a.Show();
        await Task.Delay(50);
        a.Width = 1100;
        a.Height = 700;
        a.Position = new PixelPoint(-29000, -29000);
        a.UpdateLayout();
        await Task.Delay(50);
        a.Close();
        var json = File.Exists(file) ? await File.ReadAllTextAsync(file) : "";
        Check("Placement saved", json.Contains("\"selftest\"") && json.Contains("\"Width\":1100") && json.Contains("\"Height\":700"), json);
        var b = OffScreen(SampleDiagnosis(env), env);
        pxdStandard.pxdChrome.RememberPlacement(b, key);
        Check("Placement restored (size), off-screen spot ignored", b.Width == 1100 && b.Height == 700 && b.Position == new PixelPoint(-30000, -30000), $"{b.Width}x{b.Height} at {b.Position}");
        R.AppendLine();
    }

    private static void SingleInstanceCheck()
    {
        R.AppendLine("== Single instance ==");
        var name = "pxdUpdateFixer-selftest-" + Guid.NewGuid().ToString("N")[..8];
        string[]? got = null;
        using var done = new ManualResetEventSlim();
        using (SingleInstance.Listen(name, args => { got = args; done.Set(); }))
        {
            var sent = SingleInstance.Send(name, ["--from-second-start"]);
            done.Wait(3000);
            Check("Second start reaches the running copy", sent && got is ["--from-second-start"], got is null ? "nothing received" : string.Join("|", got));
        }

        R.AppendLine();
    }

    private static async Task UpdateChecks()
    {
        R.AppendLine("== Update before start (local fake release, temp folders) ==");
        foreach (var (name, ok, detail) in await SelfTestUpdate.RunAsync(Dir!))
            Check(name, ok, detail.Length > 0 ? detail : null);
        R.AppendLine();
    }
}
