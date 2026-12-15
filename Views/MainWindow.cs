using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using pxdUpdateFixer.Core;

namespace pxdUpdateFixer.Views;

/// <summary>
/// The whole app: a sidebar (Overview, Update history, Services and settings, Fix), the diagnosis pages and the fix
/// page with its step-by-step confirmation and log. Built in code, pxd neon theme.
/// </summary>
public sealed partial class MainWindow : Window
{
    internal static IBrush Brush(string c) => new SolidColorBrush(Color.Parse(c));
    internal static readonly IBrush Muted = Brush("#8A92A6");
    internal static readonly IBrush Good = Brush("#19F58C");
    internal static readonly IBrush Warn = Brush("#F5B14C");
    internal static readonly IBrush Bad = Brush("#F2666A");
    internal static readonly IBrush Info = Brush("#00C8FF");
    internal static readonly IBrush TextB = Brush("#E8EAF0");
    internal static readonly FontFamily Glyphs = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    internal static readonly FontFamily Mono = new("Cascadia Mono, Consolas, monospace");

    private static readonly (string Name, string Glyph, string Blurb)[] Pages =
    [
        ("Overview", "\uE80F", "What's wrong with Windows Update on this PC, in plain English."),
        ("Update history", "\uE81C", "Every install attempt of the last 90 days, with what each error means."),
        ("Services and settings", "\uE713", "The services updates need, the policies that steer them, and what's waiting."),
        ("Fix", "\uE90F", "Reset Windows Update and repair Windows, one confirmed step at a time."),
    ];

    private readonly FixEnv _env;
    private Diagnosis? _diag;
    private readonly Dictionary<int, Button> _nav = [];
    private readonly Border[] _pages = new Border[4];
    private readonly Border _notice = new() { Classes = { "notice" }, IsVisible = false, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _noticeText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _noticeAction = new() { Classes = { "primary" }, MinHeight = 28, Padding = new Thickness(12, 2), Margin = new Thickness(8, 0, 0, 0), IsVisible = false };
    private Action? _noticeDo;
    private readonly TextBlock _status = new() { Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ProgressBar _progress = new() { Width = 200, IsIndeterminate = true, IsVisible = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _title = new() { FontSize = 22, FontWeight = FontWeight.Bold };
    private readonly TextBlock _subtitle = new() { Classes = { "muted" }, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
    private readonly StackPanel _headButtons = new() { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
    private int _page;
    private bool _busy;
    private bool _failuresOnly = true;
    private int _historyPick = -1;

    public bool SelfTestMode { get; set; }
    public Diagnosis? Diagnosis => _diag;
    public int Page => _page;
    public bool Busy => _busy;

    public MainWindow() : this(null, null)
    {
    }

    /// <param name="diag">A fixed diagnosis (self-test, screenshots); null reads this PC.</param>
    /// <param name="env">Where the fix works; null is this PC.</param>
    public MainWindow(Diagnosis? diag, FixEnv? env)
    {
        _env = env ?? FixEnv.Real();
        Title = "pxd Update Fixer";
        Icon = BrandIcon.Window();
        Width = 1180;
        Height = 800;
        MinWidth = 960;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("230,*") };
        body.Children.Add(BuildSidebar());
        var main = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Margin = new Thickness(22, 16, 22, 10) };
        Grid.SetColumn(main, 1);
        body.Children.Add(main);

        var ng = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        ng.Children.Add(_noticeText);
        _noticeAction.Click += (_, _) =>
        {
            var act = _noticeDo;
            _notice.IsVisible = false;
            act?.Invoke();
        };
        Grid.SetColumn(_noticeAction, 1);
        ng.Children.Add(_noticeAction);
        var dismiss = new Button { Content = "Dismiss", Classes = { "ghost" }, MinHeight = 28, Padding = new Thickness(10, 2), Margin = new Thickness(8, 0, 0, 0) };
        dismiss.Click += (_, _) => _notice.IsVisible = false;
        Grid.SetColumn(dismiss, 2);
        ng.Children.Add(dismiss);
        _notice.Child = ng;
        main.Children.Add(_notice);

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 14) };
        var left = new StackPanel();
        left.Children.Add(_title);
        left.Children.Add(_subtitle);
        head.Children.Add(left);
        Grid.SetColumn(_headButtons, 1);
        head.Children.Add(_headButtons);
        Grid.SetRow(head, 1);
        main.Children.Add(head);

        var stage = new Grid();
        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i] = new Border { IsVisible = false };
            stage.Children.Add(_pages[i]);
        }

