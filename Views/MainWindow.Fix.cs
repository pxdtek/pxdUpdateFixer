using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using pxdUpdateFixer.Core;

namespace pxdUpdateFixer.Views;

/// <summary>The Fix page: pick steps, then each one is shown (everything it will do) and runs only when confirmed.</summary>
public sealed partial class MainWindow
{
    private readonly CheckBox _optReset = new() { Content = "Reset Windows Update components", IsChecked = true, FontWeight = FontWeight.SemiBold };
    private readonly CheckBox _optOld = new() { Content = "Delete copies from earlier resets", FontWeight = FontWeight.SemiBold };
    private readonly CheckBox _optDism = new() { Content = "Repair the component store (DISM)", FontWeight = FontWeight.SemiBold };
    private readonly CheckBox _optSfc = new() { Content = "Check system files (SFC)", FontWeight = FontWeight.SemiBold };
    private readonly CheckBox _optScan = new() { Content = "Check for updates afterwards", FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _oldInfo = new() { Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 10) };
    private readonly Button _start = new() { Content = "Review and start", Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _adminNote = new() { Foreground = Brush("#F5C97A"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Border _confirm = new() { Classes = { "card" }, IsVisible = false, Margin = new Thickness(0, 0, 0, 12), BorderBrush = Brush("#2B7C9A") };
    private readonly ListBox _log = new() { Classes = { "log" } };
    private readonly ProgressBar _fixBar = new() { Minimum = 0, Maximum = 100, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _fixStage = new() { Classes = { "muted" }, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0) };
    private TaskCompletionSource<bool?>? _answer;
    private bool _fixing;

    /// <summary>Self-test: answers each confirmation instead of a click (the card is still shown first).</summary>
    public Func<FixStep, Task<bool?>>? ConfirmHook { get; set; }

    public bool ConfirmShowing => _confirm.IsVisible;
    public IReadOnlyList<string> LogLines => _log.Items.OfType<ListBoxItem>().Select(i => (i.Content as TextBlock)?.Text ?? "").ToList();
    public Fixer? LastFix { get; private set; }

    private bool CanFix => !_env.IsReal || Elevation.IsElevated;

    private Control BuildFixPage()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("370,16,*") };

        var pick = new StackPanel();
        pick.Children.Add(new TextBlock { Text = "STEPS", Classes = { "label" }, Margin = new Thickness(0, 0, 0, 10) });
        void Opt(CheckBox box, string text, TextBlock? extra = null)
        {
            pick.Children.Add(box);
            pick.Children.Add(extra ?? new TextBlock { Text = text, Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 10) });
            if (extra is not null) extra.Text = text;
        }

        Opt(_optReset, "Stops the update services, moves the download cache (SoftwareDistribution) and the signature cache (catroot2) aside as .old copies, clears the BITS queue, puts service start types back to Windows' defaults and starts the services again. Fixes most download and install errors.");
        Opt(_optOld, "Deletes SoftwareDistribution.old and catroot2.old folders left by earlier resets, for good.", _oldInfo);
        Opt(_optDism, "DISM /RestoreHealth repairs Windows' component store from Microsoft's copy. For 0x800F081F, 0x80073712 and similar. 10 to 30 minutes.");
        Opt(_optSfc, "sfc /scannow checks and repairs protected Windows files. Best after DISM. 5 to 15 minutes.");
        Opt(_optScan, "Starts Check for updates, as the button in Settings does.");
        _start.Click += async (_, _) => await StartFixAsync();
        pick.Children.Add(_start);
        pick.Children.Add(_adminNote);
        pick.Children.Add(new TextBlock
        {
            Text = "Every step is shown with everything it will do before it runs, and you can skip it. pending.xml is never touched, and no DLLs are re-registered.",
            Classes = { "muted" }, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0),
        });
        grid.Children.Add(new Border { Classes = { "card" }, Child = new ScrollViewer { Content = pick }, VerticalAlignment = VerticalAlignment.Top });

