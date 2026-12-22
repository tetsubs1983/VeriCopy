using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VeriCopy.Gui;

public sealed record SourceItem(string Path, bool IsDirectory)
{
    public string Glyph => IsDirectory ? "\uE8B7" : "\uE8A5";
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\')) is { Length: > 0 } n ? n : Path;
    public string Parent => System.IO.Path.GetDirectoryName(Path.TrimEnd('\\')) ?? "";
}

public partial class MainWindow : Window
{
    private AppSettings _settings;
    private readonly ObservableCollection<SourceItem> _sources = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _destInfoTimer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly List<double> _speedHistory = new();
    private const int SpeedPoints = 160;

    private CancellationTokenSource? _cts;
    private CopyEngine? _engine;
    private ProgressTracker? _tracker;
    private Task? _runTask;
    private bool _closeAfterCancel;
    private string _lastDest = "";

    public bool IsRunning => _runTask is { IsCompleted: false };

    public MainWindow(AppSettings settings)
    {
        _settings = settings;
        InitializeComponent();
        SourceList.ItemsSource = _sources;
        _sources.CollectionChanged += (_, _) => UpdateSourceSummary();
        foreach (var d in settings.RecentDestinations) DestBox.Items.Add(d);
        DestBox.AddHandler(TextBoxBase_TextChangedEvent, new TextChangedEventHandler((_, _) => { _destInfoTimer.Stop(); _destInfoTimer.Start(); }));
        _destInfoTimer.Tick += (_, _) => { _destInfoTimer.Stop(); UpdateDestInfo(); };
        _timer.Tick += (_, _) => UpdateProgress();
        DragOver += OnDragOver;
        Drop += OnDrop;
        Closing += OnClosing;
        ApplySettingsToUi();
        UpdateSourceSummary();
    }

    private static readonly RoutedEvent TextBoxBase_TextChangedEvent = System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent;

    // ---------------------------------------------------------------- 公開操作 (App から呼ばれる)