        Grid.SetRow(stage, 2);
        main.Children.Add(stage);

        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 10, 0, 0) };
        bar.Children.Add(_status);
        Grid.SetColumn(_progress, 1);
        bar.Children.Add(_progress);
        Grid.SetRow(bar, 3);
        main.Children.Add(bar);

        Content = pxdStandard.pxdChrome.Wrap(this, body, Title, BrandIcon.Render(36));
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.F5 && !_busy) _ = DiagnoseAsync();
        };

        if (Program.LimitedReason is { } why)
            ShowNotice(why, "Restart as administrator", () =>
            {
                if (Elevation.RestartElevated(["--elevated"]) is null) Close();
            });

        _pages[3].Child = BuildFixPage();
        if (diag is not null)
        {
            SetDiagnosis(diag);
        }
        else
        {
            _status.Text = "Reading Windows Update's state...";
            Opened += async (_, _) => await DiagnoseAsync();
        }

        ShowPage(0);
    }

    // ---------- Shell ----------

    private Control BuildSidebar()
    {
        var dock = new DockPanel { Background = Brush("#0B0E13") };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(16, 16, 16, 18) };
        head.Children.Add(new Image { Source = BrandIcon.Render(72), Width = 36, Height = 36 });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = "pxd", FontSize = 13, FontWeight = FontWeight.Bold, LetterSpacing = 1.4, Classes = { "neon" } });
        names.Children.Add(new TextBlock { Text = "UPDATE FIXER", FontSize = 13, FontWeight = FontWeight.Bold, LetterSpacing = 1.4, Classes = { "neon" } });
        head.Children.Add(names);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);

        var foot = new StackPanel { Spacing = 8, Margin = new Thickness(12, 8, 12, 14) };
        var again = new Button { Content = "Diagnose again", HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(again, "Read everything again (F5). Read only: nothing is changed.");
        again.Click += async (_, _) =>
        {
            if (!_busy) await DiagnoseAsync();
        };
        foot.Children.Add(again);
        var settings = new Button { Content = "Open Windows Update", HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(settings, "Settings > Windows Update.");
        settings.Click += (_, _) => Start("ms-settings:windowsupdate");
        foot.Children.Add(settings);
        var feedback = new Button { Content = "Send feedback", Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        ToolTip.SetTip(feedback, "Report a problem, ask a question or suggest an idea. You get a ticket to follow.");
        feedback.Click += (_, _) => Feedback.Show(this);
        foot.Children.Add(feedback);
        foot.Children.Add(new TextBlock { Text = $"Version {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}", Classes = { "muted" }, FontSize = 11, Margin = new Thickness(4, 2, 0, 0) });
        DockPanel.SetDock(foot, Dock.Bottom);
        dock.Children.Add(foot);

        var nav = new StackPanel { Spacing = 2, Margin = new Thickness(10, 0) };
        nav.Children.Add(new TextBlock { Text = "PAGES", Classes = { "label" }, Margin = new Thickness(12, 0, 0, 6) });
        for (var i = 0; i < Pages.Length; i++)
        {
            var index = i;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*") };
            row.Children.Add(new TextBlock { Text = Pages[i].Glyph, FontFamily = Glyphs, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = Pages[i].Name, FontSize = 13.5, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var b = new Button
            {
                Content = row, Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 8), MinHeight = 40,
            };
            b.Click += (_, _) => ShowPage(index);
            _nav[i] = b;
            nav.Children.Add(b);
        }

        dock.Children.Add(new ScrollViewer { Content = nav });
        return dock;
    }

    public void ShowPage(int index)
    {
        _page = index;
        for (var i = 0; i < _pages.Length; i++)
        {
            _pages[i].IsVisible = i == index;
            _nav[i].Foreground = i == index ? Good : Muted;
            _nav[i].Background = i == index ? Brush("#12241C") : Brushes.Transparent;
        }

        _title.Text = Pages[index].Name;
        _subtitle.Text = index == 0 && _diag is not null ? $"{_diag.Windows}. Read {_diag.Taken:yyyy-MM-dd HH:mm}{(_diag.Elevated ? "" : ", without administrator rights (some parts are hidden)")}." : Pages[index].Blurb;
        _headButtons.Children.Clear();
        if (index == 0)
        {
            var pending = new Button { Content = "Look for waiting updates" };
            ToolTip.SetTip(pending, "Ask Windows Update which updates are offered but not installed. Can take a minute or two; gives up after 2 minutes. Read only.");
            pending.Click += async (_, _) => await PendingAsync();
            _headButtons.Children.Add(pending);
            var store = new Button { Content = "Check component store" };
            ToolTip.SetTip(store, "DISM /CheckHealth: a quick, read-only look at whether Windows' component store is marked damaged. Needs administrator rights.");
            store.Click += async (_, _) => await CheckHealthAsync();
            _headButtons.Children.Add(store);
        }
    }

    public void ShowNotice(string text, string? action = null, Action? act = null)
    {
        _noticeText.Text = text;
        _noticeAction.Content = action;
        _noticeAction.IsVisible = action is not null;
        _noticeDo = act;
        _notice.IsVisible = true;
    }

    private static void Start(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch { /* nothing to open it with */ }
    }

    private void SetBusy(bool on, string text = "")
    {
        _busy = on;
        _progress.IsVisible = on;
        _progress.IsIndeterminate = true;
        if (text.Length > 0) _status.Text = text;
    }

    // ---------- Diagnosis ----------

    public async Task DiagnoseAsync()
    {
        SetBusy(true, "Reading Windows Update's state (read only)...");
        try
        {
            var d = await Task.Run(() => DiagnosisReader.Read(_env));
            var keepPending = _diag?.Pending;
            if (keepPending is not null) { d.Pending = keepPending; d.PendingNote = _diag!.PendingNote; }
            SetDiagnosis(d);
        }
        catch (Exception ex)
        {
            _status.Text = "Diagnosis failed: " + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    public void SetDiagnosis(Diagnosis d)
    {
        _diag = d;
        _pages[0].Child = BuildOverview(d);
        _pages[1].Child = BuildHistory(d);
        _pages[2].Child = BuildServices(d);
        var problems = d.Findings.Count(f => f.Level >= Level.Warn);
        _status.Text = problems == 0 ? "Nothing wrong found." : $"{problems} thing(s) need attention.";
        if (d.Notes.Count > 0) _status.Text += " " + d.Notes.Count + " part(s) couldn't be read.";
        ShowPage(_page);
    }

    private async Task PendingAsync()
    {
        if (_busy || _diag is null) return;
        SetBusy(true, "Asking Windows Update which updates are waiting (up to 2 minutes)...");
        var (list, note) = await DiagnosisReader.PendingAsync(TimeSpan.FromMinutes(2));
        _diag.Pending = list;
        _diag.PendingNote = note;
        SetBusy(false);
        SetDiagnosis(_diag);
        _status.Text = note;
    }

    private async Task CheckHealthAsync()
    {
        if (_busy || _diag is null) return;
        if (!Elevation.IsElevated && _env.IsReal)
        {
            ShowNotice("Checking the component store needs administrator rights.", "Restart as administrator", () =>
            {
                if (Elevation.RestartElevated(["--elevated"]) is null) Close();
            });
            return;
        }

        SetBusy(true, "DISM /CheckHealth (read only)...");
        try
        {
            var r = await _env.Runner.RunAsync("dism.exe", "/Online /Cleanup-Image /CheckHealth");
            var (verdict, outcome) = RepairText.Judge("dism", r.ExitCode, r.Lines);
            _diag.ComponentStore = verdict;
            _diag.ComponentStoreLevel = outcome switch { Outcome.Good => Level.Good, Outcome.Warning or Outcome.Repaired => Level.Warn, _ => Level.Bad };
            SetDiagnosis(_diag);
            _status.Text = "Component store: " + verdict;
        }
        catch (Exception ex)
        {
            _status.Text = "DISM didn't run: " + ex.Message;
        }
        finally
        {
            _progress.IsVisible = false;
            _busy = false;
        }
    }

    // ---------- Small builders ----------

    internal static Border Pill(string text, string cls) => new() { Classes = { "pill", cls }, Child = new TextBlock { Text = text } };

    internal static (string Text, string Cls) LevelPill(Level l) => l switch
    {
        Level.Bad => ("PROBLEM", "bad"),
        Level.Warn => ("WARNING", "warn"),
        Level.Info => ("NOTE", "info"),
        _ => ("OK", "good"),
    };

    private static TextBlock Label(string text) => new() { Text = text.ToUpperInvariant(), Classes = { "label" }, Margin = new Thickness(0, 0, 0, 8) };

    private static Border Card(Control child, Thickness? margin = null) => new() { Classes = { "card" }, Child = child, Margin = margin ?? new Thickness(0, 0, 0, 12) };

    private static Control Stat(string label, string value, IBrush color, string sub)
    {
        var s = new StackPanel { Spacing = 2 };
        s.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), Classes = { "label" } });
        s.Children.Add(new TextBlock { Text = value, FontSize = 24, FontWeight = FontWeight.Bold, Foreground = color, TextTrimming = TextTrimming.CharacterEllipsis });
        s.Children.Add(new TextBlock { Text = sub, Classes = { "muted" }, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis });
        return new Border { Classes = { "card" }, Padding = new Thickness(16, 12), Child = s };
    }

    private static Grid Facts(IEnumerable<(string Name, string Value, IBrush? Color)> rows, string columns = "210,*")
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions(columns) };
        var r = 0;
        foreach (var (name, value, color) in rows)
        {
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var n = new TextBlock { Text = name, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 12, 3) };
            Grid.SetRow(n, r);
            g.Children.Add(n);
            var v = new TextBlock { Text = value, Foreground = color ?? TextB, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3) };
            Grid.SetRow(v, r);
            Grid.SetColumn(v, 1);
            g.Children.Add(v);
            r++;
        }

        return g;
    }

    // ---------- Overview ----------

    private Control BuildOverview(Diagnosis d)
    {
        var s = new StackPanel();
        var findings = d.Findings;
        var problems = findings.Count(f => f.Level >= Level.Warn);
        var now = d.Taken;
        var fails = d.History.Count(h => !h.Success && !h.StoreApp && h.When > now.AddDays(-30));

        var stats = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*,12,*,12,*"), Margin = new Thickness(0, 0, 0, 12) };
        void Add(int col, Control c)
        {
            Grid.SetColumn(c, col);
            stats.Children.Add(c);
        }

        Add(0, Stat("Needs attention", problems.ToString(), problems == 0 ? Good : findings.Any(f => f.Level == Level.Bad) ? Bad : Warn, problems == 0 ? "all clear" : "see below"));
        Add(2, Stat("Failed updates", fails.ToString(), fails == 0 ? Good : Warn, "in the last 30 days"));
        Add(4, Stat("Free on " + (Path.GetPathRoot(_env.Show(_env.WindowsDir)) ?? "C:\\").TrimEnd('\\'), Rules.Size(d.FreeBytes), d.FreeBytes < 10 * Rules.GB ? Warn : Info, d.TotalBytes is { } t ? "of " + Rules.Size(t) : ""));
        Add(6, Stat("Last update installed", d.LastInstall is { } li ? li.ToString("yyyy-MM-dd") : "unknown", d.LastInstall is { } x && x > now.AddDays(-45) ? Good : Warn, d.LastInstall is { } y ? Rules.Ago(y, now) : ""));
        s.Children.Add(stats);

        var list = new StackPanel { Spacing = 8 };
        list.Children.Add(Label("What was found"));
        foreach (var f in findings)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("96,*,Auto") };
            var (pt, pc) = LevelPill(f.Level);
            var pill = Pill(pt, pc);
            pill.HorizontalAlignment = HorizontalAlignment.Left;
            pill.VerticalAlignment = VerticalAlignment.Top;
            pill.Margin = new Thickness(0, 1, 0, 0);
            row.Children.Add(pill);
            var text = new StackPanel { Spacing = 3 };
            text.Children.Add(new TextBlock { Text = f.Text, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = f.Advice, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            if (f.Kind is FixKind.Reset or FixKind.Repair && f.Level >= Level.Warn)
            {
                var fix = new Button { Content = f.Kind == FixKind.Reset ? "Fix with a reset" : "Repair Windows", MinHeight = 30, Padding = new Thickness(12, 4), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12, 0, 0, 0) };
                var kind = f.Kind;
                fix.Click += (_, _) => OpenFix(kind);
                Grid.SetColumn(fix, 2);
                row.Children.Add(fix);
            }

            list.Children.Add(new Border { Classes = { "card" }, Padding = new Thickness(14, 11), Child = row });
        }

        s.Children.Add(list);

        var facts = new List<(string, string, IBrush?)>
        {
            ("Download cache", d.DownloadCacheBytes is { } dc ? $"{Rules.Size(dc)} in {_env.Show(_env.DownloadCache)}" : "not there", null),
            ("Signature cache (catroot2)", d.CatrootBytes is { } cr ? Rules.Size(cr) : "not there", null),
            ("Restart waiting", d.RestartReasons.Count == 0 ? "no" : "yes: " + string.Join(", ", d.RestartReasons), d.RestartReasons.Count == 0 ? null : Warn),
            ("Paused", d.PausedUntil is { } p && p > now ? $"until {p:yyyy-MM-dd}" : "no", d.PausedUntil > now ? Warn : null),
            ("Metered connection", d.Metered switch { true => d.MeteredDownloadsAllowed ? "yes (updates allowed to download anyway)" : "yes: updates wait for another network", false => "no", _ => "couldn't tell" }, d.Metered == true && !d.MeteredDownloadsAllowed ? Warn : null),
            ("Updates come from", d.WsusServer is { Length: > 0 } w ? "WSUS server " + w : "Microsoft (Windows Update)", null),
            ("Last successful check", d.LastScan is { } ls ? $"{ls:yyyy-MM-dd HH:mm} ({Rules.Ago(ls, now)})" : "unknown", d.LastScan < now.AddDays(-7) ? Warn : null),
            ("Component store", d.ComponentStore ?? "not checked (Check component store, needs administrator rights)", d.ComponentStore is null ? Muted : d.ComponentStoreLevel == Level.Good ? Good : Warn),
            ("Waiting updates", d.Pending is { } pend ? (pend.Count == 0 ? "none" : $"{pend.Count}: " + string.Join(", ", pend.Take(3).Select(u => u.Kb.Length > 0 ? u.Kb : Rules.Short(u.Title)))) : d.PendingNote ?? "not looked for yet (Look for waiting updates)", d.Pending is null ? Muted : null),
        };
        foreach (var n in d.Notes) facts.Add(("Not read", n, Muted));
        var fs = new StackPanel();
        fs.Children.Add(Label("On this PC"));
        fs.Children.Add(Facts(facts));
        s.Children.Add(Card(fs, new Thickness(0, 12, 0, 0)));
        return new ScrollViewer { Content = s };
    }

    // ---------- History ----------

    private Control BuildHistory(Diagnosis d)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,380"), RowDefinitions = new RowDefinitions("Auto,*") };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 0, 0, 10) };
        var only = new ToggleSwitch { OnContent = "Failures only", OffContent = "Failures only", IsChecked = _failuresOnly };
        only.IsCheckedChanged += (_, _) =>
        {
            _failuresOnly = only.IsChecked == true;
            _historyPick = -1;
            _pages[1].Child = BuildHistory(d);
        };
        bar.Children.Add(only);
        var fails = d.History.Count(h => !h.Success);
        bar.Children.Add(new TextBlock { Text = $"{d.History.Count} attempts, {fails} failed", Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center });
        grid.Children.Add(bar);

        var rows = d.History.Where(h => !_failuresOnly || !h.Success).ToList();
        var list = new ListBox { Classes = { "log" } };
        foreach (var h in rows)
        {
            var r = new Grid { ColumnDefinitions = new ColumnDefinitions("92,*,Auto"), Margin = new Thickness(0, 4) };
            r.Children.Add(new TextBlock { Text = h.When.ToString("yyyy-MM-dd"), Classes = { "muted" }, VerticalAlignment = VerticalAlignment.Center });
            var t = new TextBlock { Text = h.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(t, 1);
            r.Children.Add(t);
            var p = h.Success ? Pill("INSTALLED", "good") : Pill(h.Code is { } c ? ErrorCodes.Hex(c) : "FAILED", h.StoreApp ? "info" : "bad");
            p.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(p, 2);
            r.Children.Add(p);
            list.Items.Add(new ListBoxItem { Content = r });
        }

        var detail = new Border { Classes = { "card" } };
        void ShowDetail(int i)
        {
            var sp = new StackPanel { Spacing = 8 };
            if (i < 0 || i >= rows.Count)
            {
                sp.Children.Add(Label("Error codes"));
                var codes = d.History.Where(h => !h.Success && h.Code is not null).GroupBy(h => h.Code!.Value).OrderByDescending(g => g.Count()).ToList();
                if (codes.Count == 0)
                    sp.Children.Add(new TextBlock { Text = "No failed installs in the history. Pick an entry to see its details.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
                foreach (var g in codes.Take(6))
                {
                    var e = ErrorCodes.Explain(g.Key);
                    sp.Children.Add(new TextBlock { Text = $"{e.Hex}  ({g.Count()}x)", FontFamily = Mono, Foreground = Bad, FontWeight = FontWeight.SemiBold });
                    sp.Children.Add(new TextBlock { Text = e.Meaning, TextWrapping = TextWrapping.Wrap });
                    sp.Children.Add(new TextBlock { Text = e.Fix, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
                }
            }
            else
            {
                var h = rows[i];
                sp.Children.Add(Label(h.Success ? "Installed" : "Failed"));
                sp.Children.Add(new TextBlock { Text = h.Title, FontWeight = FontWeight.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap });
                sp.Children.Add(new TextBlock { Text = h.When.ToString("yyyy-MM-dd HH:mm"), Classes = { "muted" } });
                if (h.Error is { } e)
                {
                    sp.Children.Add(new TextBlock { Text = e.Hex, FontFamily = Mono, FontSize = 18, Foreground = Bad, Margin = new Thickness(0, 8, 0, 0) });
                    sp.Children.Add(new TextBlock { Text = "What it means", Classes = { "label" }, Margin = new Thickness(0, 4, 0, 0) });
                    sp.Children.Add(new TextBlock { Text = e.Meaning, TextWrapping = TextWrapping.Wrap });
                    sp.Children.Add(new TextBlock { Text = "What to do", Classes = { "label" }, Margin = new Thickness(0, 4, 0, 0) });
                    sp.Children.Add(new TextBlock { Text = e.Fix, TextWrapping = TextWrapping.Wrap });
                    if (!e.Known) sp.Children.Add(new TextBlock { Text = "Not in the table of common codes; this is a guess from the code's family.", Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap });
                    if (h.StoreApp) sp.Children.Add(new TextBlock { Text = "This is a Microsoft Store app. It updates through the Store, not Windows Update.", Foreground = Info, TextWrapping = TextWrapping.Wrap });
                    if (e.Kind is FixKind.Reset or FixKind.Repair && !h.StoreApp)
                    {
                        var b = new Button { Content = e.Kind == FixKind.Reset ? "Fix with a reset" : "Repair Windows", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
                        b.Click += (_, _) => OpenFix(e.Kind);
                        sp.Children.Add(b);
                    }
                }
            }

            detail.Child = new ScrollViewer { Content = sp };
        }

        list.SelectionChanged += (_, _) =>
        {
            _historyPick = list.SelectedIndex;
            ShowDetail(_historyPick);
        };
        if (rows.Count == 0)
        {
            var empty = new TextBlock { Text = _failuresOnly ? "No failed installs in the last 90 days." : "No install attempts found in the last 90 days.", Classes = { "muted" }, Margin = new Thickness(20), HorizontalAlignment = HorizontalAlignment.Center };
            Grid.SetRow(empty, 1);
            grid.Children.Add(empty);
        }
        else
        {
            Grid.SetRow(list, 1);
            grid.Children.Add(list);
        }

        if (_historyPick >= 0 && _historyPick < rows.Count) list.SelectedIndex = _historyPick;
        ShowDetail(_historyPick);
        Grid.SetRow(detail, 1);
        Grid.SetColumn(detail, 2);
        grid.Children.Add(detail);
        return grid;
    }

    /// <summary>Self-test: pick a history row.</summary>
    public void SelectHistory(int index, bool failuresOnly = true)
    {
        _failuresOnly = failuresOnly;
        _historyPick = index;
        if (_diag is not null) _pages[1].Child = BuildHistory(_diag);
    }

    // ---------- Services and settings ----------

    private Control BuildServices(Diagnosis d)
    {
        var s = new StackPanel();
        var sv = new StackPanel();
        sv.Children.Add(Label("Services"));
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("150,*,110,170,170,Auto") };
        var r = 0;
        void Cell(Control c, int col)
        {
            Grid.SetRow(c, r);
            Grid.SetColumn(c, col);
            c.Margin = new Thickness(0, 5, 10, 5);
            g.Children.Add(c);
        }

        g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        string[] heads = ["Name", "Service", "Now", "Starts", "Windows default", ""];
        for (var i = 0; i < heads.Length; i++) Cell(new TextBlock { Text = heads[i].ToUpperInvariant(), Classes = { "label" } }, i);
        foreach (var x in d.Services)
        {
            r++;
            g.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Cell(new TextBlock { Text = x.Name, FontFamily = Mono }, 0);
            Cell(new TextBlock { Text = x.Display + (x.Protected ? " (protected by Windows)" : ""), TextTrimming = TextTrimming.CharacterEllipsis }, 1);
            Cell(new TextBlock { Text = x.Status, Foreground = x.Status == "Running" ? Good : x.Exists ? Muted : Bad }, 2);
            Cell(new TextBlock { Text = ServiceState.StartText(x.Start), Foreground = x.Disabled ? Bad : x.Start != x.Default && x.Start != StartMode.Unknown ? Warn : TextB }, 3);
            Cell(new TextBlock { Text = ServiceState.StartText(x.Default), Classes = { "muted" } }, 4);
            Cell(!x.Exists ? Pill("MISSING", "bad") : x.Disabled ? Pill("DISABLED", "bad") : x.Start != x.Default && x.Start != StartMode.Unknown ? Pill("CHANGED", "warn") : Pill("OK", "good"), 5);
        }

        sv.Children.Add(g);
        sv.Children.Add(new TextBlock { Text = "Manual services start when they're needed and stop again, so Stopped is normal for them. The reset sets changed start types back to the default.", Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        s.Children.Add(Card(sv));

        var pol = new StackPanel();
        pol.Children.Add(Label("Group policy (HKLM\\SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate)"));
        var shown = DiagnosisReader.PolicyNames.Where(p => d.Policies.ContainsKey(p.Name)).Select(p => (p.Meaning + "  (" + p.Name + ")", d.Policies[p.Name], (IBrush?)null)).ToList();
        foreach (var extra in d.Policies.Keys.Where(k => DiagnosisReader.PolicyNames.All(p => p.Name != k)).OrderBy(k => k))
            shown.Add((extra, d.Policies[extra], Muted));
        if (shown.Count == 0)
            pol.Children.Add(new TextBlock { Text = "No Windows Update policies are set: this PC gets updates straight from Microsoft, with Windows' own schedule.", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        else
            pol.Children.Add(Facts(shown, "430,*"));
        s.Children.Add(Card(pol));

        var pend = new StackPanel();
        pend.Children.Add(Label("Waiting updates"));
        if (d.Pending is null)
            pend.Children.Add(new TextBlock { Text = d.PendingNote ?? "Not looked for yet. Use Look for waiting updates on the Overview page (it can take a minute or two).", Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
        else if (d.Pending.Count == 0)
            pend.Children.Add(new TextBlock { Text = "No updates are waiting.", Foreground = Good });
        else
            pend.Children.Add(Facts(d.Pending.Select(u => (u.Kb.Length > 0 ? u.Kb : "update", $"{u.Title}{(u.SizeBytes > 0 ? "  (" + Rules.Size(u.SizeBytes) + ")" : "")}{(u.Downloaded ? ", downloaded" : "")}", (IBrush?)null))));
        s.Children.Add(Card(pend));

        if (d.Servicing.Count > 0)
        {
            var sc = new StackPanel { Spacing = 6 };
            sc.Children.Add(Label("Component servicing errors (CBS)"));
            foreach (var e in d.Servicing.Take(8))
            {
                var info = ErrorCodes.Explain(e.Code);
                sc.Children.Add(new TextBlock { Text = $"{info.Hex}  {(e.When is { } w ? w.ToString("yyyy-MM-dd") : "")}  {e.Source}", FontFamily = Mono, Foreground = Warn });
                sc.Children.Add(new TextBlock { Text = info.Meaning + " " + info.Fix, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap });
            }

            s.Children.Add(Card(sc));
        }

        return new ScrollViewer { Content = s };
    }
}
