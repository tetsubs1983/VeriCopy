namespace VeriCopy;

internal sealed record FileJob(string Src, string Dst, long Size, bool AllowReplace, string RelPath);
internal sealed record DirJob(string Src, string Dst, int Depth);

internal sealed class Plan
{
    public List<FileJob> Files { get; } = new();
    public List<DirJob> Dirs { get; } = new();
    public string DestRoot { get; set; } = "";
    public long Bytes { get; set; }
    public int SkippedSame { get; set; }
    /// <summary>既存ファイルを新しい版で置き換える件数</summary>
    public int Replacing { get; set; }
    public long SkippedSameBytes { get; set; }
    public List<string> Conflicts { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public List<string> StaleTemps { get; } = new();
}

public class FatalException(string message) : Exception(message);

/// <summary>クラウド同期フォルダの同期アプリが動いていない (Options.AllowOfflineCloud で続行できる)</summary>
public sealed class CloudOfflineException(string provider, string message) : FatalException(message)
{
    public string Provider { get; } = provider;
}

/// <summary>コピー元を列挙し、コピー先との差分からコピー計画を作る。</summary>
internal static class Planner
{
    private static readonly EnumerationOptions EnumOpts = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,          // 隠し・システムファイルも含める
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    public static Plan Build(Options opt)
    {
        var plan = new Plan();
        string dest = Normalize(Path.GetFullPath(opt.Dest));
        // コピー先はフォルダとして扱う (エクスプローラーと同じく、その中にコピーする)。
        // 例外: 単一ファイルを、存在しない/既存ファイルのパスへコピーする場合はファイル名指定とみなす。
        bool singleFileToFile = opt.Sources.Count == 1 && File.Exists(Path.GetFullPath(opt.Sources[0])) &&
                                !Directory.Exists(dest) && !opt.Dest.EndsWith('\\') && !opt.Dest.EndsWith('/');
        bool destIsDir = !singleFileToFile;
        if (destIsDir && File.Exists(dest)) throw new FatalException($"コピー先がファイルです: {dest}");
        plan.DestRoot = destIsDir ? dest : Path.GetDirectoryName(dest) ?? dest;

        TimeSpan tolerance = TimeTolerance(dest);
        // クラウド同期フォルダはサーバー側の日時 (秒単位) に揃えられることがあるため、FAT と同じく2秒の誤差を許容する
        // (ローカル ⇔ 同期フォルダの往復コピーで、1秒未満の差による誤った競合・上書きを防ぐ)
        if (Native.GetCloudInfo(dest) != null || opt.Sources.Any(s => Native.GetCloudInfo(s.EndsWith(@"\*") ? s[..^2] : s) != null))
            tolerance = TimeSpan.FromSeconds(2);
        // SSD同士 (ネットワーク含む) ならフォルダの列挙を並列に行う
        int threads = 1;
        try
        {
            if (opt.Sources.Count > 0 && !Native.QueryDisk(opt.Sources[0]).TreatAsRotational && !Native.QueryDisk(dest).TreatAsRotational)
                threads = 8;
        }
        catch { }

        foreach (string s in opt.Sources)
        {
            // "フォルダ\*" はフォルダの中身をコピー先直下にコピー
            bool contentsOnly = s.EndsWith(@"\*") || s.EndsWith("/*");
            string src = Normalize(Path.GetFullPath(contentsOnly ? s[..^2] : s));
            if (contentsOnly && Directory.Exists(src))
            {
                if (PathEq(src, dest) || IsUnder(dest, src))
                    throw new FatalException($"コピー先がコピー元の中にあります: {dest}");
                Walk(plan, opt, src, dest, tolerance, threads);
            }
            else if (File.Exists(src))
            {
                string dst = destIsDir ? Path.Combine(dest, Path.GetFileName(src)) : dest;
                if (PathEq(src, dst)) throw new FatalException($"コピー元とコピー先が同じです: {src}");
                if (destIsDir && plan.Dirs.Count == 0 && !Directory.Exists(dest)) plan.Dirs.Add(new DirJob("", dest, 0));
                AddFile(plan, opt, new FileInfo(src), dst, tolerance);
            }
            else if (Directory.Exists(src))
            {
                string name = Path.GetFileName(src);
                if (string.IsNullOrEmpty(name)) name = src.TrimEnd('\\', ':') + "_drive";
                string dstRoot = Path.Combine(dest, name);
                if (PathEq(src, dstRoot) || IsUnder(dstRoot, src))
                    throw new FatalException($"コピー先がコピー元の中にあります: {dstRoot}");
                Walk(plan, opt, src, dstRoot, tolerance, threads);
            }
            else
            {
                plan.Errors.Add($"コピー元が見つかりません: {src}");
            }
        }
        return plan;
    }

    private enum DstState { None, Dir, File }

