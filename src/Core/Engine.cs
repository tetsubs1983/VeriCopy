using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace VeriCopy;

/// <summary>実行中の進捗。GUI/CLI はこれを定期的に読み取って表示する (書き込みはエンジン側のみ)。</summary>
public sealed class Stats
{
    public long TotalBytes;
    public int TotalFiles;
    public long CopiedBytes, VerifiedBytes;
    public int FilesDone, FilesFailed;
    public bool VerifyEnabled;
    public volatile string Phase = "準備中";
    internal readonly ConcurrentQueue<string> Errors = new();
    internal readonly ConcurrentQueue<string> Warnings = new();
    /// <summary>コピー先が exFAT などのため保存できなかった代替データストリームを持つファイルの数</summary>
    internal int StreamsDropped;
    /// <summary>上書きで置き換え、古い版をごみ箱へ移したファイルの数</summary>
    internal int Recycled;
    internal readonly ConcurrentQueue<(string Rel, UInt128 Hash)> Hashes = new();
}

public sealed class EngineResult
{
    public int ExitCode { get; init; }
    public int FilesCopied { get; init; }
    public int FilesFailed { get; init; }
    public int SkippedSame { get; init; }
    /// <summary>既存ファイルを新しい版で置き換えた件数 (計画時点)、うち古い版をごみ箱へ移した件数</summary>
    public int Replaced { get; init; }
    public int Recycled { get; init; }
    public long BytesCopied { get; init; }
    public TimeSpan CopyTime { get; init; }
    public TimeSpan TotalTime { get; init; }
    public string Summary { get; init; } = "";
    public List<string> Errors { get; init; } = new();
    public List<string> Conflicts { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
}

/// <summary>
/// コピーエンジン本体。log には人が読むメッセージが、progressFactory にはコピー開始時に Stats が渡される。
/// </summary>
public sealed class CopyEngine(Options opt, Action<string>? log = null, Func<Stats, IDisposable?>? progressFactory = null)
{
    public Stats Stats { get; } = new() { VerifyEnabled = opt.Verify };
    public string DiskSummary { get; private set; } = "";
    public string ModeSummary { get; private set; } = "";

    private void Log(string s) => log?.Invoke(s);

