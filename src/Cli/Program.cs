using System.Text;

namespace VeriCopy;

internal static class Program
{
    private static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        if (args is ["--disks"])
        {
            foreach (var l in DiskQuery.DescribeAll()) Console.WriteLine(l);
            return 0;
        }

        Options opt;
        try
        {
            opt = Options.Parse(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"エラー: {e.Message}\n");
            Options.PrintUsage();
            return 2;
        }
        if (opt.ShowHelp) { Options.PrintUsage(); return 0; }

        using var cts = new CancellationTokenSource();
        // テスト用: 指定ミリ秒後に Ctrl+C と同じ中断を行う
        if (int.TryParse(Environment.GetEnvironmentVariable("VCOPY_CANCEL_AFTER_MS"), out int cancelMs)) cts.CancelAfter(cancelMs);
        int presses = 0;
        Console.CancelKeyPress += (_, e) =>
        {
            if (Interlocked.Increment(ref presses) == 1)
            {
                e.Cancel = true;
                cts.Cancel();
                Console.Error.WriteLine("\n中断しています... 作業中の一時ファイルを削除します (もう一度 Ctrl+C で強制終了)");
            }
        };

        bool showProgress = !opt.Quiet && !Console.IsOutputRedirected;
        try
        {
            if (opt.CheckManifest != null)
                return new ManifestChecker(opt, Console.WriteLine, s => showProgress ? new ProgressPrinter(s) : null).Run(cts.Token).ExitCode;
            var engine = new CopyEngine(opt, Console.WriteLine, s => showProgress ? new ProgressPrinter(s) : null);
            return engine.Run(cts.Token).ExitCode;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine(opt.CheckManifest != null ? "照合を中断しました。"
                : "中断しました。完了済みのファイルは検証済みです。再実行すると続きからコピーします。");
            return 3;
        }
        catch (FatalException e)
        {
            Console.Error.WriteLine($"エラー: {e.Message}");
            if (e is CloudOfflineException)
                Console.Error.WriteLine("それでもコピーする場合は --allow-offline-cloud を付けてください。");
            return 2;
        }
    }
}

internal sealed class ProgressPrinter : IDisposable
{
    private readonly ProgressTracker _tracker;
    private readonly Timer _timer;
    private readonly object _lock = new();
    private int _width;

    public ProgressPrinter(Stats s)
    {
        _tracker = new ProgressTracker(s);
        _timer = new Timer(_ => Print(), null, 500, 500);
    }

    private void Print()
    {
        lock (_lock)
        {
            var p = _tracker.Sample();
            string eta = p.Eta is { } e ? e.ToString(@"hh\:mm\:ss") : "--:--:--";
            string line = $"[{p.Percent,5:F1}%] {CopyEngine.Fmt(p.CopiedBytes)} / {CopyEngine.Fmt(p.TotalBytes)}  " +
                          $"{p.FilesFinished:N0}/{p.TotalFiles:N0} files  {CopyEngine.Fmt((long)p.CopyRate)}/s  残り {eta}";
            int w;
            try { w = Math.Max(20, Console.WindowWidth - 1); } catch { w = 100; }
            if (line.Length > w) line = line[..w];
            _width = Math.Max(_width, line.Length);
            Console.Write("\r" + line.PadRight(Math.Min(_width, w)));
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        lock (_lock) Console.Write("\r" + new string(' ', _width) + "\r");
    }
}
