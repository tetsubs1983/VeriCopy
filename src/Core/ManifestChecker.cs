using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Hashing;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace VeriCopy;

/// <summary>
/// あとから検証: --manifest で書き出したハッシュ一覧と、フォルダ内のファイルを照合する。
/// OSのキャッシュではなくディスクから実際に読み直す (非バッファ読み込み) ので、
/// 書き込み後に媒体側で起きた劣化 (ビット腐敗・不良セクタ) も検出できる。
/// </summary>
public sealed class ManifestChecker(Options opt, Action<string>? log = null, Func<Stats, IDisposable?>? progressFactory = null)
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int ChunkSize = 4 << 20;

    public Stats Stats { get; } = new() { VerifyEnabled = false };

    private void Log(string s) => log?.Invoke(s);

    public sealed record Result(int ExitCode, int Ok, List<string> Mismatched, List<string> Missing, List<string> Unreadable, string Summary);

    public Result Run(CancellationToken ct)
    {
        string manifest = opt.CheckManifest ?? throw new FatalException("一覧ファイルが指定されていません");
        string root = Path.GetFullPath(opt.Dest);
        if (!File.Exists(manifest)) throw new FatalException($"一覧ファイルが見つかりません: {manifest}");
        if (!Directory.Exists(root)) throw new FatalException($"照合するフォルダが見つかりません: {root}");

        var entries = new List<(UInt128 Hash, string Rel)>();
        int lineNo = 0;
        foreach (string line in File.ReadLines(manifest, Encoding.UTF8))
        {
            lineNo++;
            if (line.Length == 0) continue;
            // 形式: <32桁の16進ハッシュ><空白2つ><相対パス>
            if (line.Length < 35 || line[32] != ' ' || line[33] != ' ' ||
                !UInt128.TryParse(line.AsSpan(0, 32), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h))
                throw new FatalException($"一覧ファイルの {lineNo} 行目の形式が正しくありません: {line}");
            entries.Add((h, line[34..]));
        }

        using var awake = Native.KeepAwake();
        var disk = Native.QueryDisk(root);
        int threads = disk.TreatAsRotational ? 1 : disk.IsFlashStick ? 2 : 4;
        Log($"照合: {entries.Count:N0} ファイル / {root} ({disk.Describe()})");

        // 合計サイズ (進捗表示用)。見つからないファイルはここでは数えない
        long total = 0;
        foreach (var (_, rel) in entries)
        {
            try { total += new FileInfo(Path.Combine(root, rel)).Length; } catch { }
        }
        Stats.TotalFiles = entries.Count;
        Stats.TotalBytes = total;
        Stats.Phase = "照合中";

        var mismatched = new ConcurrentBag<string>();
        var missing = new ConcurrentBag<string>();
        var unreadable = new ConcurrentBag<string>();
        int ok = 0, next = -1;
        var sw = Stopwatch.StartNew();
        using (progressFactory?.Invoke(Stats))
        {
            var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
            {
                var buf = new AlignedBuffer(ChunkSize);
                try
                {
                    int i;
                    while (!ct.IsCancellationRequested && (i = Interlocked.Increment(ref next)) < entries.Count)
                    {
                        var (want, rel) = entries[i];
                        string path = Path.Combine(root, rel);
                        try
                        {
                            if (!File.Exists(path)) { missing.Add(rel); continue; }
                            if (HashFile(path, buf, ct) == want) Interlocked.Increment(ref ok);
                            else mismatched.Add(rel);
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                        {
                            unreadable.Add($"{rel}: {e.Message}");
                        }
                        finally { Interlocked.Increment(ref Stats.FilesDone); }
                    }
                }
                finally { ((IDisposable)buf).Dispose(); }
            }) { IsBackground = true }).ToList();
            workers.ForEach(t => t.Start());
            workers.ForEach(t => t.Join());
        }
        ct.ThrowIfCancellationRequested();

        var sb = new StringBuilder();
        bool good = mismatched.IsEmpty && missing.IsEmpty && unreadable.IsEmpty;
        sb.AppendLine(good
            ? $"照合完了: {ok:N0} ファイルすべて一致しました ({CopyEngine.Fmt(Stats.CopiedBytes)} を {sw.Elapsed:hh\\:mm\\:ss} で読み直し)"
            : $"照合完了: 一致 {ok:N0}  不一致 {mismatched.Count:N0}  見つからない {missing.Count:N0}  読めない {unreadable.Count:N0}");
        foreach (var m in mismatched.OrderBy(x => x).Take(50)) sb.AppendLine($"  不一致: {m}");
        foreach (var m in missing.OrderBy(x => x).Take(50)) sb.AppendLine($"  見つからない: {m}");
        foreach (var m in unreadable.OrderBy(x => x).Take(50)) sb.AppendLine($"  読めない: {m}");
        string summary = sb.ToString().TrimEnd();
        Log(summary);

        if (opt.LogPath != null)
        {
            try
            {
                var full = new StringBuilder();
                full.AppendLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} vcopy --check {manifest} {root}");
                full.AppendLine(summary);
                foreach (var m in mismatched.OrderBy(x => x).Skip(50)) full.AppendLine($"  不一致: {m}");
                foreach (var m in missing.OrderBy(x => x).Skip(50)) full.AppendLine($"  見つからない: {m}");
                foreach (var m in unreadable.OrderBy(x => x).Skip(50)) full.AppendLine($"  読めない: {m}");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opt.LogPath))!);
                File.AppendAllText(opt.LogPath, full.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { Log($"ログを書き込めません: {e.Message}"); }
        }
        Stats.Phase = "完了";
        return new Result(good ? 0 : 1, ok, mismatched.ToList(), missing.ToList(), unreadable.ToList(), summary);
    }

    /// <summary>非バッファ (ディスクから直接) で読み、xxHash128 を計算する。</summary>
    private UInt128 HashFile(string path, AlignedBuffer buf, CancellationToken ct)
    {
        SafeFileHandle h;
        bool unbuffered = true;
        try { h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering | FileOptions.SequentialScan); }
        catch (IOException e) when (FileCopier.IsUnbufferedUnsupported(e))
        {
            unbuffered = false;
            h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        }
        using (h)
        {
            long size = RandomAccess.GetLength(h), off = 0;
            var hasher = new XxHash128();
            var span = buf.GetSpan();
            while (off < size)
            {
                ct.ThrowIfCancellationRequested();
                // 非バッファではセクタ境界単位で要求する (末尾は実サイズ分だけ返る)
                int want = (int)Math.Min(span.Length, unbuffered ? (size - off + 4095) & ~4095L : size - off);
                int n = RandomAccess.Read(h, span[..want], off);
                if (n == 0) throw new IOException($"読み込みが途中で終了しました (offset {off})");
                n = (int)Math.Min(n, size - off);
                hasher.Append(span[..n]);
                off += n;
                Interlocked.Add(ref Stats.CopiedBytes, n);
            }
            return hasher.GetCurrentHashAsUInt128();
        }
    }
}
