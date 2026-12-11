// ベンチマーク補助ツール
//   gen <dir> <largeCount> <largeMB> <smallCount> <smallMaxKB>
//       非バッファ書き込みでテストデータを生成 (OSキャッシュに載らない = コールドキャッシュ状態)
//   flush <dir>      全ファイルを FlushFileBuffers (バッファ書き込み系ツールの「本当の完了」計測用)
//   compare <a> <b>  2つのフォルダの全ファイルを xxh128 で比較
using System.Diagnostics;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

const FileOptions NoBuffering = (FileOptions)0x20000000;

switch (args.ElementAtOrDefault(0))
{
    case "gen": Gen(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]), int.Parse(args[5])); break;
    case "flush": Flush(args[1]); break;
    case "compare": return Compare(args[1], args[2]);
    case "readtest": ReadTest(args[1], args[2]); break;
    default: Console.Error.WriteLine("usage: gen|flush|compare"); return 2;
}
return 0;

static unsafe void Gen(string dir, int largeCount, int largeMB, int smallCount, int smallMaxKB)
{
    var sw = Stopwatch.StartNew();
    Directory.CreateDirectory(dir);
    const int chunk = 8 << 20;
    byte* p = (byte*)NativeMemory.AlignedAlloc(chunk, 4096);
    var span = new Span<byte>(p, chunk);
    var rnd = new Random(12345);
    rnd.NextBytes(span);
    long total = 0;

    for (int i = 0; i < largeCount; i++)
    {
        using var h = File.OpenHandle(Path.Combine(dir, $"large_{i}.bin"), FileMode.CreateNew, FileAccess.Write, FileShare.None, NoBuffering);
        long size = (long)largeMB << 20;
        for (long off = 0; off < size; off += chunk)
        {
            for (int k = 0; k < chunk; k += 4096) ((long*)(p + k))[0] = off + k + i * 7919L; // ブロックごとに内容を変える
            RandomAccess.Write(h, span, off);
        }
        total += size;
    }

    for (int i = 0; i < smallCount; i++)
    {
        string sub = Path.Combine(dir, $"d{i / 500:D3}");
        if (i % 500 == 0) Directory.CreateDirectory(sub);
        int size = rnd.Next(1, smallMaxKB * 1024);
        int aligned = (size + 4095) & ~4095;
        ((long*)p)[0] = i;
        using var h = File.OpenHandle(Path.Combine(sub, $"f{i:D6}.dat"), FileMode.CreateNew, FileAccess.Write, FileShare.None, NoBuffering);
        RandomAccess.Write(h, span[..aligned], 0);
        SetEof(h, size);
        total += size;
    }
    NativeMemory.AlignedFree(p);
    Console.WriteLine($"generated {total / (1 << 20)} MB in {sw.Elapsed.TotalSeconds:F1}s");
}

