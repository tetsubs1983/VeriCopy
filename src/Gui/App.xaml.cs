using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VeriCopy.Gui;

/// <summary>
/// 起動引数:
///   (なし)              通常起動
///   --add &lt;path&gt;...    コピー元に追加 (右クリック「VeriCopy でコピー...」)。既に開いているウィンドウがあればそこに追加
///   --paste &lt;dir&gt;      クリップボードのファイルを dir にコピー (右クリック「VeriCopy でここに貼り付け」)
///   --paste-list &lt;file&gt;  一覧ファイル (1行目がコピー先、2行目以降がコピー元) の内容をコピー (標準コピーの置き換えから)
///   --agent / --stop-agent   標準コピーの置き換え用の常駐を開始/終了 (Program.cs)
///   --enable-default-copy / --disable-default-copy   標準コピーの置き換えを有効/無効にして終了 (Program.cs)
///   --dest &lt;dir&gt;       コピー先を指定
///   --start             すぐにコピーを開始
///   --register-context-menu / --unregister-context-menu   右クリックメニューを登録/解除して終了
///   --snapshot &lt;png&gt; [--settings] [--delay ms]   画面を画像に保存して終了 (開発・確認用)
/// </summary>
public partial class App : Application
{
    private SingleInstance? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = Args.Parse(e.Args);
        if (args.RegistryRoot != null) ContextMenuRegistrar.ClassesRoot = args.RegistryRoot;
        if (args.Register is bool reg)
        {
            // スクリプト・インストーラー用: ウィンドウを出さずに登録/解除して終了
            try { if (reg) ContextMenuRegistrar.Register(); else ContextMenuRegistrar.Unregister(); }
            catch { Shutdown(1); return; }
            Shutdown(0);
            return;
        }
        var settings = AppSettings.Load();

        if (args.Paste == null && args.PasteList == null && args.Snapshot == null)
        {
            _single = new SingleInstance();
            if (!_single.IsPrimary && args.Add.Count > 0 && SingleInstance.TrySend(args.Add))
            {
                Shutdown();
                return;
            }
        }

        var win = new MainWindow(settings);
        MainWindow = win;
        win.AddSources(args.Add);
        if (args.Dest != null) win.SetDestination(args.Dest);

        bool autoStart = args.Start;
        if (args.Paste != null)
        {
            var files = ReadClipboardFiles(out bool cut);
            win.SetDestination(args.Paste);
            if (files.Count == 0)
            {
                win.ShowNotice("クリップボードにファイルがありません。エクスプローラーでファイルを選んで Ctrl+C でコピーしてから実行してください。");
            }
            else
            {
                win.AddSources(files);
                if (cut) win.ShowNotice("「切り取り」された項目ですが、安全のためコピーとして処理します (元のファイルは削除しません)。");
                autoStart |= settings.AutoStartOnPaste;
            }
        }

        if (args.PasteList != null)
        {
            try
            {
                var lines = File.ReadAllLines(args.PasteList);
                File.Delete(args.PasteList);
                win.SetDestination(lines[0]);
                win.AddSources(lines.Skip(1));
                win.CloseWhenDone = settings.AutoStartOnPaste;
                autoStart |= settings.AutoStartOnPaste;
            }
            catch (Exception ex) { win.ShowNotice($"貼り付ける項目を読み取れませんでした: {ex.Message}"); }
        }

        if (_single is { IsPrimary: true })
            _single.Listen(paths => win.Dispatcher.BeginInvoke(() => win.ReceiveFromOtherInstance(paths)));

        if (args.Snapshot != null)
        {
            RunSnapshot(win, settings, args);
            return;
        }

