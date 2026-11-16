namespace pxdUpdateFixer.Core;

public enum Level { Good, Info, Warn, Bad }

public enum StartMode { Unknown, Automatic, AutomaticDelayed, Manual, Disabled }

/// <summary>A service Windows Update depends on: how it is now and how Windows ships it.</summary>
public sealed record ServiceState(string Name, string Display, string Status, StartMode Start, StartMode Default, bool Exists, bool Protected)
{
    public bool Disabled => Start == StartMode.Disabled;

    public static string StartText(StartMode m) => m switch
    {
        StartMode.Automatic => "Automatic",
        StartMode.AutomaticDelayed => "Automatic (delayed)",
        StartMode.Manual => "Manual",
        StartMode.Disabled => "Disabled",
        _ => "?",
    };
}

/// <summary>One install attempt from the update history (event 19 = installed, 20 = failed).</summary>
public sealed record HistoryEntry(DateTime When, string Title, bool Success, uint? Code)
{
    public bool StoreApp => Title.StartsWith("Store app ", StringComparison.Ordinal);
    public ErrorInfo? Error => Code is { } c ? ErrorCodes.Explain(c) : null;
}

public sealed record PendingUpdate(string Title, string Kb, long SizeBytes, bool Downloaded);

/// <summary>A servicing (CBS) error found in the Setup event log or the end of CBS.log.</summary>
public sealed record ServicingError(DateTime? When, uint Code, string Source, string Line);

/// <summary>Something worth saying about this PC's updates, worst first on the page.</summary>
public sealed record Finding(Level Level, string Text, string Advice, FixKind Kind = FixKind.None);

/// <summary>Everything the read-only diagnosis found. Fields stay null when they couldn't be read.</summary>
public sealed class Diagnosis
{
    public DateTime Taken { get; set; } = DateTime.Now;
    public string Windows { get; set; } = "";
    public bool Elevated { get; set; }
    public List<ServiceState> Services { get; set; } = [];
    public List<HistoryEntry> History { get; set; } = [];
    public List<ServicingError> Servicing { get; set; } = [];
    public List<PendingUpdate>? Pending { get; set; }
    public string? PendingNote { get; set; }
    public List<string> RestartReasons { get; set; } = [];
    public long? FreeBytes { get; set; }
    public long? TotalBytes { get; set; }
    public long? DownloadCacheBytes { get; set; }
    public long? CatrootBytes { get; set; }
    public List<(string Path, long Bytes)> OldCopies { get; set; } = [];
    public Dictionary<string, string> Policies { get; set; } = [];
    public DateTime? PausedUntil { get; set; }
    public bool? Metered { get; set; }
    public bool MeteredDownloadsAllowed { get; set; }
    public DateTime? LastScan { get; set; }
    public DateTime? LastInstall { get; set; }
    public string? ComponentStore { get; set; }
    public Level ComponentStoreLevel { get; set; } = Level.Info;
    public List<string> Notes { get; set; } = [];

    public string? WsusServer => Policies.GetValueOrDefault("WUServer");
    public List<Finding> Findings => Rules.Judge(this);
}