    /// <summary>1フォルダ分の列挙結果 (コピー元の中身と、対応するコピー先フォルダの中身)</summary>
    private sealed class DirScan
    {
        public List<FileSystemInfo>? Entries;
        public string? Error;
        /// <summary>コピー先フォルダの中身 (名前→情報)。コピー先フォルダがなければ空。</summary>
        public Dictionary<string, FileSystemInfo> Dest = EmptyDest;
        public List<string> Stale = [];
    }

    private static readonly Dictionary<string, FileSystemInfo> EmptyDest = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// コピー元フォルダと、対応するコピー先フォルダを1回ずつ列挙する。
    /// コピー先の既存ファイルの有無・サイズ・日時は列挙結果から判定し、ファイルごとの問い合わせをしない
    /// (再開・差分バックアップでコピー先に大量のファイルがある場合に特に効く)。
    /// </summary>
    private static DirScan Scan(string srcDir, string dstDir, DstState dstState)
    {
        var s = new DirScan();
        if (dstState == DstState.Dir)
        {
            try
            {
                var d = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in new DirectoryInfo(dstDir).EnumerateFileSystemInfos("*", EnumOpts))
                {
                    d[e.Name] = e;
                    // 強制終了などで残った前回の一時ファイルを回収対象にする
                    if (e is FileInfo && e.Name.StartsWith('.') && e.Name.EndsWith(".vcpart", StringComparison.OrdinalIgnoreCase))
                        s.Stale.Add(e.FullName);
                }
                s.Dest = d;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            s.Entries = new DirectoryInfo(srcDir).EnumerateFileSystemInfos("*", EnumOpts).ToList();
            s.Entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            s.Error = e.Message;
        }
        return s;
    }

    private static DstState StateOf(FileSystemInfo? e) =>
        e is DirectoryInfo ? DstState.Dir : e is FileInfo ? DstState.File : DstState.None;

    // シンボリックリンク/ジャンクションは辿らない (無限ループや意図しない範囲のコピーを防ぐ)。
    // OneDrive等のクラウドファイルもReparsePoint属性を持つが LinkTarget は null なので通常通りコピーする。
    private static bool IsLink(FileSystemInfo e) =>
        (e.Attributes & FileAttributes.ReparsePoint) != 0 && SafeLinkTarget(e) != null;