        win.Show();
        if (args.PasteList != null) win.BringToFront();
        if (autoStart) win.StartCopy();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _single?.Dispose();
        base.OnExit(e);
    }

    private static List<string> ReadClipboardFiles(out bool cut)
    {
        cut = false;
        try
        {
            if (!Clipboard.ContainsFileDropList()) return new();
            var list = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (Clipboard.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var b = new byte[4];
                ms.ReadExactly(b);
                cut = (BitConverter.ToInt32(b) & 2) != 0;   // DROPEFFECT_MOVE
            }
            return list;
        }
        catch
        {
            return new();
        }
    }

    // ---------------------------------------------------------------- 画面の画像保存 (確認用)

    private void RunSnapshot(MainWindow win, AppSettings settings, Args args)
    {
        Window target = win;
        if (args.SnapshotSettings) target = new SettingsWindow(settings) { Tabs = { SelectedIndex = args.Tab } };
        target.WindowStartupLocation = WindowStartupLocation.Manual;
        target.Left = -20000;
        target.Top = -20000;
        target.ShowActivated = false;
        target.ShowInTaskbar = false;
        target.Show();
        if (args.Start) win.StartCopy();

        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(args.Delay) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (args.Start && target == win) { win.ScrollResultIntoView(); win.UpdateLayout(); }
            var root = (FrameworkElement)target.Content;
            var m = root.Margin;
            double cw = root.ActualWidth + m.Left + m.Right, ch = root.ActualHeight + m.Top + m.Bottom;
            var dpi = VisualTreeHelper.GetDpi(root);
            int w = (int)Math.Ceiling(cw * dpi.DpiScaleX), h = (int)Math.Ceiling(ch * dpi.DpiScaleY);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var bg = target.Background ?? Brushes.White;
                dc.DrawRectangle(bg is SolidColorBrush { Color.A: 255 } ? bg : new SolidColorBrush(Color.FromRgb(32, 32, 32)), null, new Rect(0, 0, cw, ch));
                dc.DrawRectangle(new VisualBrush(root), null, new Rect(m.Left, m.Top, root.ActualWidth, root.ActualHeight));
            }
            var rtb = new RenderTargetBitmap(w, h, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(args.Snapshot!)) enc.Save(fs);
            win.CancelForShutdown();
            Shutdown();
        };
        timer.Start();
    }

    private sealed class Args
    {
        public List<string> Add { get; } = new();
        public string? Paste, PasteList, Dest, Snapshot, RegistryRoot;
        public bool Start, SnapshotSettings;
        public bool? Register;
        public int Delay = 800, Tab;

        /// <summary>
        /// エクスプローラーから "C:\" のようにドライブ直下が渡されると、末尾の \" がエスケープと解釈され
        /// C:" になってしまうため補正する。
        /// </summary>
        private static string Clean(string p)
        {
            p = p.Trim().Trim('"');
            return p.Length == 2 && p[1] == ':' ? p + "\\" : p;
        }

        /// <summary>
        /// "L:\" の後に別の引数が続くと、\" がエスケープ扱いになり後続と1つにつながる
        /// (例: `"L:\" --dest "X:\"` → `L:" --dest X:`)。ドライブ名の直後で切り分けて元に戻す。
        /// </summary>
        private static IEnumerable<string> Split(string x)
        {
            if (x.Length >= 3 && char.IsAsciiLetter(x[0]) && x[1] == ':' && x[2] == '"')
            {
                yield return x[..2] + "\\";
                foreach (var t in x[3..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    foreach (var u in Split(t)) yield return u;
            }
            else yield return x;
        }

        public static Args Parse(string[] raw)
        {
            var a = raw.SelectMany(Split).Select(x => x.StartsWith("--") ? x : Clean(x)).ToArray();
            var r = new Args();
            for (int i = 0; i < a.Length; i++)
            {
                string Next() => i + 1 < a.Length ? a[++i] : "";
                switch (a[i])
                {
                    case "--add": while (i + 1 < a.Length && !a[i + 1].StartsWith("--")) r.Add.Add(a[++i]); break;
                    case "--paste": r.Paste = Next(); break;
                    case "--paste-list": r.PasteList = Next(); break;
                    case "--dest": r.Dest = Next(); break;
                    case "--start": r.Start = true; break;
                    case "--snapshot": r.Snapshot = Next(); break;
                    case "--settings": r.SnapshotSettings = true; break;
                    case "--tab": r.Tab = int.TryParse(Next(), out var tb) ? tb : 0; break;
                    case "--delay": r.Delay = int.TryParse(Next(), out var d) ? d : 800; break;
                    case "--register-context-menu": r.Register = true; break;
                    case "--unregister-context-menu": r.Register = false; break;
                    case "--registry-root": r.RegistryRoot = Next(); break;   // テスト用
                    default: if (!a[i].StartsWith("--")) r.Add.Add(a[i]); break;   // エクスプローラーで exe にドロップされた場合
                }
            }
            return r;
        }
    }
}