// 小さいファイルの逐次読み込み方式の比較 (HDD 読み込みの調査用)
static unsafe void ReadTest(string dir, string mode)
{
    var sw = Stopwatch.StartNew();
    var files = new List<string>();
    void Walk(string d)
    {
        var e = new DirectoryInfo(d).EnumerateFileSystemInfos().ToList();
        e.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var x in e) { if (x is DirectoryInfo) Walk(x.FullName); else files.Add(x.FullName); }
    }
    Walk(dir);
    if (mode.StartsWith("lcn"))
    {
        var lcn = files.ToDictionary(f => f, FirstLcn);
        Console.WriteLine($"  lcn lookup {sw.Elapsed.TotalSeconds:F2}s, ordered already: {files.Zip(files.Skip(1)).Count(x => lcn[x.First] <= lcn[x.Second])}/{files.Count - 1}");
        files = files.OrderBy(f => lcn[f]).ToList();
        mode = mode == "lcn" ? "nobuf" : mode[3..];
    }
    var enumT = sw.Elapsed.TotalSeconds;
    if (mode.StartsWith("par"))
    {
        bool buffered = mode.StartsWith("parb");
        int par = int.Parse(mode[(buffered ? 4 : 3)..]);
        long tot = 0;
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = par }, () => (nint)NativeMemory.AlignedAlloc(8 << 20, 4096), (f, _, buf) =>
        {
            using var h = File.OpenHandle(f, FileMode.Open, FileAccess.Read, FileShare.Read, buffered ? FileOptions.SequentialScan : (FileOptions)0x20000000);
            var s = new Span<byte>((void*)buf, 8 << 20);
            long off = 0; int n;
            while ((n = RandomAccess.Read(h, s, off)) > 0) { off += n; if (n < s.Length) break; }
            Interlocked.Add(ref tot, off);
            return buf;
        }, buf => NativeMemory.AlignedFree((void*)buf));
        Console.WriteLine($"{mode}: {files.Count} files {tot >> 20} MB  total {sw.Elapsed.TotalSeconds:F2}s");
        return;
    }
    if (mode == "mft")
    {
        // FileId (MFTレコード番号) 順に開いてMFTを先読みしてから、名前順にデータを読む
        var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in files.Select(Path.GetDirectoryName).Distinct()) foreach (var (n, id) in DirIds(d!)) ids[Path.Combine(d!, n)] = id;
        Console.WriteLine($"  ids {sw.Elapsed.TotalSeconds:F2}s, ordered already: {files.Zip(files.Skip(1)).Count(x => ids[x.First] <= ids[x.Second])}/{files.Count - 1}");
        foreach (var f in files.OrderBy(f => ids[f])) { using var h = File.OpenHandle(f, FileMode.Open, FileAccess.Read, FileShare.Read); }
        Console.WriteLine($"  open in id order {sw.Elapsed.TotalSeconds:F2}s");
        mode = "nobuf";
    }
    if (mode.StartsWith("popen"))
    {
        // 先読みスレッドが並列にファイルを開いておき、本体は開いたハンドルから順番に非バッファで読む
        int par = int.Parse(mode[5..]);
        var handles = new System.Collections.Concurrent.BlockingCollection<SafeFileHandle>[files.Count];
        var slots = new SafeFileHandle?[files.Count];
        var ready = new ManualResetEventSlim[files.Count];
        for (int i = 0; i < files.Count; i++) ready[i] = new ManualResetEventSlim();
        int next = -1;
        var sem = new SemaphoreSlim(64);   // 先行して開いておく最大数
        var openers = Enumerable.Range(0, par).Select(_ => Task.Run(() =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < files.Count)
            {
                sem.Wait();
                slots[i] = File.OpenHandle(files[i], FileMode.Open, FileAccess.Read, FileShare.Read, (FileOptions)0x20000000);
                ready[i].Set();
            }
        })).ToArray();
        byte* pb = (byte*)NativeMemory.AlignedAlloc(8 << 20, 4096);
        long tot2 = 0;
        for (int i = 0; i < files.Count; i++)
        {
            ready[i].Wait();
            using var h = slots[i]!;
            var s = new Span<byte>(pb, 8 << 20);
            long off = 0; int n;
            while ((n = RandomAccess.Read(h, s, off)) > 0) { off += n; if (n < s.Length) break; }
            tot2 += off;
            sem.Release();
        }
        Task.WaitAll(openers);
        NativeMemory.AlignedFree(pb);
        Console.WriteLine($"{mode}: {files.Count} files {tot2 >> 20} MB  total {sw.Elapsed.TotalSeconds:F2}s");
        return;
    }
    if (mode == "openonly")
    {
        foreach (var f in files) { using var h = File.OpenHandle(f, FileMode.Open, FileAccess.Read, FileShare.Read); _ = RandomAccess.GetLength(h); }
        Console.WriteLine($"{mode}: {files.Count} files  total {sw.Elapsed.TotalSeconds:F2}s");
        return;
    }
    byte* p = (byte*)NativeMemory.AlignedAlloc(8 << 20, 4096);
    var span = new Span<byte>(p, 8 << 20);
    long total = 0;
    foreach (var f in files)
    {
        switch (mode)
        {
            case "seq":
            case "meta":
            case "plain":
            {
                using var h = File.OpenHandle(f, FileMode.Open, FileAccess.Read, FileShare.Read, mode == "plain" ? FileOptions.None : FileOptions.SequentialScan);
                if (mode == "meta") { _ = RandomAccess.GetLength(h); _ = File.GetCreationTimeUtc(h); _ = File.GetLastWriteTimeUtc(h); _ = File.GetLastAccessTimeUtc(h); _ = File.GetAttributes(h); }
                long off = 0; int n;
                while ((n = RandomAccess.Read(h, span, off)) > 0) off += n;
                total += off;
                break;
            }
            case "nobuf":
            {
                using var h = File.OpenHandle(f, FileMode.Open, FileAccess.Read, FileShare.Read, (FileOptions)0x20000000);
                long off = 0; int n;
                while ((n = RandomAccess.Read(h, span, off)) > 0) { off += n; if (n < span.Length) break; }
                total += off;
                break;
            }
            case "all": total += File.ReadAllBytes(f).Length; break;
        }
    }
    NativeMemory.AlignedFree(p);
    Console.WriteLine($"{mode}: {files.Count} files {total >> 20} MB  enum {enumT:F2}s  total {sw.Elapsed.TotalSeconds:F2}s");
}

