using System.IO.Hashing;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace VeriCopy;

/// <param name="Streams">名前付きストリーム (":Zone.Identifier:$DATA" など)。なければ null</param>
internal readonly record struct FileMeta(long Size, DateTime Creation, DateTime LastWrite, DateTime LastAccess, FileAttributes Attributes,
                                         string[]? Streams)
{
    public static FileMeta From(SafeFileHandle h) => new(
        RandomAccess.GetLength(h),
        File.GetCreationTimeUtc(h), File.GetLastWriteTimeUtc(h), File.GetLastAccessTimeUtc(h),
        File.GetAttributes(h), Native.GetNamedStreams(h));

    public void ApplyTimes(SafeFileHandle h)
    {
        File.SetCreationTimeUtc(h, Creation);
        File.SetLastWriteTimeUtc(h, LastWrite);
        File.SetLastAccessTimeUtc(h, LastAccess);
    }

    public void ApplyTimes(string path)
    {
        File.SetCreationTimeUtc(path, Creation);
        File.SetLastWriteTimeUtc(path, LastWrite);
        File.SetLastAccessTimeUtc(path, LastAccess);
    }
}

internal sealed class VerifyException(string message) : IOException(message);

/// <summary>1ファイル分の進捗 (失敗時に全体進捗から差し引くため)</summary>
internal sealed class JobCounter { public long Copied, Verified; }

