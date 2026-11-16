using System.Globalization;
using System.Runtime.InteropServices;

namespace pxdUpdateFixer.Core;

public enum StepId { Reset, DeleteOld, Dism, Sfc, Scan }

public enum StepResult { Done, Partly, Failed, Skipped, Declined }

public enum LogKind { Step, Info, Ok, Warn, Fail, Output }

public sealed record LogLine(DateTime When, LogKind Kind, string Text);

/// <summary>One step of the fix and, in plain words, everything it will do (shown before it is confirmed).</summary>
public sealed record FixStep(StepId Id, string Title, IReadOnlyList<string> WillDo, string Time);

public sealed class FixOptions
{
    public bool Reset { get; set; } = true;
    public bool DeleteOld { get; set; }
    public bool Dism { get; set; }
    public bool Sfc { get; set; }
    public bool Scan { get; set; }
}

/// <summary>
/// The Windows Update fix. Every change goes through <see cref="FixEnv"/> (its folders, service control and command
/// runner), so the self-test runs all of it against a fake folder tree and fake services. Never touches pending.xml,
/// never re-registers DLLs (not needed since Windows 8), never changes WaaSMedicSvc (Windows protects it).
/// </summary>
public sealed class Fixer(FixEnv env, Action<LogLine> log, Action<double?, string>? progress = null)
{
    /// <summary>The suffix of this run's renamed folders: SoftwareDistribution.old-20261115-1830.</summary>
    public string Stamp { get; } = ".old-" + env.Now().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);

    public List<string> MadeThisRun { get; } = [];
    public Dictionary<StepId, StepResult> Results { get; } = [];

    private void Log(LogKind k, string text) => log(new LogLine(env.Now(), k, text));

    /// <summary>Folders an earlier reset left: SoftwareDistribution.old* and catroot2.old*.</summary>
    public static List<string> OldCopies(FixEnv env)
    {
        var list = new List<string>();
        void Find(string dir, string name)
        {
            try
            {
                if (Directory.Exists(dir))
                    list.AddRange(Directory.GetDirectories(dir, name + ".old*").Where(p => !Path.GetFileName(p).Equals(name, StringComparison.OrdinalIgnoreCase)));
            }
            catch
            {
                /* not readable */
            }
        }

        Find(env.WindowsDir, "SoftwareDistribution");
        Find(Path.Combine(env.WindowsDir, "System32"), "catroot2");
        return list.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private string Target(string folder)
    {
        var t = folder + Stamp;
        for (var i = 2; Directory.Exists(t) || File.Exists(t); i++) t = folder + Stamp + "-" + i;
        return t;
    }

    /// <summary>The chosen steps with what each will do on this PC (its real folder names, sizes and service start types).</summary>
    public List<FixStep> Plan(FixOptions o)
    {
        var steps = new List<FixStep>();
        if (o.Reset)
        {
            var w = new List<string>
            {
                "Stop " + string.Join(", ", Rules.ResetServices.Select(n => $"{Display(n)} ({n})")) + ".",
                Directory.Exists(env.DownloadCache)
                    ? $"Rename {env.Show(env.DownloadCache)} to {Path.GetFileName(Target(env.DownloadCache))} ({Rules.Size(DiagnosisReader.FolderSize(env.DownloadCache))}). It is the update download cache and database; Windows makes a fresh one. Installed updates stay installed; the history list in Settings may start empty."
                    : $"{env.Show(env.DownloadCache)} isn't there; nothing to rename.",
                Directory.Exists(env.Catroot2)
                    ? $"Rename {env.Show(env.Catroot2)} to {Path.GetFileName(Target(env.Catroot2))}. It is the cache of update signatures; Windows rebuilds it."
                    : $"{env.Show(env.Catroot2)} isn't there; nothing to rename.",
                $"Clear the BITS download queue (the qmgr files in {env.Show(env.BitsQueue)}).",
            };
            var changes = StartTypeChanges();
            w.Add(changes.Count == 0
                ? "Service start types are already Windows' defaults; none are changed."
                : "Set start types back to Windows' defaults: " + string.Join(", ", changes.Select(c => $"{c.Name} {ServiceState.StartText(c.From)} to {ServiceState.StartText(c.To)}")) + ".");
            w.Add("Start " + string.Join(", ", StartOrder) + " again.");
            w.Add("Left alone: pending.xml, installed updates, Windows Update Medic (WaaSMedicSvc). No DLLs are re-registered (modern Windows doesn't need it).");
            steps.Add(new FixStep(StepId.Reset, "Reset Windows Update components", w, "about a minute"));
        }

        if (o.DeleteOld)
        {
            var old = OldCopies(env);
            var w = old.Count == 0 && !o.Reset
                ? new List<string> { "There are no copies from an earlier reset." }
                : old.Select(p => $"Delete {env.Show(p)} ({Rules.Size(DiagnosisReader.FolderSize(p))}) for good.").ToList();
            if (w.Count == 0) w.Add("Delete the copies from earlier resets for good (there are none yet).");
            w.Add("The copies made by this run are kept, in case something needs them.");
            steps.Add(new FixStep(StepId.DeleteOld, "Delete copies from earlier resets", w, "seconds"));
        }

        if (o.Dism)
            steps.Add(new FixStep(StepId.Dism, "Repair the component store (DISM RestoreHealth)", [
                "Run DISM /Online /Cleanup-Image /RestoreHealth.",
                "It compares Windows' component store with Microsoft's copy and downloads replacements for damaged parts (needs internet; uses Windows Update as the source).",
                "Nothing is removed. Restart afterwards if it says it repaired something.",
            ], "10 to 30 minutes"));
        if (o.Sfc)
            steps.Add(new FixStep(StepId.Sfc, "Check system files (SFC /scannow)", [
                "Run sfc /scannow.",
                "It checks every protected Windows file and puts back damaged ones from the component store (run DISM first so that store is healthy).",
            ], "5 to 15 minutes"));
        if (o.Scan)
            steps.Add(new FixStep(StepId.Scan, "Check for updates now", [
                "Ask Windows Update to look for updates (UsoClient StartScan), as Check for updates in Settings does.",
                "Updates it finds download and install as Windows normally would.",
            ], "seconds to start"));
        return steps;
    }

    private static string Display(string name) => Rules.KnownServices.FirstOrDefault(k => k.Name == name).Display ?? name;

    public static readonly string[] StartOrder = ["cryptsvc", "bits", "wuauserv", "msiserver"];

    public List<(string Name, StartMode From, StartMode To)> StartTypeChanges() =>
        Rules.KnownServices.Where(k => !k.Protected)
            .Select(k => (k, s: env.Services.Get(k.Name)))
            .Where(x => x.s is not null && x.s.Start != StartMode.Unknown && x.s.Start != x.k.Default)
            .Select(x => (x.k.Name, x.s!.Start, x.k.Default)).ToList();

    /// <summary>Runs the steps in order; each one is first shown to <paramref name="confirm"/> and runs only when it says yes.</summary>
    public async Task RunAsync(IReadOnlyList<FixStep> steps, Func<FixStep, Task<bool?>> confirm, CancellationToken ct = default)
    {
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            var yes = await confirm(step);
            if (yes is null)
            {
                Log(LogKind.Info, "Stopped: the remaining steps were not run.");
                foreach (var rest in steps.SkipWhile(s => s != step)) Results[rest.Id] = StepResult.Declined;
                return;
            }

            if (yes == false)
            {
                Results[step.Id] = StepResult.Declined;
                Log(LogKind.Info, $"Skipped: {step.Title}.");
                continue;
            }

            Log(LogKind.Step, step.Title);
            StepResult r;
            try
            {
                r = step.Id switch
                {
                    StepId.Reset => await ResetAsync(),
                    StepId.DeleteOld => DeleteOld(),
                    StepId.Dism => await RepairAsync("dism", "dism.exe", "/Online /Cleanup-Image /RestoreHealth", ct),
                    StepId.Sfc => await RepairAsync("sfc", "sfc.exe", "/scannow", ct),
                    StepId.Scan => await ScanAsync(),
                    _ => StepResult.Skipped,
                };
            }
            catch (Exception ex)
            {
                Log(LogKind.Fail, $"{step.Title} stopped with an error: {ex.Message}");
                r = StepResult.Failed;
            }

            Results[step.Id] = r;
            progress?.Invoke(null, "");
        }
    }

    public async Task<StepResult> ResetAsync()
    {
        var problems = 0;
        var stopped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changes = StartTypeChanges();

        foreach (var n in Rules.ResetServices)
        {
            progress?.Invoke(null, $"Stopping {n}...");
            if (env.Services.Get(n) is null)
            {
                Log(LogKind.Warn, $"{n}: there is no such service.");
                continue;
            }

            // A disabled service can't be started later, but stopping it is fine.
            var (ok, msg) = await env.Services.StopAsync(n, env.ServiceTimeout);
            if (ok) stopped.Add(n);
            else problems++;
            Log(ok ? LogKind.Ok : LogKind.Fail, $"Stop {n}: {msg}");
        }

        var renamed = 0;
        foreach (var (dir, needs) in new[] { (env.DownloadCache, "wuauserv"), (env.Catroot2, "cryptsvc") })
        {
            if (!Directory.Exists(dir))
            {
                Log(LogKind.Info, $"{env.Show(dir)} isn't there; nothing to rename.");
                continue;
            }

            var to = Target(dir);
            try
            {
                Directory.Move(dir, to);
                MadeThisRun.Add(to);
                renamed++;
                Log(LogKind.Ok, $"Renamed {env.Show(dir)} to {Path.GetFileName(to)}.");
            }
            catch (Exception ex)
            {
                problems++;
                Log(LogKind.Fail, $"Couldn't rename {env.Show(dir)}{(stopped.Contains(needs) ? "" : $" ({needs} is still running)")}: {ex.Message}");
            }
        }

        if (stopped.Contains("bits"))
        {
            var removed = 0;
            try
            {
                if (Directory.Exists(env.BitsQueue))
                    foreach (var f in Directory.GetFiles(env.BitsQueue).Where(f => Path.GetFileName(f).StartsWith("qmgr", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).StartsWith("edb", StringComparison.OrdinalIgnoreCase)))
                    {
                        File.Delete(f);
                        removed++;
                    }

                Log(LogKind.Ok, removed == 0 ? "BITS queue: already empty." : $"BITS queue cleared ({removed} file{(removed == 1 ? "" : "s")}).");
            }
            catch (Exception ex)
            {
                problems++;
                Log(LogKind.Fail, $"Couldn't clear the BITS queue: {ex.Message}");
            }
        }
        else
        {
            Log(LogKind.Warn, "BITS queue left as it is (BITS didn't stop).");
        }

        foreach (var (name, from, to) in changes)
        {
            var (ok, msg) = await env.Services.SetStartAsync(name, to);
            if (!ok) problems++;
            Log(ok ? LogKind.Ok : LogKind.Fail, $"Start type of {name}: {ServiceState.StartText(from)} to {ServiceState.StartText(to)}{(ok ? "" : " failed: " + msg)}.");
        }

        if (changes.Count == 0) Log(LogKind.Info, "Start types were already Windows' defaults.");

        foreach (var n in StartOrder)
        {
            if (env.Services.Get(n) is not { } s) continue;
            if (s.Start == StartMode.Disabled)
            {
                Log(LogKind.Warn, $"Start {n}: left stopped (it is disabled).");
                continue;
            }

            progress?.Invoke(null, $"Starting {n}...");
            var (ok, msg) = await env.Services.StartAsync(n, env.ServiceTimeout);
            if (!ok) problems++;
            Log(ok ? LogKind.Ok : LogKind.Fail, $"Start {n}: {msg}");
        }

        Log(LogKind.Info, "pending.xml and installed updates were not touched.");
        var result = problems == 0 ? StepResult.Done : renamed == 0 ? StepResult.Failed : StepResult.Partly;
        Log(result == StepResult.Done ? LogKind.Ok : LogKind.Warn, result == StepResult.Done
            ? "Reset finished. Restart Windows, then check for updates."
            : $"Reset finished with {problems} problem(s); see above. A restart, then running it again, often clears them.");
        return result;
    }

    public StepResult DeleteOld()
    {
        var keep = new HashSet<string>(MadeThisRun, StringComparer.OrdinalIgnoreCase);
        var old = OldCopies(env).Where(p => !keep.Contains(p)).ToList();
        if (old.Count == 0)
        {
            Log(LogKind.Info, "No copies from earlier resets to delete.");
            return StepResult.Done;
        }

        var failed = 0;
        foreach (var p in old)
        {
            try
            {
                var size = DiagnosisReader.FolderSize(p);
                ClearReadOnly(p);
                Directory.Delete(p, recursive: true);
                Log(LogKind.Ok, $"Deleted {env.Show(p)} ({Rules.Size(size)}).");
            }
            catch (Exception ex)
            {
                failed++;
                Log(LogKind.Fail, $"Couldn't delete {env.Show(p)}: {ex.Message}");
            }
        }

        return failed == 0 ? StepResult.Done : failed == old.Count ? StepResult.Failed : StepResult.Partly;
    }

    private static void ClearReadOnly(string dir)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            try
            {
                var a = File.GetAttributes(f);
                if (a.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(f, a & ~FileAttributes.ReadOnly);
            }
            catch
            {
                /* Delete reports it */
            }
    }

    public async Task<StepResult> RepairAsync(string tool, string exe, string args, CancellationToken ct)
    {
        Log(LogKind.Info, $"Running {exe} {args}");
        progress?.Invoke(0, $"{exe} {args}");
        var r = await env.Runner.RunAsync(exe, args,
            line =>
            {
                if (RepairText.ParsePercent(line) is { } p) progress?.Invoke(p, line);
                else log(new LogLine(env.Now(), LogKind.Output, line));
            },
            status =>
            {
                if (RepairText.ParsePercent(status) is { } p) progress?.Invoke(p, status);
            }, ct);
        var (verdict, outcome) = RepairText.Judge(tool, r.ExitCode, r.Lines);
        Log(outcome switch { Outcome.Good or Outcome.Repaired => LogKind.Ok, Outcome.Warning => LogKind.Warn, _ => LogKind.Fail }, $"{(tool == "sfc" ? "SFC" : "DISM")}: {verdict}");
        return outcome switch { Outcome.Good or Outcome.Repaired => StepResult.Done, Outcome.Warning => StepResult.Partly, _ => StepResult.Failed };
    }

    public async Task<StepResult> ScanAsync()
    {
        CommandResult r;
        try
        {
            r = await env.Runner.RunAsync("UsoClient.exe", "StartScan");
        }
        catch (Exception ex)
        {
            r = new CommandResult(-1, [ex.Message]);
        }

        if (r.ExitCode == 0)
        {
            Log(LogKind.Ok, "Asked Windows Update to check for updates. Watch Settings > Windows Update for what it finds.");
            return StepResult.Done;
        }

        if (env.IsReal)
        {
            // Older builds: the update agent's own "detect now".
            try
            {
                var t = Type.GetTypeFromProgID("Microsoft.Update.AutoUpdate");
                if (t is not null)
                {
                    dynamic au = Activator.CreateInstance(t)!;
                    au.DetectNow();
                    Marshal.ReleaseComObject(au);
                    Log(LogKind.Ok, "Asked Windows Update to check for updates.");
                    return StepResult.Done;
                }
            }
            catch (Exception ex)
            {
                Log(LogKind.Fail, "Couldn't start a check: " + ex.Message);
                return StepResult.Failed;
            }
        }

        Log(LogKind.Fail, $"Couldn't start a check (UsoClient exit code {r.ExitCode}). Use Check for updates in Settings.");
        return StepResult.Failed;
    }
}