        var right = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") };
        right.Children.Add(_confirm);
        var lh = new TextBlock { Text = "LOG", Classes = { "label" }, Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetRow(lh, 1);
        right.Children.Add(lh);
        Grid.SetRow(_log, 2);
        right.Children.Add(_log);
        Grid.SetRow(_fixBar, 3);
        right.Children.Add(_fixBar);
        Grid.SetRow(_fixStage, 4);
        right.Children.Add(_fixStage);
        Grid.SetColumn(right, 2);
        grid.Children.Add(right);
        AddLog(LogKind.Info, "Pick the steps on the left and press Review and start. Nothing runs until you confirm it.");
        RefreshFixPage();
        return grid;
    }

    private void RefreshFixPage()
    {
        var old = Fixer.OldCopies(_env);
        _oldInfo.Text = old.Count == 0
            ? "Deletes SoftwareDistribution.old and catroot2.old folders left by earlier resets, for good. There are none now (this run's own copies are always kept)."
            : $"Deletes {old.Count} folder(s) left by earlier resets ({Rules.Size(old.Sum(p => DiagnosisReader.FolderSize(p) ?? 0))}), for good. This run's own copies are kept.";
        _adminNote.Text = CanFix ? "" : "The fix needs administrator rights. Restart pxd Update Fixer as administrator to use it.";
        _adminNote.IsVisible = !CanFix;
        _start.IsEnabled = !_fixing;
    }

    public void OpenFix(FixKind kind)
    {
        _optReset.IsChecked = true;
        if (kind == FixKind.Repair)
        {
            _optDism.IsChecked = true;
            _optSfc.IsChecked = true;
        }

        ShowPage(3);
    }

    public void SetOptions(FixOptions o)
    {
        _optReset.IsChecked = o.Reset;
        _optOld.IsChecked = o.DeleteOld;
        _optDism.IsChecked = o.Dism;
        _optSfc.IsChecked = o.Sfc;
        _optScan.IsChecked = o.Scan;
    }

    private void AddLog(LogKind k, string text, DateTime? when = null)
    {
        var (prefix, color) = k switch
        {
            LogKind.Step => ("==", Info),
            LogKind.Ok => ("OK", Good),
            LogKind.Warn => ("!!", Warn),
            LogKind.Fail => ("XX", Bad),
            LogKind.Output => ("  ", Muted),
            _ => ("--", TextB),
        };
        var tb = new TextBlock
        {
            Text = $"{(when ?? DateTime.Now):HH:mm:ss}  {prefix}  {text}",
            FontFamily = Mono, FontSize = 12, Foreground = color, TextWrapping = TextWrapping.Wrap,
            FontWeight = k == LogKind.Step ? FontWeight.Bold : FontWeight.Normal,
            Margin = new Thickness(0, k == LogKind.Step ? 6 : 0, 0, 0),
        };
        var item = new ListBoxItem { Content = tb };
        _log.Items.Add(item);
        while (_log.ItemCount > 3000) _log.Items.RemoveAt(0);
        _log.ScrollIntoView(item);
    }

