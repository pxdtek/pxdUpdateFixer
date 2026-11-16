using System.Diagnostics;
using System.ServiceProcess;
using Microsoft.Win32;

namespace pxdUpdateFixer.Core;

/// <summary>How a service is right now.</summary>
public sealed record ServiceSnapshot(string Name, string Status, StartMode Start);

/// <summary>Everything the fix does to services goes through this, so the self-test can use a fake one.</summary>
public interface IServiceControl
{
    /// <summary>Null when there is no such service.</summary>
    ServiceSnapshot? Get(string name);
    Task<(bool Ok, string Message)> StopAsync(string name, TimeSpan timeout);
    Task<(bool Ok, string Message)> StartAsync(string name, TimeSpan timeout);
    Task<(bool Ok, string Message)> SetStartAsync(string name, StartMode mode);
}

public sealed record CommandResult(int ExitCode, IReadOnlyList<string> Lines);

/// <summary>Every program the fix starts (DISM, SFC, sc.exe, UsoClient) goes through this.</summary>
public interface ICommandRunner
{
    Task<CommandResult> RunAsync(string exe, string arguments, Action<string>? onLine = null, Action<string>? onStatus = null, CancellationToken ct = default);
}

/// <summary>Where the fix works and what it uses. <see cref="Real"/> is this PC; the self-test builds one on a fake folder tree.</summary>
public sealed class FixEnv
{
    public required string WindowsDir { get; init; }
    public required string ProgramDataDir { get; init; }
    public required IServiceControl Services { get; init; }
    public required ICommandRunner Runner { get; init; }
    public Func<DateTime> Now { get; init; } = () => DateTime.Now;
    public TimeSpan ServiceTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public bool IsReal { get; init; }

    /// <summary>Paths shown differently from where they really are (the screenshots show a fake tree as C:\Windows).</summary>
    public (string Real, string Shown)[] PathAliases { get; init; } = [];

    public string Show(string path)
    {
        foreach (var (real, shown) in PathAliases)
            if (path.StartsWith(real, StringComparison.OrdinalIgnoreCase))
                return shown + path[real.Length..];
        return path;
    }

    public string DownloadCache => Path.Combine(WindowsDir, "SoftwareDistribution");
    public string Catroot2 => Path.Combine(WindowsDir, "System32", "catroot2");
    public string BitsQueue => Path.Combine(ProgramDataDir, "Microsoft", "Network", "Downloader");
    public string PendingXml => Path.Combine(WindowsDir, "WinSxS", "pending.xml");

    public static FixEnv Real()
    {
        var runner = new ProcessRunner();
        return new FixEnv
        {
            WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ProgramDataDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Services = new WindowsServices(runner),
            Runner = runner,
            IsReal = true,
        };
    }
}

/// <summary>Runs a program with its output captured line by line (SFC's UTF-16 and DISM's OEM text both handled).</summary>
public sealed class ProcessRunner : ICommandRunner
{
    /// <summary>
    /// The real 64-bit tool. A 32-bit process asking for System32 is silently sent to SysWOW64, where there is no
    /// sfc.exe; Sysnative reaches the real System32.
    /// </summary>
    public static string SystemExe(string name)
    {
        if (Path.IsPathRooted(name)) return name;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var folder = Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess ? "Sysnative" : "System32";
        return Path.Combine(windows, folder, name);
    }

    public async Task<CommandResult> RunAsync(string exe, string arguments, Action<string>? onLine = null, Action<string>? onStatus = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(SystemExe(exe), arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Environment.SystemDirectory,
        };
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{exe} didn't start.");
        var lines = new List<string>();
        void Line(string l)
        {
            lock (lines) lines.Add(l);
            onLine?.Invoke(l);
        }

        var outReader = new ConsoleOutputReader(Line, s => onStatus?.Invoke(s));
        var errReader = new ConsoleOutputReader(Line, _ => { });
        var err = errReader.PumpAsync(p.StandardError.BaseStream, ct);
        await outReader.PumpAsync(p.StandardOutput.BaseStream, ct);
        await err;
        await p.WaitForExitAsync(ct);
        return new CommandResult(p.ExitCode, lines);
    }
}

/// <summary>This PC's services: state from the service manager, start type from the registry, changes through sc.exe.</summary>
public sealed class WindowsServices(ICommandRunner runner) : IServiceControl
{
    public ServiceSnapshot? Get(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            var status = sc.Status.ToString();   // throws when there is no such service
            return new ServiceSnapshot(sc.ServiceName, status, ReadStart(sc.ServiceName));
        }
        catch
        {
            return null;
        }
    }

    public static StartMode ReadStart(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            if (k?.GetValue("Start") is not int start) return StartMode.Unknown;
            return start switch
            {
                2 => k.GetValue("DelayedAutostart") is int dl && dl == 1 ? StartMode.AutomaticDelayed : StartMode.Automatic,
                3 => StartMode.Manual,
                4 => StartMode.Disabled,
                _ => StartMode.Unknown,
            };
        }
        catch
        {
            return StartMode.Unknown;
        }
    }

    public async Task<(bool Ok, string Message)> StopAsync(string name, TimeSpan timeout)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status == ServiceControllerStatus.Stopped) return (true, "was already stopped");
            if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop(true);
            await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout));
            return (true, "stopped");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return (false, $"didn't stop within {timeout.TotalSeconds:0} seconds");
        }
        catch (Exception ex)
        {
            return (false, ex.InnerException?.Message ?? ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> StartAsync(string name, TimeSpan timeout)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status == ServiceControllerStatus.Running) return (true, "was already running");
            if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
            await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, timeout));
            return (true, "running");
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            return (false, $"didn't start within {timeout.TotalSeconds:0} seconds");
        }
        catch (Exception ex)
        {
            return (false, ex.InnerException?.Message ?? ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> SetStartAsync(string name, StartMode mode)
    {
        var word = mode switch
        {
            StartMode.Automatic => "auto",
            StartMode.AutomaticDelayed => "delayed-auto",
            StartMode.Manual => "demand",
            StartMode.Disabled => "disabled",
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };
        var r = await runner.RunAsync("sc.exe", $"config {name} start= {word}");
        return r.ExitCode == 0 ? (true, "set to " + ServiceState.StartText(mode)) : (false, string.Join(" ", r.Lines).Trim() is { Length: > 0 } m ? m : $"sc.exe exit code {r.ExitCode}");
    }
}