    public EngineResult Run(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        // コピー中は自動スリープさせない (途中でUSBドライブへの書き込みが切れるのを防ぐ)
        using var awake = opt.DryRun ? null : Native.KeepAwake();
        CheckCloud();
        Stats.Phase = "コピー対象を調べています";
        Log("コピー対象を調べています...");
        var plan = Planner.Build(opt);
        ct.ThrowIfCancellationRequested();

        foreach (var w in plan.Warnings) Log($"  注意: {w}");
        foreach (var e in plan.Errors) Log($"  エラー: {e}");

        Log($"コピー: {plan.Files.Count:N0} ファイル / {Fmt(plan.Bytes)}" +
                          $"   同一のためスキップ: {plan.SkippedSame:N0} ({Fmt(plan.SkippedSameBytes)})" +
                          $"   競合: {plan.Conflicts.Count:N0}");

        var srcDisk = Native.QueryDisk(opt.Sources[0]);
        var dstDisk = Native.QueryDisk(plan.DestRoot);

        // FAT32 は 4GB 以上のファイルを保存できない (途中まで書いてから失敗するのを防ぐ)
        if (dstDisk.FileSystem is "FAT32" or "FAT")
        {
            foreach (var j in plan.Files.Where(j => j.Size > uint.MaxValue).ToList())
            {
                plan.Files.Remove(j);
                plan.Bytes -= j.Size;
                plan.Errors.Add($"{j.Src}: コピー先が {dstDisk.FileSystem} のため 4GB 以上のファイルは保存できません (exFAT/NTFS でフォーマットされたドライブを使ってください)");
            }
        }

        // 空き容量チェック (一時ファイル方式なので置き換え対象も含めて全量が必要)
        long? free = Native.GetFreeSpace(plan.DestRoot);
        if (free is long f && plan.Bytes > f)
            throw new FatalException($"コピー先の空き容量が足りません (必要 {Fmt(plan.Bytes)} / 空き {Fmt(f)})");

        bool srcRot = srcDisk.TreatAsRotational, dstRot = dstDisk.TreatAsRotational;
        bool sameDisk = srcDisk.DiskNumber >= 0 && srcDisk.DiskNumber == dstDisk.DiskNumber && !srcDisk.IsNetwork;
        // 同じHDD上: 読み書きを同時に行うとヘッドが往復するので、RAMにまとめて読んでからまとめて書く
        bool bulk = sameDisk && (srcRot || dstRot);
        // HDDからの並列読み込みはシークで遅くなるため、読み込みはパス順に1本。
        // 書き込み・検証は別スレッドで並行させ、コピー元とコピー先のディスクを同時に働かせる。
        bool srcSequential = srcRot || bulk;

        int chunk = opt.ChunkBytes, queue = opt.QueueDepth;
        string tuned = "";
        if (opt.AutoTune && dstDisk.IsFlashStick)
        {
            // USBメモリ・SDカード: 大きな要求を少数投げるより、1MB前後を多数並べたほうが速い (実測 72 → 119 MB/s)
            chunk = Math.Min(chunk, 1 << 20);
            queue = Math.Max(queue, 16);
            tuned = " (USBメモリ向けに自動調整)";
        }

        int writers = opt.Threads ?? (dstRot || dstDisk.IsNetwork ? 8 : Math.Clamp(Environment.ProcessorCount, 4, 16));
        // 読み込み方式: HDD (別ディスクへ) は「非バッファ・1本」と「キャッシュ経由・16本」を実測で切り替える
        ReadTuner.Strategy[] strategies = bulk ? [new(1, true)]
            : srcSequential ? [new(1, true), new(16, false)]
            : [new(srcDisk.IsFlashStick ? 2 : Math.Clamp(Environment.ProcessorCount / 2, 2, 8), true)];
        var tuner = new ReadTuner(strategies, opt.AutoTune);
        int readers = tuner.MaxThreads;
        // 大きいファイル専用の担当 (HDD読み込み時は読み込み担当がパス順に処理する)。HDD・USBメモリへは1本ずつ。
        int largeWorkers = srcSequential ? 0 : dstRot || dstDisk.IsFlashStick ? 1 : 2;

        int perLarge = queue * 2 + 2;
        int minBuffers = readers + Math.Max(1, largeWorkers) * perLarge + 4;
        int capacity = (int)Math.Max(minBuffers, opt.RamBytes / chunk);
        int bulkDepth = Math.Max(4, capacity - readers - 2);

        string mode = bulk ? $"同一HDD一括モード (RAMに最大 {Fmt((long)capacity * chunk)} ずつ読み込んでから書き込み)"
                    : srcSequential ? $"HDD読み込みモード (パス順に読み込み{(tuner.Adaptive ? "・読み方を実測で自動選択" : "")}、書き込み・検証は並列)"
                    : dstRot ? "HDD書き込みモード (大きいファイルは1本ずつ、小さいファイルは並列)"
                    : dstDisk.IsFlashStick ? "USBメモリ書き込みモード"
                    : "SSD並列パイプライン";
        DiskSummary = $"{srcDisk.Describe()}  →  {dstDisk.Describe()}";
        ModeSummary = $"{mode} / 読み込み{(tuner.Adaptive ? "1〜" : "")}{readers}・書き込み{writers}{(largeWorkers > 0 ? $"・大{largeWorkers}" : "")}" +
                      $" / I/O {Fmt(chunk)}×{queue}{tuned} / バッファ上限 {Fmt((long)capacity * chunk)}";
        Log($"コピー元: {srcDisk.Describe()}  →  コピー先: {dstDisk.Describe()}");
        Log($"モード: {ModeSummary}" +
            $" / 検証: {(opt.Verify ? "あり(非バッファ読み戻し+xxHash128)" : "なし")} / フラッシュ: {(opt.Flush ? "あり" : "なし")}");

        if (opt.DryRun)
        {
            foreach (var j in plan.Files) Log($"  {(j.AllowReplace ? "上書き" : "新規")}  {j.Src} -> {j.Dst}");
            return new EngineResult
            {
                ExitCode = plan.Errors.Count + plan.Conflicts.Count > 0 ? 1 : 0,
                SkippedSame = plan.SkippedSame, Errors = plan.Errors, Conflicts = plan.Conflicts, Warnings = plan.Warnings,
            };
        }

        foreach (var d in plan.Dirs)
        {
            try { Directory.CreateDirectory(d.Dst); }
            catch (Exception e) { plan.Errors.Add($"{d.Dst}: フォルダを作成できません: {e.Message}"); }
        }
        if (plan.StaleTemps.Count > 0)
        {
            Log($"前回中断時の一時ファイル {plan.StaleTemps.Count:N0} 件を削除します");
            foreach (var t in plan.StaleTemps) { try { File.Delete(t); } catch { } }
        }

        var stats = Stats;
        stats.TotalFiles = plan.Files.Count;
        Volatile.Write(ref stats.TotalBytes, plan.Bytes);
        stats.Phase = opt.Verify ? "コピー・検証中" : "コピー中";
        using var pool = new BufferPool(chunk, capacity);
        var copier = new FileCopier(pool, opt, stats, bulk, queue, bulkDepth,
                                    smallUnbuffered: !dstRot && !dstDisk.IsNetwork,
                                    streamsSupported: Native.SupportsNamedStreams(plan.DestRoot),
                                    // クラウド同期フォルダでは同期アプリが版を管理するので、普通に置き換える (余計な同期を起こさない)
                                    recycleReplaced: opt.RecycleReplaced && plan.Replacing > 0 && Native.HasRecycleBin(plan.DestRoot)
                                                     && Native.GetCloudInfo(plan.DestRoot) == null);

        var largeQ = new ConcurrentQueue<FileJob>(srcSequential ? [] : plan.Files.Where(j => j.Size > chunk));
        // HDD読み込み時: 全ファイルをパス順に1本で読む (大きいファイルは読み込み担当がその場でコピー)
        var readQ = new ConcurrentQueue<FileJob>(srcSequential ? plan.Files : plan.Files.Where(j => j.Size <= chunk));
        var retryQ = new ConcurrentQueue<FileJob>();
        var ch = Channel.CreateUnbounded<FileCopier.SmallItem>(new UnboundedChannelOptions { SingleWriter = readers == 1 });
        var gate = new Outstanding();
        using var exclusive = new ReaderWriterLockSlim();
        var ctx = new StageContext(copier, stats, ch, retryQ, gate, chunk, bulk, tuner, exclusive);

        var copySw = Stopwatch.StartNew();
        using (var progress = progressFactory?.Invoke(stats))
        {
            var producers = new List<Thread>();
            for (int i = 0; i < largeWorkers; i++) producers.Add(Start(() => WorkerLoop(largeQ, null, copier, stats, ct)));
            for (int i = 0; i < readers; i++)
            {
                int index = i;
                producers.Add(Start(() => ReaderLoop(index, readQ, ctx, ct)));
            }
            var consumers = new List<Thread>();
            for (int i = 0; i < writers; i++) consumers.Add(Start(() => WriterLoop(ctx, ct)));
            foreach (var t in producers) t.Join();
            ch.Writer.TryComplete();
            foreach (var t in consumers) t.Join();

            // 読み込み・書き込み段で失敗したファイルは、通常経路 (再試行付き) でやり直す
            if (!ct.IsCancellationRequested && !retryQ.IsEmpty)
            {
                var again = new List<Thread>();
                for (int i = 0; i < Math.Min(retryQ.Count, srcSequential || dstRot ? 1 : 4); i++)
                    again.Add(Start(() => WorkerLoop(retryQ, null, copier, stats, ct)));
                foreach (var t in again) t.Join();
            }

            static Thread Start(ThreadStart f)
            {
                var t = new Thread(f) { IsBackground = true };
                t.Start();
                return t;
            }
        }
        copySw.Stop();
        ct.ThrowIfCancellationRequested();
        stats.Phase = "仕上げ中";

        // フォルダの日時・属性は中身を書き終えてから (深い順に) 設定
        foreach (var d in plan.Dirs.Where(d => d.Src.Length > 0).OrderByDescending(d => d.Depth))
        {
            try
            {
                var s = new DirectoryInfo(d.Src);
                Directory.SetCreationTimeUtc(d.Dst, s.CreationTimeUtc);
                Directory.SetLastWriteTimeUtc(d.Dst, s.LastWriteTimeUtc);
                var a = s.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
                if (a != 0) File.SetAttributes(d.Dst, File.GetAttributes(d.Dst) | a);
            }
            catch (Exception e) { plan.Warnings.Add($"{d.Dst}: フォルダ属性を設定できません: {e.Message}"); }
        }

        if (opt.ManifestPath != null)
        {
            var lines = stats.Hashes.OrderBy(h => h.Rel, StringComparer.OrdinalIgnoreCase)
                                    .Select(h => $"{h.Hash:x32}  {h.Rel}");
            File.WriteAllLines(opt.ManifestPath, lines, new UTF8Encoding(false));
        }

        double secs = Math.Max(copySw.Elapsed.TotalSeconds, 1e-3);
        var report = new StringBuilder();
        report.AppendLine($"完了: {stats.FilesDone:N0} ファイル / {Fmt(stats.CopiedBytes)} を {copySw.Elapsed:hh\\:mm\\:ss\\.f} でコピー" +
                          $" (平均 {Fmt((long)(stats.CopiedBytes / secs))}/s{(opt.Verify ? ", 検証込み" : "")})");
        report.AppendLine($"スキップ(同一): {plan.SkippedSame:N0}  競合: {plan.Conflicts.Count:N0}  失敗: {stats.FilesFailed:N0}  全体時間: {sw.Elapsed:hh\\:mm\\:ss}");
        if (plan.Replacing > 0)
            report.AppendLine($"新しい版で上書き: {plan.Replacing:N0} 件" + (stats.Recycled > 0 ? $" (古い版 {stats.Recycled:N0} 件はごみ箱へ移動)" : ""));
        foreach (var c in plan.Conflicts.Take(10)) report.AppendLine($"  競合: {c}");
        if (plan.Conflicts.Count > 10) report.AppendLine($"  ...ほか {plan.Conflicts.Count - 10} 件の競合 (--log で全件記録)");
        if (tuner.Adaptive && tuner.Switches > 0)
            report.AppendLine($"読み込み方式: {tuner.Current} を自動選択 (計測による切り替え {tuner.Switches} 回)");
        var allErrors = plan.Errors.Concat(stats.Errors).ToList();
        foreach (var e in allErrors.Take(30)) report.AppendLine($"  失敗: {e}");
        if (allErrors.Count > 30) report.AppendLine($"  ...ほか {allErrors.Count - 30} 件 (--log で全件記録)");
        plan.Warnings.AddRange(stats.Warnings);
        foreach (var w in stats.Warnings.Take(10)) report.AppendLine($"  注意: {w}");
        if (stats.StreamsDropped > 0)
        {
            string w = $"{stats.StreamsDropped:N0} ファイルの追加データストリーム (「インターネットから取得」の印など) は、" +
                       $"コピー先 ({dstDisk.FileSystem}) が対応していないため保存されませんでした";
            plan.Warnings.Add(w);
            report.AppendLine($"  注意: {w}");
        }
        Log(report.ToString().TrimEnd());

        if (opt.LogPath != null)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} vcopy {string.Join(" ", opt.Sources)} -> {opt.Dest}");
            sb.Append(report);
            foreach (var e in allErrors.Skip(30)) sb.AppendLine($"  失敗: {e}");
            foreach (var c in plan.Conflicts.Skip(10)) sb.AppendLine($"  競合: {c}");
            foreach (var w in plan.Warnings) sb.AppendLine($"  注意: {w}");
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(opt.LogPath))!);
                File.AppendAllText(opt.LogPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { Log($"ログを書き込めません: {e.Message}"); }
        }

        stats.Phase = "完了";
        return new EngineResult
        {
            ExitCode = allErrors.Count + plan.Conflicts.Count > 0 ? 1 : 0,
            FilesCopied = stats.FilesDone,
            FilesFailed = stats.FilesFailed,
            SkippedSame = plan.SkippedSame,
            Replaced = plan.Replacing,
            Recycled = stats.Recycled,
            BytesCopied = stats.CopiedBytes,
            CopyTime = copySw.Elapsed,
            TotalTime = sw.Elapsed,
            Summary = report.ToString().TrimEnd(),
            Errors = allErrors,
            Conflicts = plan.Conflicts,
            Warnings = plan.Warnings,
        };
    }

    /// <summary>
    /// クラウド同期フォルダ (Nextcloud・iCloud・OneDrive など) の同期アプリの状態を確認する。
    /// 同期アプリが動いていないと、他の端末での更新がこの PC に反映されておらず、古い版をコピーしてしまう
    /// (未ダウンロードのファイルは読めずに失敗する)。この場合は開始せずに知らせる (AllowOfflineCloud で続行可)。
    /// 同期中の場合は、最新版がまだ揃っていない可能性を注意として出す。
    /// </summary>
    private void CheckCloud()
    {
        var paths = opt.Sources.Select(s => s.EndsWith(@"\*") || s.EndsWith("/*") ? s[..^2] : s)
                               .Select(s => (Path: s, Role: "コピー元")).Append((Path: opt.Dest, Role: "コピー先"));
        foreach (var (path, role) in paths)
        {
            var c = Native.GetCloudInfo(path);
            if (c == null) continue;
            if (c.Offline && !opt.AllowOfflineCloud)
                throw new CloudOfflineException(c.ProviderName,
                    $"{role} ({path}) は {c.ProviderName} の同期フォルダですが、{c.ProviderName} が動いていない (または接続が切れている) ため、" +
                    $"ほかの端末での更新がまだ反映されていない可能性があります。{c.ProviderName} を起動し、同期が終わってからコピーしてください。");
            if (c.Offline) Log($"  注意: {c.ProviderName} が動いていない状態でコピーします ({path})");
            else if (c.Syncing) Log($"  注意: {c.ProviderName} が同期中です。最新版がまだ揃っていない可能性があります ({path})");
        }
    }

    private const int GroupCommitFiles = 128;
    private static readonly TimeSpan GroupCommitInterval = TimeSpan.FromSeconds(1);

    private void WorkerLoop(ConcurrentQueue<FileJob> primary, ConcurrentQueue<FileJob>? secondary,
                            FileCopier copier, Stats stats, CancellationToken ct)
    {
        var batch = new List<(FileCopier.Prepared P, JobCounter C)>();
        var since = Stopwatch.StartNew();
        try
        {
            while (!ct.IsCancellationRequested &&
                   (primary.TryDequeue(out var job) || (secondary != null && secondary.TryDequeue(out job))))
            {
                var counter = new JobCounter();
                var p = CopyWithRetry(job, counter, copier, stats, ct);
                if (p == null) continue;
                batch.Add((p, counter));
                if (!p.NeedsGroupFlush || batch.Count >= GroupCommitFiles || since.Elapsed >= GroupCommitInterval)
                {
                    CommitBatch(batch, copier, stats);
                    since.Restart();
                }
            }
            if (!ct.IsCancellationRequested) CommitBatch(batch, copier, stats);
        }
        finally
        {
            // 中断時: 確定前の一時ファイルは削除 (コピー先には完成したファイルしか残さない)
            foreach (var (p, _) in batch) FileCopier.Discard(p);
        }
    }

    /// <summary>未完了の書き込み数。同一HDD一括モードで「書き終わるまで次を読まない」ために使う。</summary>
    private sealed class Outstanding
    {
        private int _n;
        private readonly object _lock = new();
        public void Add() => Interlocked.Increment(ref _n);
        public void Done()
        {
            if (Interlocked.Decrement(ref _n) == 0) lock (_lock) Monitor.PulseAll(_lock);
        }
        public void WaitZero(CancellationToken ct)
        {
            lock (_lock)
                while (Volatile.Read(ref _n) > 0 && !ct.IsCancellationRequested) Monitor.Wait(_lock, 100);
        }
    }

    private sealed record StageContext(FileCopier Copier, Stats Stats, Channel<FileCopier.SmallItem> Channel,
                                       ConcurrentQueue<FileJob> RetryQ, Outstanding Gate, int Chunk, bool Bulk,
                                       ReadTuner Tuner, ReaderWriterLockSlim Exclusive);

    /// <summary>
    /// 読み込み段: 小さいファイルを読んでバッファに詰め、書き込み段へ渡す。
    /// 一括モードでは、メモリが一杯になるまで読んでからまとめて渡し、書き終わるまで次を読まない。
    /// 大きいファイルはこのスレッドで通常経路 (読み書き並行パイプライン) によりコピーする。
    /// </summary>
    private void ReaderLoop(int index, ConcurrentQueue<FileJob> q, StageContext c, CancellationToken ct)
    {
        FileCopier.Pack? pack = null;
        var pending = new List<FileCopier.SmallItem>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                c.Tuner.Tick();
                if (!c.Tuner.IsActive(index))
                {
                    // 現在の読み込み方式ではこの担当は休み (HDDで本数を絞っているとき)
                    if (q.IsEmpty) break;
                    Thread.Sleep(20);
                    continue;
                }
                if (!q.TryDequeue(out var job)) break;
                if (job.Size > c.Chunk) { Inline(job); continue; }
                FileCopier.SmallItem? item;
                bool oversize;
                c.Exclusive.EnterReadLock();
                try
                {
                    bool unbuffered = c.Tuner.Current.Unbuffered;
                    item = c.Copier.ReadSmall(job, ref pack, waitForBuffer: !c.Bulk, unbuffered, out oversize, ct);
                    if (item == null && !oversize)
                    {
                        // 一括モードでメモリが一杯: ここまでの分を書き込ませ、終わってから続きを読む
                        HandOff(waitIdle: true);
                        item = c.Copier.ReadSmall(job, ref pack, waitForBuffer: true, unbuffered, out oversize, ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    c.RetryQ.Enqueue(job);   // ロック中など: 後で再試行付きの通常経路で
                    continue;
                }
                finally
                {
                    c.Exclusive.ExitReadLock();
                }
                if (oversize || item == null) { Inline(job); continue; }   // 計画後にファイルが大きくなった
                c.Tuner.Record(item.Meta.Size);
                c.Gate.Add();
                if (c.Bulk) pending.Add(item);
                else c.Channel.Writer.TryWrite(item);
            }
            HandOff(waitIdle: false);
        }
        finally
        {
            pack?.Release();
            foreach (var it in pending) { it.Pack.Release(); c.Gate.Done(); }
        }

        void HandOff(bool waitIdle)
        {
            foreach (var it in pending) c.Channel.Writer.TryWrite(it);
            pending.Clear();
            if (waitIdle) c.Gate.WaitZero(ct);
        }

        void Inline(FileJob job)
        {
            if (c.Bulk)
            {
                // 同一HDD: 書き込み段を空にしてから、メモリを最大限使って1ファイルずつ
                HandOff(waitIdle: true);
                pack?.Release();
                pack = null;
            }
            // HDDから複数本で読んでいる場合、大きいファイルの間は他の読み込みを止めてシークを防ぐ
            bool exclusive = c.Tuner.MaxThreads > 1;
            if (exclusive) c.Exclusive.EnterWriteLock();
            try
            {
                var counter = new JobCounter();
                var p = CopyWithRetry(job, counter, c.Copier, c.Stats, ct);
                if (p != null) CommitBatch([(p, counter)], c.Copier, c.Stats);
            }
            finally
            {
                if (exclusive) c.Exclusive.ExitWriteLock();
                c.Tuner.Taint();
            }
        }
    }

    /// <summary>書き込み段: 読み込み済みの小さいファイルを書き込み・検証し、グループコミットで確定する。</summary>
    private static void WriterLoop(StageContext c, CancellationToken ct)
    {
        var batch = new List<(FileCopier.Prepared P, JobCounter C)>();
        var since = Stopwatch.StartNew();
        var reader = c.Channel.Reader;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!reader.TryRead(out var it))
                {
                    var wait = reader.WaitToReadAsync(ct).AsTask();
                    if (batch.Count > 0)
                    {
                        // 次が来ないまま一定時間たったら、溜まった分を確定させる (進捗表示と電源断対策)
                        var left = GroupCommitInterval - since.Elapsed;
                        if (left > TimeSpan.Zero) Task.WhenAny(wait, Task.Delay(left)).Wait();
                        if (!wait.IsCompleted) { CommitBatch(batch, c.Copier, c.Stats); since.Restart(); }
                    }
                    if (!wait.GetAwaiter().GetResult()) break;   // 読み込み段が終了
                    continue;
                }

                var counter = new JobCounter();
                FileCopier.Prepared? p = null;
                try
                {
                    p = c.Copier.WriteSmall(it, counter, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception)
                {
                    Interlocked.Add(ref c.Stats.CopiedBytes, -counter.Copied);
                    Interlocked.Add(ref c.Stats.VerifiedBytes, -counter.Verified);
                    c.RetryQ.Enqueue(it.Job);   // 後でコピー元から読み直して再試行
                }
                finally
                {
                    it.Pack.Release();
                    c.Gate.Done();
                }
                if (p == null) continue;
                batch.Add((p, counter));
                if (!p.NeedsGroupFlush || batch.Count >= GroupCommitFiles || since.Elapsed >= GroupCommitInterval)
                {
                    CommitBatch(batch, c.Copier, c.Stats);
                    since.Restart();
                }
            }
            if (!ct.IsCancellationRequested) CommitBatch(batch, c.Copier, c.Stats);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            foreach (var (p, _) in batch) FileCopier.Discard(p);
            if (ct.IsCancellationRequested)
                while (reader.TryRead(out var rest)) { rest.Pack.Release(); c.Gate.Done(); }
        }
    }

    private static void CommitBatch(List<(FileCopier.Prepared P, JobCounter C)> batch, FileCopier copier, Stats stats)
    {
        if (batch.Count == 0) return;
        var failed = copier.CommitBatch(batch.Select(b => b.P).ToList());
        var failedSet = failed.Select(f => f.P).ToHashSet();
        foreach (var (p, c) in batch)
        {
            if (failedSet.Contains(p))
            {
                Interlocked.Add(ref stats.CopiedBytes, -c.Copied);
                Interlocked.Add(ref stats.VerifiedBytes, -c.Verified);
                continue;
            }
            stats.Hashes.Enqueue((p.Job.RelPath, p.Hash));
            Interlocked.Increment(ref stats.FilesDone);
        }
        foreach (var (p, e) in failed)
        {
            Interlocked.Increment(ref stats.FilesFailed);
            stats.Errors.Enqueue($"{p.Job.Src}: {e.Message}");
        }
        batch.Clear();
    }

    private FileCopier.Prepared? CopyWithRetry(FileJob job, JobCounter counter, FileCopier copier, Stats stats, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return copier.CopyToTemp(job, counter, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception e)
            {
                Interlocked.Add(ref stats.CopiedBytes, -counter.Copied);
                Interlocked.Add(ref stats.VerifiedBytes, -counter.Verified);
                counter.Copied = counter.Verified = 0;
                if (attempt < opt.Retries && IsRetryable(e))
                {
                    if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt + 1))) return null;
                    continue;
                }
                Interlocked.Increment(ref stats.FilesFailed);
                stats.Errors.Enqueue($"{job.Src}: {e.Message}");
                return null;
            }
        }
    }

    private static bool IsRetryable(Exception e)
    {
        if (e is VerifyException) return true;
        if (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException) return false;
        if (e is IOException io)
        {
            int code = io.HResult & 0xFFFF;
            return code is not (112 /*DISK_FULL*/ or 39 /*HANDLE_DISK_FULL*/ or 80 /*FILE_EXISTS*/ or 183 /*ALREADY_EXISTS*/);
        }
        return false;
    }

    public static string Fmt(long bytes)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        int i = 0;
        while (Math.Abs(v) >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:F2} {u[i]}";
    }
}