    /// <summary>
    /// SSD同士では、フォルダの列挙を複数スレッドで先に済ませておく (結果の並び順は1本で辿った場合と同じ)。
    /// HDDでは並列に列挙するとシークが増えるため使わない。
    /// </summary>
    private static Dictionary<string, DirScan> PreScan(string srcRoot, string dstRoot, DstState rootState, int threads)
    {
        var results = new System.Collections.Concurrent.ConcurrentDictionary<string, DirScan>(StringComparer.OrdinalIgnoreCase);
        var queue = new System.Collections.Concurrent.BlockingCollection<(string Src, string Dst, DstState State)>();
        int pending = 1;
        queue.Add((srcRoot, dstRoot, rootState));
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            foreach (var (src, dst, state) in queue.GetConsumingEnumerable())
            {
                try
                {
                    var s = Scan(src, dst, state);
                    results[src] = s;
                    if (s.Entries == null) continue;
                    foreach (var e in s.Entries)
                    {
                        if (e is not DirectoryInfo || IsLink(e)) continue;
                        var childState = StateOf(s.Dest.GetValueOrDefault(e.Name));
                        if (childState == DstState.File) continue;   // 競合 (組み立て時に報告)
                        Interlocked.Increment(ref pending);
                        queue.Add((e.FullName, Path.Combine(dst, e.Name), childState));
                    }
                }
                catch { }   // ここで取れなかったフォルダは、組み立て時に改めて列挙する
                finally
                {
                    if (Interlocked.Decrement(ref pending) == 0) queue.CompleteAdding();
                }
            }
        }) { IsBackground = true }).ToList();
        workers.ForEach(t => t.Start());
        workers.ForEach(t => t.Join());
        return new Dictionary<string, DirScan>(results, StringComparer.OrdinalIgnoreCase);
    }

    private static void Walk(Plan plan, Options opt, string srcRoot, string dstRoot, TimeSpan tolerance, int threads)
    {
        var rootState = File.Exists(dstRoot) ? DstState.File : Directory.Exists(dstRoot) ? DstState.Dir : DstState.None;
        var pre = threads > 1 && rootState != DstState.File ? PreScan(srcRoot, dstRoot, rootState, threads) : null;

        var stack = new Stack<(string Src, string Dst, int Depth, DstState State)>();
        stack.Push((srcRoot, dstRoot, 0, rootState));
        while (stack.Count > 0)
        {
            var (srcDir, dstDir, depth, state) = stack.Pop();
            if (state == DstState.File)
            {
                plan.Conflicts.Add($"{dstDir} (同名のファイルが存在するためフォルダを作成できません)");
                continue;
            }
            plan.Dirs.Add(new DirJob(srcDir, dstDir, depth));
            DirScan scan;
            if (pre != null) { if (!pre.Remove(srcDir, out scan!)) scan = Scan(srcDir, dstDir, state); }
            else scan = Scan(srcDir, dstDir, state);
            plan.StaleTemps.AddRange(scan.Stale);
            if (scan.Entries == null)
            {
                plan.Errors.Add($"{srcDir}: フォルダを読めません: {scan.Error}");
                continue;
            }
            var subdirs = new List<(string, string, int, DstState)>();
            foreach (var e in scan.Entries)
            {
                if (IsLink(e))
                {
                    plan.Warnings.Add($"{e.FullName}: シンボリックリンク/ジャンクションのためスキップ");
                    continue;
                }
                string dst = Path.Combine(dstDir, e.Name);
                var existing = scan.Dest.GetValueOrDefault(e.Name);
                if (e is DirectoryInfo) subdirs.Add((e.FullName, dst, depth + 1, StateOf(existing)));
                else AddFile(plan, opt, (FileInfo)e, dst, tolerance, existing, known: true);
            }
            for (int i = subdirs.Count - 1; i >= 0; i--) stack.Push(subdirs[i]);
        }
    }

    private static string? SafeLinkTarget(FileSystemInfo e)
    {
        try { return e.LinkTarget; } catch { return null; }
    }

    /// <param name="existing">コピー先の同名項目 (フォルダ列挙で取得済み)。known=false なら、ここで問い合わせる</param>
    private static void AddFile(Plan plan, Options opt, FileInfo src, string dst, TimeSpan tolerance,
                                FileSystemInfo? existing = null, bool known = false)
    {
        bool allowReplace = false;
        if (!known)
        {
            existing = Directory.Exists(dst) ? new DirectoryInfo(dst) : new FileInfo(dst) is { Exists: true } f ? f : null;
        }
        if (existing is DirectoryInfo)
        {
            plan.Conflicts.Add($"{dst} (同名のフォルダが存在します)");
            return;
        }
        if (existing is FileInfo d)
        {
            bool sameTime = (src.LastWriteTimeUtc - d.LastWriteTimeUtc).Duration() <= tolerance;
            if (d.Length == src.Length && sameTime)
            {
                plan.SkippedSame++;
                plan.SkippedSameBytes += src.Length;
                return;
            }
            // 以前は「コピー先の方が新しい」場合を「同一のためスキップ」に数えていたため、
            // 更新が反映されていないことに気づけなかった。理由と日時を添えて競合として報告する。
            string dates = $"コピー元 {Local(src.LastWriteTimeUtc)} {Size(src.Length)} / コピー先 {Local(d.LastWriteTimeUtc)} {Size(d.Length)}";
            switch (opt.Overwrite)
            {
                case OverwriteMode.Never:
                    plan.Conflicts.Add($"{dst} (内容が異なる既存ファイル。設定が「上書きしない」のためスキップ: {dates})");
                    return;
                case OverwriteMode.Newer when sameTime:
                    plan.Conflicts.Add($"{dst} (更新日時が同じでサイズが異なるため、どちらが新しいか判断できません: {dates})");
                    return;
                case OverwriteMode.Newer when src.LastWriteTimeUtc < d.LastWriteTimeUtc:
                    plan.Conflicts.Add($"{dst} (コピー先の方が新しいため上書きしません: {dates})");
                    return;
            }
            allowReplace = true;
            plan.Replacing++;
        }
        plan.Files.Add(new FileJob(src.FullName, dst, src.Length, allowReplace, Path.GetRelativePath(plan.DestRoot, dst)));
        plan.Bytes += src.Length;
    }

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("yyyy/MM/dd HH:mm:ss");
    private static string Size(long n) => $"({CopyEngine.Fmt(n)})";

    /// <summary>FAT/exFAT は更新日時の精度が粗いので2秒の誤差を許容する。</summary>
    private static TimeSpan TimeTolerance(string dest)
    {
        try
        {
            string? root = Native.GetVolumeRoot(dest);
            if (root != null && !root.StartsWith(@"\\"))
            {
                string fs = new DriveInfo(root).DriveFormat;
                if (fs is "NTFS" or "ReFS") return TimeSpan.Zero;
            }
        }
        catch { }
        return TimeSpan.FromSeconds(2);
    }

    private static string Normalize(string p)
    {
        string? root = Path.GetPathRoot(p);
        return root != null && p.Length > root.Length ? p.TrimEnd('\\', '/') : p;
    }

    private static bool PathEq(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsUnder(string child, string parent) =>
        Normalize(child).StartsWith(Normalize(parent).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