/// <summary>
/// 1ファイルのコピー処理。
///  1. 一時ファイル (.名前.xxxx.vcpart) に書き込む — コピー先の既存ファイルは最後まで触らない
///  2. 読み込みと同時に xxHash128 を計算
///  3. FlushFileBuffers で媒体まで書き出し
///  4. 一時ファイルを非バッファ読み込みで読み戻し、ハッシュ照合 (OSキャッシュではなくディスクの実データを検証)
///  5. 原子的リネームで本来の名前に置き換え、属性を復元
/// </summary>
internal sealed class FileCopier
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int Align = AlignedBuffer.Alignment;

    private readonly BufferPool _pool;
    private readonly Options _opt;
    private readonly Stats _stats;
    private readonly bool _bulk;          // 同一HDD上のコピー: RAMに大きく溜めてから書く
    private readonly int _readDepth;
    private readonly int _writeDepth;
    private readonly int _bulkDepth;

    private const FileAttributes CopiedAttributes =
        FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System |
        FileAttributes.Archive | FileAttributes.NotContentIndexed;

    // 小さいファイルを非バッファ1ハンドル方式で処理するか (SSD向け)。
    // HDDでは小さな直接書き込みが散らばってシークが増えるため、OSのキャッシュでまとめて書くバッファ方式の方が速い。
    private readonly bool _smallUnbuffered;
    private readonly bool _streamsSupported;   // コピー先が名前付きストリームを保存できるか
    private readonly bool _recycleReplaced;    // 上書きで置き換える古いファイルをごみ箱へ移すか

    public FileCopier(BufferPool pool, Options opt, Stats stats, bool bulk, int queueDepth, int bulkDepth, bool smallUnbuffered,
                      bool streamsSupported, bool recycleReplaced)
    {
        _pool = pool; _opt = opt; _stats = stats; _bulk = bulk; _smallUnbuffered = smallUnbuffered;
        _streamsSupported = streamsSupported; _recycleReplaced = recycleReplaced;
        _readDepth = queueDepth; _writeDepth = queueDepth; _bulkDepth = bulkDepth;
    }

    private static long AlignUp(long v) => (v + Align - 1) & ~(long)(Align - 1);

    private static string TempPathFor(string dst)
    {
        string dir = Path.GetDirectoryName(dst)!;
        string name = Path.GetFileName(dst);
        string rnd = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        string tmp = name.Length + 20 <= 255 ? $".{name}.{rnd}.vcpart" : $".{rnd}.vcpart";
        return Path.Combine(dir, tmp);
    }

    /// <summary>一時ファイルへのコピーと検証が済み、確定 (リネーム) 待ちのファイル。</summary>
    public sealed record Prepared(FileJob Job, string Tmp, FileMeta Meta, UInt128 Hash, bool NeedsGroupFlush);

    /// <summary>
    /// 一時ファイルへコピーし検証する。
    /// 小さいファイルは「グループコミット」: ファイルごとの FlushFileBuffers を省き、
    /// 検証の非バッファ読み込みでデータをデバイスへ書き出させたうえで、バッチ単位で1回だけ
    /// フラッシュしてからリネームする (CommitBatch)。電源断時に「名前は完成しているが中身が壊れた」
    /// ファイルが残らないよう、リネームは必ずフラッシュ後に行う。
    /// </summary>
    public Prepared CopyToTemp(FileJob job, JobCounter counter, CancellationToken ct)
    {
        string tmp = TempPathFor(job.Dst);
        try
        {
            bool large = job.Size > _pool.ChunkSize;
            UInt128 hash;
            FileMeta meta;
            bool verified = false, groupFlush = false;
            if (large)
            {
                (hash, meta) = CopyLargeAsync(job, tmp, counter, ct).GetAwaiter().GetResult();
            }
            else if (_smallUnbuffered && TryCopySmallUnbuffered(job.Src, tmp, counter, ct) is { } r)
            {
                // 非バッファで書いたデータは既にデバイスに届いているので、バッチ単位の1回のフラッシュで確定できる
                (hash, meta) = (r.Hash, r.Meta);
                verified = _opt.Verify;
                groupFlush = _opt.Flush;
            }
            else
            {
                // 非バッファI/O非対応のファイルシステム向けの旧経路
                groupFlush = _opt.Flush && _opt.Verify;
                (hash, meta) = CopyBuffered(job.Src, tmp, counter, flushEach: _opt.Flush && !groupFlush, ct);
            }

            if (_opt.Verify && !verified)
            {
                (UInt128 dh, long dlen) = HashUnbufferedAsync(tmp, counter, ct).GetAwaiter().GetResult();
                if (dlen != meta.Size || dh != hash)
                    throw new VerifyException($"検証エラー: 書き込んだデータが一致しません (src={hash:x32}, dst={dh:x32})");
            }
            return new Prepared(job, tmp, meta, hash, groupFlush);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>バッチをまとめてフラッシュし、1件ずつ確定する。失敗したものを返す。</summary>
    public List<(Prepared P, Exception Error)> CommitBatch(IReadOnlyList<Prepared> batch)
    {
        var failed = new List<(Prepared, Exception)>();
        var flushTarget = batch.LastOrDefault(p => p.NeedsGroupFlush);
        if (flushTarget != null)
        {
            try
            {
                // 1回のフラッシュでNTFSログ (メタデータ) とデバイスの書き込みキャッシュが媒体に書き出される
                using var h = File.OpenHandle(flushTarget.Tmp, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                Native.Flush(h);
            }
            catch (Exception e)
            {
                foreach (var p in batch) { TryDelete(p.Tmp); failed.Add((p, e)); }
                return failed;
            }
        }
        Prepared? lastCommitted = null;
        foreach (var p in batch)
        {
            try { Commit(p.Tmp, p.Job, p.Meta); lastCommitted = p; }
            catch (Exception e) { TryDelete(p.Tmp); failed.Add((p, e)); }
        }
        if (flushTarget != null && lastCommitted != null)
        {
            // リネーム (メタデータ) のジャーナルも媒体に書き出し、「完了」= 電源断でも消えない状態にする。
            // ここで失敗しても、データは検証済みで、最悪でも再実行時に再コピーされるだけなので致命的ではない。
            try
            {
                using var h = File.OpenHandle(lastCommitted.Job.Dst, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                Native.Flush(h);
            }
            catch { }
        }
        return failed;
    }

    public static void Discard(Prepared p) => TryDelete(p.Tmp);

    // ---------------------------------------------------------------- 小さいファイル: 読み込み段と書き込み段の分離
    //
    // 読み込み (コピー元ディスクに合わせた本数。HDDならパス順に1本) と、書き込み+検証 (コピー先に合わせた本数) を
    // 別スレッドで並行させる。読んだデータはプールのバッファに詰め込み (1バッファに複数ファイル)、
    // 参照カウントで全ファイルの書き込みが終わったらプールへ返す。

    /// <summary>複数の小さいファイルを詰め込む読み込みバッファ</summary>
    public sealed class Pack(AlignedBuffer buf, BufferPool pool)
    {
        public readonly AlignedBuffer Buf = buf;
        public int Used;
        private int _refs = 1;   // 読み込み側の参照
        public void AddRef() => Interlocked.Increment(ref _refs);
        public void Release() { if (Interlocked.Decrement(ref _refs) == 0) pool.Return(Buf); }
    }

    /// <summary>読み込み済みの小さいファイル (データは Pack 内の Offset から、セクタ境界までゼロ埋め済み)</summary>
    public sealed record SmallItem(FileJob Job, Pack Pack, int Offset, FileMeta Meta, UInt128 Hash);

    /// <summary>
    /// 小さいファイルを読み込んで pack に追加する。pack が満杯なら新しいバッファを借りる
    /// (bulk モードでは借りられなければ null を返し、呼び出し側が書き込み完了を待ってから再試行する)。
    /// ファイルがプールのバッファより大きくなっていた場合は Oversize=true を返す (呼び出し側で通常経路へ)。
    /// </summary>
    public SmallItem? ReadSmall(FileJob job, ref Pack? pack, bool waitForBuffer, bool tryUnbuffered, out bool oversize, CancellationToken ct)
    {
        oversize = false;
        // 非バッファ読み込み: ファイル全体を1回の要求で読む。キャッシュ経由だと小さな要求に分割され、
        // 多くのHDDで大幅に遅くなる (USB HDD の 3,000 ファイルで 7.4s → 2.3s)。
        // ただし断片化したボリュームでは、キャッシュ経由の並列読み込みの方が速いことがある (ReadTuner が選ぶ)。
        bool unbuffered = tryUnbuffered;
        SafeFileHandle? src = null;
        if (unbuffered)
        {
            try { src = File.OpenHandle(job.Src, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); }
            catch (IOException e) when (IsUnbufferedUnsupported(e)) { unbuffered = false; }
        }
        src ??= File.OpenHandle(job.Src, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        using var _ = src;
        var meta = FileMeta.From(src);
        if (meta.Size > _pool.ChunkSize) { oversize = true; return null; }
        int size = (int)meta.Size, need = (int)AlignUp(size);

        if (pack == null || pack.Buf.Length - pack.Used < need)
        {
            AlignedBuffer? b;
            if (waitForBuffer) b = _pool.Rent(ct);
            else if (!_pool.TryRent(out b)) return null;
            pack?.Release();
            pack = new Pack(b!, _pool);
        }

        var span = pack.Buf.GetSpan().Slice(pack.Used, need);
        int total = 0;
        while (total < size)
        {
            ct.ThrowIfCancellationRequested();
            // 非バッファ時はセクタ境界まで要求する (EOF で実サイズ分だけ返る)
            int n = RandomAccess.Read(src, unbuffered ? span[total..] : span[total..size], total);
            if (n == 0) break;
            total += n;
        }
        // FileShare.Read で開いているので読み込み中に他から書き換えられることはないが、念のためサイズを確認
        if (total != size || RandomAccess.GetLength(src) != size)
            throw new IOException("コピー中にコピー元のサイズが変化しました");
        span[size..].Clear();   // 末尾パディングはゼロ埋め

        var item = new SmallItem(job, pack, pack.Used, meta, XxHash128.HashToUInt128(span[..size]));
        pack.AddRef();
        pack.Used += need;
        return item;
    }

    /// <summary>読み込み済みの小さいファイルを一時ファイルに書き込み、検証する。Pack の参照は呼び出し側で解放する。</summary>
    public Prepared WriteSmall(SmallItem it, JobCounter counter, CancellationToken ct)
    {
        string tmp = TempPathFor(it.Job.Dst);
        try
        {
            int size = (int)it.Meta.Size, len = (int)AlignUp(size);
            var span = it.Pack.Buf.GetSpan().Slice(it.Offset, len);
            bool unbuffered = _smallUnbuffered;
            SafeFileHandle? dst = null;
            if (unbuffered)
            {
                try { dst = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, NoBuffering); }
                catch (IOException e) when (IsUnbufferedUnsupported(e)) { unbuffered = false; }
            }
            dst ??= File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.None, preallocationSize: size);

            bool verified = false;
            using (dst)
            {
                ct.ThrowIfCancellationRequested();
                if (size > 0) RandomAccess.Write(dst, unbuffered ? span : span[..size], 0);
                AddCopied(counter, size);
                if (unbuffered)
                {
                    // 同じハンドルで非バッファ読み戻し (読み込み済みデータの領域を再利用。ハッシュは計算済み)
                    if (_opt.Verify && size > 0) { VerifyInto(dst, span, size, it.Hash, counter); verified = true; }
                    Native.SetEndOfFile(dst, size);
                }
                it.Meta.ApplyTimes(dst);
                if (!unbuffered && _opt.Flush && !_opt.Verify) Native.Flush(dst);
            }

            if (_opt.Verify && !verified && size > 0)
            {
                SafeFileHandle vh;
                try { vh = File.OpenHandle(tmp, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering); }
                catch (IOException e) when (IsUnbufferedUnsupported(e))
                {
                    vh = File.OpenHandle(tmp, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                using (vh) VerifyInto(vh, span, size, it.Hash, counter);
            }
            bool groupFlush = unbuffered ? _opt.Flush : _opt.Flush && _opt.Verify;
            return new Prepared(it.Job, tmp, it.Meta, it.Hash, groupFlush);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private void VerifyInto(SafeFileHandle h, Span<byte> span, int size, UInt128 expect, JobCounter counter)
    {
        int got = 0;
        while (got < size)
        {
            int n = RandomAccess.Read(h, span[got..], got);
            if (n == 0) break;
            got += n;
        }
        if (got < size) throw new VerifyException($"検証エラー: 読み戻しが途中で終了しました (offset {got})");
        var dh = XxHash128.HashToUInt128(span[..size]);
        Interlocked.Add(ref counter.Verified, size);
        Interlocked.Add(ref _stats.VerifiedBytes, size);
        if (dh != expect) throw new VerifyException($"検証エラー: 書き込んだデータが一致しません (src={expect:x32}, dst={dh:x32})");
    }

    // ---------------------------------------------------------------- 小さいファイル: 1ハンドルで書き込み+読み戻し

    /// <summary>
    /// 小さいファイルを、コピー先を「非バッファ・読み書き両用」の1つのハンドルで開いて処理する。
    /// 書き込み → 同じハンドルで非バッファ読み戻し → ハッシュ照合 → サイズ確定 の順。
    /// 検証のためにファイルを開き直さないので、ファイルごとのオープン/クローズとキャッシュ書き出しのコストがなくなる。
    /// 非バッファI/Oが使えない場合は null を返す (呼び出し側が旧経路で処理する)。
    /// </summary>
    private (UInt128 Hash, FileMeta Meta)? TryCopySmallUnbuffered(string srcPath, string tmp, JobCounter counter, CancellationToken ct)
    {
        using var src = File.OpenHandle(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        var meta = FileMeta.From(src);
        var buf = _pool.Rent(ct);
        try
        {
            SafeFileHandle dst;
            try
            {
                dst = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, NoBuffering);
            }
            catch (IOException e) when (IsUnbufferedUnsupported(e))
            {
                return null;
            }

            using (dst)
            {
                var span = buf.GetSpan();
                var hasher = new XxHash128();
                long off = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = RandomAccess.Read(src, span, off);
                    if (n == 0) break;
                    hasher.Append(span[..n]);
                    int wlen = (int)AlignUp(n);
                    if (wlen > n) span[n..wlen].Clear();
                    RandomAccess.Write(dst, span[..wlen], off);
                    off += n;
                    AddCopied(counter, n);
                    if (n < span.Length) break;   // 末尾 (非バッファ書き込みは境界揃えのため、端数チャンクの後は続けない)
                }
                if (off != meta.Size) throw new IOException("コピー中にコピー元のサイズが変化しました");
                var hash = hasher.GetCurrentHashAsUInt128();

                if (_opt.Verify)
                {
                    // 同じハンドルで非バッファ読み戻し (OSキャッシュを通らず、デバイスから読む)
                    var vh = new XxHash128();
                    for (long voff = 0; voff < off;)
                    {
                        int want = (int)Math.Min(span.Length, off - voff);
                        int n = RandomAccess.Read(dst, span[..(int)AlignUp(want)], voff);
                        if (n < want) throw new VerifyException($"検証エラー: 読み戻しが途中で終了しました (offset {voff})");
                        vh.Append(span[..want]);
                        voff += want;
                        Interlocked.Add(ref counter.Verified, want);
                        Interlocked.Add(ref _stats.VerifiedBytes, want);
                    }
                    var dh = vh.GetCurrentHashAsUInt128();
                    if (dh != hash)
                        throw new VerifyException($"検証エラー: 書き込んだデータが一致しません (src={hash:x32}, dst={dh:x32})");
                }

                Native.SetEndOfFile(dst, meta.Size);
                meta.ApplyTimes(dst);
                return (hash, meta);
            }
        }
        finally
        {
            _pool.Return(buf);
        }
    }

    // ---------------------------------------------------------------- バッファI/O (非バッファ非対応時のフォールバック)

    private (UInt128, FileMeta) CopyBuffered(string srcPath, string tmp, JobCounter counter, bool flushEach, CancellationToken ct)
    {
        // FileShare.Read: コピー中に他プロセスが書き換えるのを防ぐ (書き込み中のファイルは開けずエラー→再試行)
        using var src = File.OpenHandle(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        var meta = FileMeta.From(src);
        var buf = _pool.Rent(ct);
        try
        {
            var hasher = new XxHash128();
            using var dst = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                            FileOptions.None, preallocationSize: meta.Size);
            long off = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(src, buf.GetSpan(), off);
                if (n == 0) break;
                var s = buf.GetSpan()[..n];
                hasher.Append(s);
                RandomAccess.Write(dst, s, off);
                off += n;
                AddCopied(counter, n);
            }
            if (off != meta.Size) throw new IOException("コピー中にコピー元のサイズが変化しました");
            meta.ApplyTimes(dst);
            if (flushEach) Native.Flush(dst);
            return (hasher.GetCurrentHashAsUInt128(), meta);
        }
        finally
        {
            _pool.Return(buf);
        }
    }

    // ---------------------------------------------------------------- 大きいファイル: 非バッファ + 非同期パイプライン

    private async Task<(UInt128, FileMeta)> CopyLargeAsync(FileJob job, string tmp, JobCounter counter, CancellationToken ct)
    {
        SafeFileHandle src;
        try
        {
            src = File.OpenHandle(job.Src, FileMode.Open, FileAccess.Read, FileShare.Read,
                                  NoBuffering | FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException e) when (IsUnbufferedUnsupported(e))
        {
            return CopyBuffered(job.Src, tmp, counter, _opt.Flush, ct);
        }

        using (src)
        {
            var meta = FileMeta.From(src);
            SafeFileHandle dst;
            try
            {
                dst = File.OpenHandle(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                      NoBuffering | FileOptions.Asynchronous);
            }
            catch (IOException e) when (IsUnbufferedUnsupported(e))
            {
                src.Dispose();
                return CopyBuffered(job.Src, tmp, counter, _opt.Flush, ct);
            }

            using (dst)
            {
                Native.TryPreallocate(dst, AlignUp(meta.Size));
                var hasher = new XxHash128();
                long copied = _bulk
                    ? await BulkCopyAsync(src, dst, meta.Size, hasher, counter, ct).ConfigureAwait(false)
                    : await PipelineCopyAsync(src, dst, meta.Size, hasher, counter, ct).ConfigureAwait(false);
                if (copied != meta.Size) throw new IOException("コピー中にコピー元のサイズが変化しました");

                // 末尾はセクタ境界まで書いているので本来のサイズに切り詰める
                Native.SetEndOfFile(dst, meta.Size);
                meta.ApplyTimes(dst);
                if (_opt.Flush) Native.Flush(dst);
                return (hasher.GetCurrentHashAsUInt128(), meta);
            }
        }
    }

    internal static bool IsUnbufferedUnsupported(IOException e)
    {
        int code = e.HResult & 0xFFFF;
        return code is 87 /*INVALID_PARAMETER*/ or 50 /*NOT_SUPPORTED*/ or 1 /*INVALID_FUNCTION*/;
    }

    private readonly record struct ReadResult(AlignedBuffer Buf, long Offset, int Count);

    private async Task<ReadResult> ReadChunkAsync(SafeFileHandle h, AlignedBuffer buf, long off, int want, CancellationToken ct)
    {
        try
        {
            int len = (int)AlignUp(want);
            int n = await RandomAccess.ReadAsync(h, buf.Memory[..len], off, ct).ConfigureAwait(false);
            if (n < want) throw new IOException($"読み込みが途中で終了しました (offset {off})。ファイルが変更された可能性があります");
            return new ReadResult(buf, off, want);
        }
        catch
        {
            _pool.Return(buf);
            throw;
        }
    }

    private async Task ReleaseAsync(Task<ReadResult> t)
    {
        try { var r = await t.ConfigureAwait(false); _pool.Return(r.Buf); }
        catch { /* 失敗した読み込みのバッファは ReadChunkAsync 内で返却済み */ }
    }

    private static int PrepareWrite(ReadResult r)
    {
        int wlen = (int)AlignUp(r.Count);
        // 末尾パディングはゼロ埋め (他ファイルのデータがスラック領域に残らないように)
        if (wlen > r.Count) r.Buf.GetSpan()[r.Count..wlen].Clear();
        return wlen;
    }

    /// <summary>
    /// 読み込みと書き込みを並行に行うパイプライン。
    /// 読み込みを最大 readDepth 個先行発行し、到着順にハッシュ計算 → 書き込みを最大 writeDepth 個並行発行する。
    /// </summary>
    private async Task<long> PipelineCopyAsync(SafeFileHandle src, SafeFileHandle dst, long size, XxHash128 hasher,
                                               JobCounter counter, CancellationToken ct)
    {
        int chunk = _pool.ChunkSize;
        using var lcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lt = lcts.Token;
        var ch = Channel.CreateBounded<Task<ReadResult>>(new BoundedChannelOptions(_readDepth)
        {
            SingleReader = true, SingleWriter = true,
        });

        var reader = Task.Run(async () =>
        {
            try
            {
                for (long off = 0; off < size; off += chunk)
                {
                    var buf = await _pool.RentAsync(lt).ConfigureAwait(false);
                    var t = ReadChunkAsync(src, buf, off, (int)Math.Min(chunk, size - off), lt);
                    if (!ch.Writer.TryWrite(t))
                    {
                        try { await ch.Writer.WriteAsync(t, lt).ConfigureAwait(false); }
                        catch { await ReleaseAsync(t).ConfigureAwait(false); throw; }
                    }
                }
                ch.Writer.TryComplete();
            }
            catch (Exception e)
            {
                ch.Writer.TryComplete(e);
            }
        });

        var pending = new Queue<(Task Task, AlignedBuffer Buf, int Count)>();
        long total = 0;
        try
        {
            await foreach (var t in ch.Reader.ReadAllAsync(lt).ConfigureAwait(false))
            {
                var r = await t.ConfigureAwait(false);
                hasher.Append(r.Buf.GetSpan()[..r.Count]);
                int wlen = PrepareWrite(r);
                Task wt;
                try { wt = RandomAccess.WriteAsync(dst, r.Buf.Memory[..wlen], r.Offset, lt).AsTask(); }
                catch { _pool.Return(r.Buf); throw; }
                pending.Enqueue((wt, r.Buf, r.Count));
                total += r.Count;
                while (pending.Count >= _writeDepth) await CompleteWriteAsync(pending, counter).ConfigureAwait(false);
            }
            while (pending.Count > 0) await CompleteWriteAsync(pending, counter).ConfigureAwait(false);
            await reader.ConfigureAwait(false);
            return total;
        }
        catch
        {
            // 後片付け: 実行中のI/Oを待ってからバッファをすべてプールに返す
            lcts.Cancel();
            while (pending.Count > 0)
            {
                var p = pending.Dequeue();
                try { await p.Task.ConfigureAwait(false); } catch { }
                _pool.Return(p.Buf);
            }
            await reader.ConfigureAwait(false);
            while (ch.Reader.TryRead(out var t)) await ReleaseAsync(t).ConfigureAwait(false);
            throw;
        }
    }

    private async Task CompleteWriteAsync(Queue<(Task Task, AlignedBuffer Buf, int Count)> pending, JobCounter counter)
    {
        var p = pending.Dequeue();
        try { await p.Task.ConfigureAwait(false); }
        finally { _pool.Return(p.Buf); }
        AddCopied(counter, p.Count);
    }

    /// <summary>
    /// 同一HDD内コピー用。読み込みと書き込みを同時に行うとヘッドが往復してシークで極端に遅くなるため、
    /// 物理メモリに大きくまとめて読み込んでから、まとめて書き込む。
    /// </summary>
    private async Task<long> BulkCopyAsync(SafeFileHandle src, SafeFileHandle dst, long size, XxHash128 hasher,
                                           JobCounter counter, CancellationToken ct)
    {
        int chunk = _pool.ChunkSize;
        long off = 0;
        var batch = new List<ReadResult>(_bulkDepth);
        while (off < size)
        {
            batch.Clear();
            try
            {
                while (off < size && batch.Count < _bulkDepth)
                {
                    AlignedBuffer? buf;
                    if (batch.Count == 0) buf = await _pool.RentAsync(ct).ConfigureAwait(false);
                    else if (!_pool.TryRent(out buf)) break;   // メモリが空くのを待たずに書き込みフェーズへ (デッドロック回避)
                    var r = await ReadChunkAsync(src, buf!, off, (int)Math.Min(chunk, size - off), ct).ConfigureAwait(false);
                    batch.Add(r);
                    hasher.Append(r.Buf.GetSpan()[..r.Count]);
                    off += r.Count;
                }
                foreach (var r in batch)
                {
                    int wlen = PrepareWrite(r);
                    await RandomAccess.WriteAsync(dst, r.Buf.Memory[..wlen], r.Offset, ct).ConfigureAwait(false);
                    AddCopied(counter, r.Count);
                }
            }
            finally
            {
                foreach (var r in batch) _pool.Return(r.Buf);
                batch.Clear();
            }
        }
        return off;
    }

    // ---------------------------------------------------------------- 検証: 非バッファ読み戻し

    /// <summary>
    /// 書き込んだファイルを FILE_FLAG_NO_BUFFERING で読み戻してハッシュを取る。
    /// 非バッファ読み込みはOSのファイルキャッシュを経由しないため、キャッシュ上の内容ではなく
    /// ディスクから実際に読み出したデータを検証できる (NTFSは未書き出しの部分を先に書き出す)。
    /// </summary>
    private async Task<(UInt128, long)> HashUnbufferedAsync(string path, JobCounter counter, CancellationToken ct)
    {
        SafeFileHandle h;
        try
        {
            h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                NoBuffering | FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (IOException e) when (IsUnbufferedUnsupported(e))
        {
            h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        using (h)
        {
            long size = RandomAccess.GetLength(h);
            int chunk = _pool.ChunkSize;
            int depth = _bulk ? 2 : _readDepth;
            var hasher = new XxHash128();
            var q = new Queue<Task<ReadResult>>();
            long next = 0;
            try
            {
                while (next < size || q.Count > 0)
                {
                    while (next < size && q.Count < depth)
                    {
                        var buf = await _pool.RentAsync(ct).ConfigureAwait(false);
                        int want = (int)Math.Min(chunk, size - next);
                        q.Enqueue(ReadChunkAsync(h, buf, next, want, ct));
                        next += want;
                    }
                    var r = await q.Dequeue().ConfigureAwait(false);
                    try { hasher.Append(r.Buf.GetSpan()[..r.Count]); }
                    finally { _pool.Return(r.Buf); }
                    Interlocked.Add(ref counter.Verified, r.Count);
                    Interlocked.Add(ref _stats.VerifiedBytes, r.Count);
                }
            }
            catch
            {
                while (q.Count > 0) await ReleaseAsync(q.Dequeue()).ConfigureAwait(false);
                throw;
            }
            return (hasher.GetCurrentHashAsUInt128(), size);
        }
    }

    // ---------------------------------------------------------------- 確定

    private void Commit(string tmp, FileJob job, FileMeta meta)
    {
        if (meta.Streams != null) CopyStreams(job, tmp, meta.Streams);
        bool existed = File.Exists(job.Dst);
        if (existed)
        {
            if (!job.AllowReplace) throw new IOException("コピー中にコピー先へ同名ファイルが作成されました (上書きしません)");
            var a = File.GetAttributes(job.Dst);
            if ((a & FileAttributes.ReadOnly) != 0) File.SetAttributes(job.Dst, a & ~FileAttributes.ReadOnly);
        }

        if (existed && _recycleReplaced) ReplaceKeepingOld(tmp, job.Dst);
        // 同一ボリューム内のリネームは原子的。置き換え時も旧ファイルは新ファイルの検証完了まで残る
        else File.Move(tmp, job.Dst, overwrite: existed);

        // NTFSのトンネリング機能で作成日時が旧ファイルのものに戻る場合があるため再設定
        if (existed) meta.ApplyTimes(job.Dst);

        var want = meta.Attributes & CopiedAttributes;
        var cur = File.GetAttributes(job.Dst) & CopiedAttributes;
        if (want != cur) File.SetAttributes(job.Dst, want == 0 ? FileAttributes.Normal : want);
    }

    /// <summary>
    /// 名前付きストリームを一時ファイルへコピーする (リネーム前なので、確定したファイルには必ず揃った状態で現れる)。
    /// 「インターネットから取得したファイル」の印 (Zone.Identifier) を失うと、ダウンロードした実行ファイルや
    /// Office ファイルの警告・マクロのブロックが効かなくなるため、エクスプローラーと同じく引き継ぐ。
    /// ストリームは小さいので書き込みスルーで書き、読み戻して内容を照合する。失敗してもファイル本体は確定し、注意として報告する。
    /// </summary>
    private void CopyStreams(FileJob job, string tmp, string[] streams)
    {
        if (!_opt.CopyStreams) return;
        if (!_streamsSupported)
        {
            Interlocked.Increment(ref _stats.StreamsDropped);
            return;
        }
        foreach (string s in streams)
        {
            try
            {
                using (var r = new FileStream(job.Src + s, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
                using (var w = new FileStream(tmp + s, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
                    r.CopyTo(w, 1 << 16);
                if (!SameContent(job.Src + s, tmp + s)) throw new IOException("読み戻した内容が一致しません");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _stats.Warnings.Enqueue($"{job.Src}{s}: 追加のデータストリームをコピーできません: {e.Message}");
            }
        }
    }

    /// <summary>
    /// 上書き時、置き換えられる古いファイルをごみ箱へ移す (誤って上書きしても元に戻せるように)。
    ///  1. 古いファイルに「名前 (上書き前 日時).拡張子」のハードリンクを作る (データはそのまま。NTFS のみ)
    ///  2. 新しいファイルを原子的リネームで本来の名前に置き換える (本来の名前が消える瞬間がない)
    ///  3. 退避した名前をごみ箱へ移す
    /// ハードリンクが作れない場合 (exFAT など) は、古いファイルをその名前へ改名してから置き換える。
    /// 途中で止まっても、退避名のファイルとして古い版が残るだけで失われない。
    /// </summary>
    private void ReplaceKeepingOld(string tmp, string dst)
    {
        string dir = Path.GetDirectoryName(dst)!;
        string stem = Path.GetFileNameWithoutExtension(dst), ext = Path.GetExtension(dst);
        string when = File.GetLastWriteTime(dst).ToString("yyyy-MM-dd HHmmss");
        string bak = Path.Combine(dir, $"{stem} (上書き前 {when}){ext}");
        if (File.Exists(bak) || bak.Length >= 32000)
            bak = Path.Combine(dir, $"{stem} (上書き前 {when} {Convert.ToHexString(RandomNumberGenerator.GetBytes(2))}){ext}");

        if (Native.TryCreateHardLink(bak, dst))
        {
            File.Move(tmp, dst, overwrite: true);
        }
        else
        {
            File.Move(dst, bak);
            try { File.Move(tmp, dst); }
            catch { try { File.Move(bak, dst); } catch { } throw; }
        }

        if (Native.MoveToRecycleBin(bak)) Interlocked.Increment(ref _stats.Recycled);
        else _stats.Warnings.Enqueue($"{dst}: 上書き前の古い版をごみ箱へ移せなかったため、{Path.GetFileName(bak)} として残しています");
    }

    private static bool SameContent(string a, string b)
    {
        using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        if (x.Length != y.Length) return false;
        var bx = new byte[1 << 16];
        var by = new byte[1 << 16];
        while (true)
        {
            int n = x.ReadAtLeast(bx, bx.Length, throwOnEndOfStream: false);
            int m = y.ReadAtLeast(by.AsSpan(0, n), n, throwOnEndOfStream: false);
            if (n != m || !bx.AsSpan(0, n).SequenceEqual(by.AsSpan(0, m))) return false;
            if (n < bx.Length) return true;
        }
    }

    private void AddCopied(JobCounter c, long n)
    {
        Interlocked.Add(ref c.Copied, n);
        Interlocked.Add(ref _stats.CopiedBytes, n);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