    public void AddSources(IEnumerable<string> paths)
    {
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string p;
            try { p = Path.GetFullPath(raw.Trim().Trim('"')); } catch { continue; }
            bool isDir = Directory.Exists(p);
            if (!isDir && !File.Exists(p)) { ShowNotice($"見つかりません: {p}"); continue; }
            if (_sources.Any(s => string.Equals(s.Path, p, StringComparison.OrdinalIgnoreCase))) continue;
            _sources.Add(new SourceItem(p, isDir));
        }
    }

    public void SetDestination(string dir) => DestBox.Text = dir;

    public void ShowNotice(string text)
    {
        NoticeText.Text = text;
        NoticeBar.Visibility = Visibility.Visible;
    }

    public void ReceiveFromOtherInstance(string[] paths)
    {
        AddSources(paths);
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        BringToFront();
        if (IsRunning) ShowNotice("コピー実行中のため、追加した項目は次回のコピー対象になります。");
    }

    public void BringToFront()
    {
        Activate();
        Topmost = true; Topmost = false;
    }

    /// <summary>問題なく完了したら自動で閉じる (Windows のコピー画面と同じ動き)。</summary>
    public bool CloseWhenDone { get; set; }

    private async void CloseSoon()
    {
        await Task.Delay(1500);
        if (!IsRunning && OwnedWindows.Count == 0) Close();
    }

    private bool _forceClose;

    /// <summary>確認なしで閉じる (画面保存モードの終了用)。</summary>
    public void CancelForShutdown()
    {
        _forceClose = true;
        _cts?.Cancel();
    }

    // ---------------------------------------------------------------- 設定

    private void ApplySettingsToUi()
    {
        if (!IsRunning)
        {
            VerifyCheck.IsChecked = _settings.Verify;
            OverwriteBox.SelectedIndex = (int)_settings.Overwrite;
        }
        string threads = _settings.ThreadsAuto ? "自動" : _settings.Threads.ToString();
        PerfSummary.Text = $"メモリ {CopyEngine.Fmt((long)_settings.RamMB << 20)} · I/O {_settings.ChunkMB} MB · 並列 {threads}" +
                           (_settings.AutoTune ? " · ドライブ別自動調整" : "");
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var w = new SettingsWindow(_settings) { Owner = this };
        if (w.ShowDialog() == true)
        {
            _settings = w.Result;
            ApplySettingsToUi();
        }
    }

    // ---------------------------------------------------------------- コピー元・コピー先の操作

    private void UpdateSourceSummary()
    {
        DropHint.Visibility = _sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        int dirs = _sources.Count(s => s.IsDirectory);
        int files = _sources.Count - dirs;
        SourceSummary.Text = _sources.Count == 0 ? "" :
            string.Join(" / ", new[] { dirs > 0 ? $"フォルダ {dirs}" : null, files > 0 ? $"ファイル {files}" : null }.Where(x => x != null));
    }

    private void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "コピーするファイルを選択" };
        if (dlg.ShowDialog(this) == true) AddSources(dlg.FileNames);
    }

    private void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Multiselect = true, Title = "コピーするフォルダを選択" };
        if (dlg.ShowDialog(this) == true) AddSources(dlg.FolderNames);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in SourceList.SelectedItems.Cast<SourceItem>().ToList()) _sources.Remove(item);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => _sources.Clear();

    private void SourceList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !IsRunning) Remove_Click(sender, e);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "コピー先フォルダを選択" };
        if (Directory.Exists(DestBox.Text)) dlg.InitialDirectory = DestBox.Text;
        if (dlg.ShowDialog(this) == true) DestBox.Text = dlg.FolderName;
    }

    private void UpdateDestInfo()
    {
        string d = DestBox.Text.Trim();
        if (d.Length == 0 || !Path.IsPathFullyQualified(d)) { DestInfo.Text = d.Length == 0 ? "" : "フルパスで指定してください (例: D:\\Backup)"; return; }
        try
        {
            string exists = Directory.Exists(d) ? "" : "フォルダは自動で作成されます · ";
            long? free = DiskQuery.FreeSpace(d);
            DestInfo.Text = $"{exists}{DiskQuery.Describe(d)}{(free is long f ? $" · 空き {CopyEngine.Fmt(f)}" : "")}";
        }
        catch { DestInfo.Text = ""; }
    }

    private void CloseNotice_Click(object sender, RoutedEventArgs e) => NoticeBar.Visibility = Visibility.Collapsed;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !IsRunning && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (IsRunning || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        // コピー先欄にフォルダを1つ落とした場合はコピー先に設定
        bool onDest = e.OriginalSource is DependencyObject d && (d is Visual || d is System.Windows.Media.Media3D.Visual3D) && DestCard.IsAncestorOf(d);
        if (onDest && paths.Length == 1 && Directory.Exists(paths[0])) DestBox.Text = paths[0];
        else AddSources(paths);
    }

    // ---------------------------------------------------------------- 実行

    private void Start_Click(object sender, RoutedEventArgs e) => StartCopy();

    public void StartCopy() => StartCopy(allowOfflineCloud: false, overwrite: null);

    /// <param name="overwrite">null なら画面の選択に従う (競合の上書きコピーでは Always)</param>
    private void StartCopy(bool allowOfflineCloud, OverwriteMode? overwrite)
    {
        if (IsRunning) return;
        string dest = DestBox.Text.Trim().Trim('"');
        if (_sources.Count == 0) { ShowNotice("コピー元を追加してください。"); return; }
        if (dest.Length == 0 || !Path.IsPathFullyQualified(dest)) { ShowNotice("コピー先フォルダをフルパスで指定してください。"); DestBox.Focus(); return; }

        NoticeBar.Visibility = Visibility.Collapsed;
        var opt = _settings.ToOptions(_sources.Select(s => s.Path), dest,
                                      VerifyCheck.IsChecked == true, overwrite ?? (OverwriteMode)Math.Max(0, OverwriteBox.SelectedIndex),
                                      allowOfflineCloud);
        _lastAllowOfflineCloud = allowOfflineCloud;
        _lastDest = dest;
        _settings.AddRecent(dest);
        try { _settings.Save(); } catch { }
        RefreshRecent(dest);

        LogBox.Clear();
        _speedHistory.Clear();
        DrawSpeed();
        ResultPanel.Visibility = Visibility.Collapsed;
        OpenDestButton.Visibility = Visibility.Collapsed;
        DiskText.Text = ModeText.Text = "";
        SetRunningUi(true);

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _engine = new CopyEngine(opt, msg => Dispatcher.BeginInvoke(() => AppendLog(msg)));
        _tracker = new ProgressTracker(_engine.Stats);
        var engine = _engine;
        var run = Task.Run(() => engine.Run(ct));
        _runTask = run;
        _timer.Start();
        UpdateProgress();
        _ = FinishAsync(run);
    }

    private async Task FinishAsync(Task<EngineResult> run)
    {
        EngineResult? result = null;
        Exception? error = null;
        try { result = await run; }
        catch (Exception e) { error = e; }

        _timer.Stop();
        UpdateProgress();
        SetRunningUi(false);
        Taskbar.ProgressState = TaskbarItemProgressState.None;

        if (_closeAfterCancel) { Close(); return; }

        switch (error)
        {
            case null:
                ShowResult(result!);
                break;
            case CloudOfflineException ce:
                ShowResultBox("", "SystemFillColorCautionBrush", $"{ce.Provider} が動いていないため開始していません", ce.Message, Array.Empty<string>());
                PhaseText.Text = "未開始";
                if (MessageBox.Show(this, ce.Message + "\n\nこのままコピーしますか? (古い版がコピーされたり、未ダウンロードのファイルが失敗したりする可能性があります)",
                                    "VeriCopy", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
                    StartCopy(allowOfflineCloud: true, overwrite: null);
                break;
            case OperationCanceledException:
                ShowResultBox("\uE711", "SystemFillColorCautionBrush", "中止しました",
                              "完了済みのファイルは検証済みです。作業中だった一時ファイルは削除しました。もう一度「コピー開始」を押すと続きからコピーします。",
                              Array.Empty<string>());
                PhaseText.Text = "中止";
                break;
            case FatalException fe:
                ShowResultBox("\uEA39", "SystemFillColorCriticalBrush", "開始できませんでした", fe.Message, Array.Empty<string>());
                PhaseText.Text = "エラー";
                break;
            default:
                ShowResultBox("\uEA39", "SystemFillColorCriticalBrush", "予期しないエラー", error.Message, new[] { error.ToString() });
                PhaseText.Text = "エラー";
                break;
        }
    }

    private void ShowResult(EngineResult r)
    {
        var issues = r.Conflicts.Select(c => "競合 (上書きせず): " + c)
                      .Concat(r.Errors.Select(e => "失敗: " + e))
                      .Concat(r.Warnings.Select(w => "注意: " + w)).ToList();
        double secs = Math.Max(r.CopyTime.TotalSeconds, 0.001);
        string detail = $"{r.FilesCopied:N0} ファイル / {CopyEngine.Fmt(r.BytesCopied)} を {FormatTime(r.CopyTime)} でコピー" +
                        (r.BytesCopied > 0 ? $" (平均 {CopyEngine.Fmt((long)(r.BytesCopied / secs))}/s)" : "") +
                        (r.Replaced > 0 ? $" · 新しい版で上書き {r.Replaced:N0}" + (r.Recycled > 0 ? " (古い版はごみ箱へ)" : "") : "") +
                        (r.SkippedSame > 0 ? $" · 同一のためスキップ {r.SkippedSame:N0}" : "");

        // 上書きで解決できる競合 (同名ファイル同士。フォルダとファイルの名前の衝突は除く)
        _resolvableConflicts = r.Conflicts.Count(c => !c.Contains("同名のフォルダ") && !c.Contains("フォルダを作成できません"));

        if (r.Errors.Count > 0)
            ShowResultBox("\uEA39", "SystemFillColorCriticalBrush", $"{r.Errors.Count:N0} 件をコピーできませんでした", detail, issues);
        else if (r.Conflicts.Count > 0)
            ShowResultBox("\uE7BA", "SystemFillColorCautionBrush",
                          $"完了 — ただし {r.Conflicts.Count:N0} 件はコピー先と内容が異なるため上書きしていません (詳細で日時を確認できます)", detail, issues);
        else
            ShowResultBox("\uE73E", "SystemFillColorSuccessBrush",
                          VerifyCheck.IsChecked == true ? "すべて完了 — 書き込んだデータを検証済み" : "すべて完了 (検証なし)", detail, issues);

        PhaseText.Text = "完了";
        OpenDestButton.Visibility = Visibility.Visible;
        if (_settings.PlaySoundWhenDone) (r.Errors.Count > 0 ? SystemSounds.Hand : SystemSounds.Asterisk).Play();
        if (_settings.OpenDestWhenDone && r.Errors.Count == 0) OpenDest_Click(this, new RoutedEventArgs());
        if (CloseWhenDone && issues.Count == 0) CloseSoon();
        else if (!IsActive) FlashTaskbar();
    }

    private void ShowResultBox(string glyph, string brushKey, string title, string detail, IReadOnlyList<string> issues)
    {
        ResultPanel.Visibility = Visibility.Visible;
        ResultGlyph.Text = glyph;
        ResultGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        ResultTitle.Text = title;
        ResultDetail.Text = detail;
        IssuesList.ItemsSource = issues;
        IssuesExpander.Header = $"詳細 ({issues.Count:N0} 件)";
        IssuesExpander.Visibility = issues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IssuesExpander.IsExpanded = issues.Count is > 0 and <= 20;
        OverwriteConflictsButton.Visibility = _resolvableConflicts > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverwriteConflictsText.Text = $"競合した {_resolvableConflicts:N0} 件を上書きしてコピー";
        _resolvableConflicts = 0;
    }

    /// <summary>確認用 (--snapshot): 結果欄が見えるようにスクロールする</summary>
    public void ScrollResultIntoView() => ResultPanel.BringIntoView();

    private int _resolvableConflicts;
    private bool _lastAllowOfflineCloud;

    private void OverwriteConflicts_Click(object sender, RoutedEventArgs e)
    {
        string recycle = "置き換えた古いファイルはごみ箱へ移します (USBメモリ・ネットワーク上では完全に置き換わり、クラウド同期フォルダでは同期アプリ側に以前の版が残ります)。";
        if (MessageBox.Show(this,
                $"{OverwriteConflictsText.Text.Replace("を上書きしてコピー", "")}を、コピー元の内容で上書きします。\n" +
                "コピー先の方が新しいファイルも、コピー元の内容に置き換わります。\n\n" + recycle + "\n\n上書きしますか?",
                "VeriCopy", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        OverwriteConflictsButton.Visibility = Visibility.Collapsed;
        StartCopy(_lastAllowOfflineCloud, OverwriteMode.Always);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts == null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        CancelButton.IsEnabled = false;
        PhaseText.Text = "中止しています… (作業中の一時ファイルを削除しています)";
    }

    private void OpenDest_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.Exists(_lastDest))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_lastDest}\"") { UseShellExecute = true });
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!IsRunning || _forceClose) return;
        if (_closeAfterCancel) { e.Cancel = true; return; }
        var r = MessageBox.Show(this, "コピー中です。中止して閉じますか？\n(完了済みのファイルはそのまま残り、作業中のファイルは削除されます)",
                                "VeriCopy", MessageBoxButton.YesNo, MessageBoxImage.Question);
        e.Cancel = true;
        if (r == MessageBoxResult.Yes)
        {
            _closeAfterCancel = true;
            Cancel_Click(this, new RoutedEventArgs());
        }
    }

    private void SetRunningUi(bool running)
    {
        StartButton.IsEnabled = !running;
        CancelButton.IsEnabled = running;
        foreach (var c in new Control[] { AddFilesButton, AddFolderButton, RemoveButton, ClearButton, DestBox, BrowseButton, VerifyCheck, OverwriteBox, SettingsButton })
            c.IsEnabled = !running;
        SourceList.IsEnabled = !running;
        if (running)
        {
            PhaseGlyph.Text = "\uE895";
            PercentText.Text = "";
            Progress.Value = 0;
            Progress.IsIndeterminate = true;
            Taskbar.ProgressState = TaskbarItemProgressState.Indeterminate;
        }
        else
        {
            PhaseGlyph.Text = "\uE916";
            Progress.IsIndeterminate = false;
        }
    }

    private void RefreshRecent(string dest)
    {
        DestBox.Items.Clear();
        foreach (var d in _settings.RecentDestinations) DestBox.Items.Add(d);
        DestBox.Text = dest;
    }

    // ---------------------------------------------------------------- 進捗表示

    private void UpdateProgress()
    {
        if (_tracker == null || _engine == null) return;
        var p = _tracker.Sample();
        bool planning = p.TotalFiles == 0 && p.Phase.StartsWith("コピー対象");
        PhaseText.Text = p.Phase;
        if (_engine.DiskSummary.Length > 0)
        {
            DiskText.Text = _engine.DiskSummary;
            ModeText.Text = _engine.ModeSummary;
        }
        if (planning) return;

        Progress.IsIndeterminate = false;
        double pct = p.TotalBytes == 0 ? (p.FilesFinished >= p.TotalFiles ? 100 : 0) : p.Percent;
        Progress.Value = pct;
        PercentText.Text = $"{pct:F0}%";
        Taskbar.ProgressState = TaskbarItemProgressState.Normal;
        Taskbar.ProgressValue = pct / 100;
        BytesText.Text = $"{CopyEngine.Fmt(p.CopiedBytes)} / {CopyEngine.Fmt(p.TotalBytes)}";
        SpeedText.Text = IsRunning ? $"{CopyEngine.Fmt((long)p.CopyRate)}/s" : "—";
        FilesText.Text = $"{p.FilesFinished:N0} / {p.TotalFiles:N0}" + (p.FilesFailed > 0 ? $" (失敗 {p.FilesFailed})" : "");
        EtaText.Text = !IsRunning ? "—" : p.Eta is { } eta ? FormatTime(eta) : "計算中";

        if (IsRunning)
        {
            _speedHistory.Add(p.CopyRate);
            if (_speedHistory.Count > SpeedPoints) _speedHistory.RemoveAt(0);
            DrawSpeed();
        }
    }

    private void SpeedCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawSpeed();

    private void DrawSpeed()
    {
        double w = SpeedCanvas.ActualWidth, h = SpeedCanvas.ActualHeight;
        var line = new PointCollection();
        var area = new PointCollection();
        if (_speedHistory.Count >= 2 && w > 0 && h > 0)
        {
            double max = Math.Max(_speedHistory.Max() * 1.15, 1);
            double step = w / (SpeedPoints - 1);
            double x0 = w - (_speedHistory.Count - 1) * step;
            area.Add(new Point(x0, h));
            for (int i = 0; i < _speedHistory.Count; i++)
            {
                var pt = new Point(x0 + i * step, h - _speedHistory[i] / max * (h - 4));
                line.Add(pt);
                area.Add(pt);
            }
            area.Add(new Point(w, h));
            SpeedMaxText.Text = $"最大 {CopyEngine.Fmt((long)_speedHistory.Max())}/s";
        }
        else SpeedMaxText.Text = "";
        SpeedLine.Points = line;
        SpeedArea.Points = area;
    }

    private void AppendLog(string msg)
    {
        LogBox.AppendText(msg + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}時間{t.Minutes:D2}分" :
        t.TotalMinutes >= 1 ? $"{t.Minutes}分{t.Seconds:D2}秒" :
        $"{t.TotalSeconds:F1}秒";

    private void FlashTaskbar()
    {
        var helper = new System.Windows.Interop.WindowInteropHelper(this);
        var info = new NativeMethods.FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.FLASHWINFO>(),
            hwnd = helper.Handle, dwFlags = 3 | 12 /* ALL | TIMERNOFG */, uCount = 3,
        };
        NativeMethods.FlashWindowEx(ref info);
    }
}

internal static class NativeMethods
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public struct FLASHWINFO { public uint cbSize; public nint hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern bool FlashWindowEx(ref FLASHWINFO pwfi);
}