    public async Task StartFixAsync()
    {
        if (_fixing) return;
        if (!CanFix)
        {
            ShowNotice("The fix needs administrator rights.", "Restart as administrator", () =>
            {
                if (Elevation.RestartElevated(["--elevated"]) is null) Close();
            });
            return;
        }

        var opts = new FixOptions
        {
            Reset = _optReset.IsChecked == true,
            DeleteOld = _optOld.IsChecked == true,
            Dism = _optDism.IsChecked == true,
            Sfc = _optSfc.IsChecked == true,
            Scan = _optScan.IsChecked == true,
        };
        _fixing = true;
        _start.IsEnabled = false;
        _busy = true;
        var fixer = new Fixer(_env,
            l => Dispatcher.UIThread.Post(() => AddLog(l.Kind, l.Text, l.When)),
            (pct, text) => Dispatcher.UIThread.Post(() =>
            {
                _fixBar.IsVisible = true;
                _fixBar.IsIndeterminate = pct is null;
                if (pct is { } p) _fixBar.Value = p;
                _fixStage.Text = text;
            }));
        LastFix = fixer;
        var steps = fixer.Plan(opts);
        if (steps.Count == 0)
        {
            AddLog(LogKind.Info, "No steps picked.");
        }
        else
        {
            AddLog(LogKind.Info, $"{steps.Count} step(s): {string.Join(", ", steps.Select(s => s.Title))}.");
            _status.Text = "Fixing: confirm each step.";
            var index = 0;
            try
            {
                await fixer.RunAsync(steps, async step =>
                {
                    index++;
                    var yes = await AskAsync(step, index, steps.Count);
                    _fixBar.IsVisible = yes == true;
                    _fixBar.IsIndeterminate = true;
                    _fixStage.Text = yes == true ? step.Title + "..." : "";
                    return yes;
                });
            }
            catch (Exception ex)
            {
                AddLog(LogKind.Fail, "The fix stopped: " + ex.Message);
            }

            await Task.Delay(50);   // let the posted log lines land first
            var done = fixer.Results.Where(r => r.Value is StepResult.Done).Count();
            var bad = fixer.Results.Where(r => r.Value is StepResult.Failed or StepResult.Partly).Count();
            AddLog(bad == 0 ? LogKind.Ok : LogKind.Warn, $"Finished: {done} step(s) done, {bad} with problems, {fixer.Results.Count(r => r.Value == StepResult.Declined)} skipped."
                + (fixer.Results.GetValueOrDefault(StepId.Reset) is StepResult.Done or StepResult.Partly ? " Restart Windows, then check for updates." : ""));
            _status.Text = bad == 0 ? "Fix finished." : "Fix finished with problems; see the log.";
        }

        _fixBar.IsVisible = false;
        _fixStage.Text = "";
        _fixing = false;
        _busy = false;
        RefreshFixPage();
        if (!SelfTestMode && _env.IsReal) await DiagnoseAsync();
    }

    private async Task<bool?> AskAsync(FixStep step, int index, int count)
    {
        var s = new StackPanel { Spacing = 6 };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(new TextBlock { Text = $"STEP {index} OF {count}: CONFIRM", Classes = { "label" }, Foreground = Info });
        var time = Pill(step.Time, "info");
        Grid.SetColumn(time, 1);
        top.Children.Add(time);
        s.Children.Add(top);
        s.Children.Add(new TextBlock { Text = step.Title, FontSize = 17, FontWeight = FontWeight.Bold });
        s.Children.Add(new TextBlock { Text = "This will:", Classes = { "muted" }, Margin = new Thickness(0, 2, 0, 0) });
        foreach (var w in step.WillDo)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("18,*") };
            row.Children.Add(new TextBlock { Text = "•", Foreground = Good });
            var t = new TextBlock { Text = w, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(t, 1);
            row.Children.Add(t);
            s.Children.Add(row);
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var run = new Button { Content = "Run this step", Classes = { "primary" } };
        var skip = new Button { Content = "Skip it" };
        var stop = new Button { Content = "Stop here", Classes = { "ghost" } };
        _answer = new TaskCompletionSource<bool?>();
        var answer = _answer;
        run.Click += (_, _) => answer.TrySetResult(true);
        skip.Click += (_, _) => answer.TrySetResult(false);
        stop.Click += (_, _) => answer.TrySetResult(null);
        buttons.Children.Add(run);
        buttons.Children.Add(skip);
        buttons.Children.Add(stop);
        s.Children.Add(buttons);
        _confirm.Child = s;
        _confirm.IsVisible = true;
        if (ConfirmHook is { } hook)
            Dispatcher.UIThread.Post(async () => answer.TrySetResult(await hook(step)));
        var result = await answer.Task;
        _confirm.IsVisible = false;
        _answer = null;
        return result;
    }
}