static unsafe long FirstLcn(string path)
{
    using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    long vcn = 0;
    long* outb = stackalloc long[4];
    uint ret;
    bool ok = DeviceIoControl(h, 0x00090073, &vcn, 8, outb, 32, &ret, 0);
    if (!ok && Marshal.GetLastPInvokeError() != 234) return -1;
    return *(uint*)outb > 0 ? outb[3] : -1;
}

static unsafe List<(string, long)> DirIds(string dir)
{
    var r = new List<(string, long)>();
    using var h = CreateFileW(dir, 1 /*FILE_LIST_DIRECTORY*/, 7, 0, 3, 0x02000000 /*BACKUP_SEMANTICS*/, 0);
    if (h.IsInvalid) return r;
    byte* buf = (byte*)NativeMemory.Alloc(64 * 1024);
    int cls = 11; // FileIdBothDirectoryRestartInfo
    while (GetFileInformationByHandleEx(h, cls, buf, 64 * 1024))
    {
        cls = 10;
        byte* e = buf;
        while (true)
        {
            int nameLen = *(int*)(e + 60);
            long id = *(long*)(e + 96);
            string name = new string((char*)(e + 104), 0, nameLen / 2);
            if (name != "." && name != "..") r.Add((name, id));
            int next = *(int*)e;
            if (next == 0) break;
            e += next;
        }
    }
    NativeMemory.Free(buf);
    return r;
}

[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint sa, uint disp, uint flags, nint tmpl);

[DllImport("kernel32.dll", SetLastError = true)]
static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, void* buf, uint size);

[DllImport("kernel32.dll", SetLastError = true)]
static extern unsafe bool DeviceIoControl(SafeFileHandle h, uint code, void* inBuf, uint inSize, void* outBuf, uint outSize, uint* ret, nint ov);

static void Flush(string dir)
{
    var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 16 }, f =>
    {
        using var h = File.OpenHandle(f, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        FlushFileBuffers(h);
    });
}

static int Compare(string a, string b)
{
    var fa = Directory.EnumerateFiles(a, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(a, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var fb = Directory.EnumerateFiles(b, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(b, f)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    int bad = 0;
    foreach (var m in fa.Except(fb)) { Console.WriteLine($"missing: {m}"); bad++; }
    foreach (var m in fb.Except(fa)) { Console.WriteLine($"extra: {m}"); bad++; }
    object l = new();
    Parallel.ForEach(fa.Intersect(fb), new ParallelOptions { MaxDegreeOfParallelism = 8 }, rel =>
    {
        string pa = Path.Combine(a, rel), pb = Path.Combine(b, rel);
        // FAT/exFAT は更新日時が2秒単位なので2秒以内の差は許容
        bool ok = Hash(pa) == Hash(pb) && (File.GetLastWriteTimeUtc(pa) - File.GetLastWriteTimeUtc(pb)).Duration() <= TimeSpan.FromSeconds(2);
        if (!ok) lock (l) { Console.WriteLine($"DIFF: {rel}"); bad++; }
    });
    Console.WriteLine(bad == 0 ? $"OK: {fa.Count} files identical (content + mtime)" : $"NG: {bad} differences");
    return bad == 0 ? 0 : 1;
}

static UInt128 Hash(string path)
{
    var h = new XxHash128();
    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
    h.Append(fs);
    return h.GetCurrentHashAsUInt128();
}

static unsafe void SetEof(SafeFileHandle h, long size)
{
    if (!SetFileInformationByHandle(h, 6, &size, 8)) throw new IOException("SetEof failed");
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern unsafe bool SetFileInformationByHandle(SafeFileHandle h, int cls, void* info, uint size);

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool FlushFileBuffers(SafeFileHandle h);
