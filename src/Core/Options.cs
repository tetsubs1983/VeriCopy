using System.Globalization;

namespace VeriCopy;

public enum OverwriteMode { Never, Newer, Always }

public sealed class Options
{
    public List<string> Sources { get; } = new();
    public string Dest { get; set; } = "";
    public bool Verify { get; set; } = true;
    public bool Flush { get; set; } = true;
    public bool DryRun { get; set; }
    public bool Quiet { get; set; }
    public bool ShowHelp { get; set; }
    /// <summary>
    /// 内容が異なる既存ファイルの扱い。既定は Newer (コピー元の方が新しければ上書き。古い方はごみ箱へ)。
    /// Never だと、クラウド同期フォルダなどで更新された最新版がコピーされないため。
    /// </summary>
    public OverwriteMode Overwrite { get; set; } = OverwriteMode.Newer;
    /// <summary>上書きで置き換える古いファイルをごみ箱へ移す (ごみ箱のあるドライブで、クラウド同期フォルダ以外)</summary>
    public bool RecycleReplaced { get; set; } = true;
    /// <summary>同期アプリが動いていないクラウド同期フォルダからでもコピーする</summary>
    public bool AllowOfflineCloud { get; set; }
    public long RamBytes { get; set; } = 1L << 30;
    public int ChunkBytes { get; set; } = 8 << 20;
    public int? Threads { get; set; }
    public int QueueDepth { get; set; } = 4;
    public int Retries { get; set; } = 3;
    /// <summary>接続先の種類 (USBメモリ等) に合わせて I/O サイズ・同時I/O数を自動調整する</summary>
    public bool AutoTune { get; set; } = true;
    /// <summary>代替データストリーム (「インターネットから取得」の印 Zone.Identifier など) もコピーする</summary>
    public bool CopyStreams { get; set; } = true;
    public string? LogPath { get; set; }
    public string? ManifestPath { get; set; }
    /// <summary>--check: コピーせず、ハッシュ一覧 (manifest) と照合する</summary>
    public string? CheckManifest { get; set; }

    public static Options Parse(string[] args)
    {
        var o = new Options();
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (!a.StartsWith('-') || a == "-")
            {
                positional.Add(a);
                continue;
            }
            string name = a, val = "";
            int eq = a.IndexOf('=');
            if (eq > 0) { name = a[..eq]; val = a[(eq + 1)..]; }
            string Next()
            {
                if (eq > 0) return val;
                if (i + 1 >= args.Length) throw new ArgumentException($"{name} に値が必要です");
                return args[++i];
            }
            switch (name)
            {
                case "-h": case "--help": case "/?": o.ShowHelp = true; break;
                case "-q": case "--quiet": o.Quiet = true; break;
                case "--no-verify": o.Verify = false; break;
                case "--no-flush": o.Flush = false; break;
                case "--dry-run": o.DryRun = true; break;
                case "--no-auto-tune": o.AutoTune = false; break;
                case "--no-streams": o.CopyStreams = false; break;
                case "--no-recycle": o.RecycleReplaced = false; break;
                case "--allow-offline-cloud": o.AllowOfflineCloud = true; break;
                case "--check": o.CheckManifest = Next(); break;
                case "--overwrite":
                    o.Overwrite = Next().ToLowerInvariant() switch
                    {
                        "never" => OverwriteMode.Never,
                        "newer" => OverwriteMode.Newer,
                        "always" => OverwriteMode.Always,
                        var v => throw new ArgumentException($"--overwrite の値が不正です: {v} (never/newer/always)"),
                    };
                    break;
                case "--ram": o.RamBytes = ParseSize(Next()); break;
                case "--chunk": o.ChunkBytes = checked((int)ParseSize(Next())); break;
                case "--threads": o.Threads = ParseInt(Next(), 1, 256, name); break;
                case "--queue": o.QueueDepth = ParseInt(Next(), 1, 64, name); break;
                case "--retry": o.Retries = ParseInt(Next(), 0, 100, name); break;
                case "--log": o.LogPath = Next(); break;
                case "--manifest": o.ManifestPath = Next(); break;
                default: throw new ArgumentException($"不明なオプション: {a}");
            }
        }
        if (o.ShowHelp) return o;
        if (o.CheckManifest != null)
        {
            // vcopy --check <一覧> [<フォルダ>]  (フォルダ省略時は一覧ファイルのあるフォルダ)
            if (positional.Count > 1) throw new ArgumentException("--check では照合するフォルダを1つだけ指定してください");
            o.Dest = positional.Count == 1 ? positional[0]
                : Path.GetDirectoryName(Path.GetFullPath(o.CheckManifest)) ?? ".";
            return o;
        }
        if (positional.Count < 2) throw new ArgumentException("コピー元とコピー先を指定してください");
        o.Dest = positional[^1];
        o.Sources.AddRange(positional.Take(positional.Count - 1));

        if (o.ChunkBytes < 64 * 1024 || o.ChunkBytes > 256 << 20 || o.ChunkBytes % AlignedBuffer.Alignment != 0)
            throw new ArgumentException("--chunk は 64K〜256M の 4K の倍数で指定してください");
        if (o.RamBytes < (long)o.ChunkBytes * 4)
            throw new ArgumentException("--ram は --chunk の4倍以上にしてください");
        return o;
    }

    private static int ParseInt(string s, int min, int max, string name)
    {
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < min || v > max)
            throw new ArgumentException($"{name} は {min}〜{max} で指定してください");
        return v;
    }

    public static long ParseSize(string s)
    {
        s = s.Trim().ToUpperInvariant();
        if (s.EndsWith("IB")) s = s[..^2];
        else if (s.EndsWith('B')) s = s[..^1];
        long mul = 1;
        if (s.Length > 0)
        {
            switch (s[^1])
            {
                case 'K': mul = 1L << 10; s = s[..^1]; break;
                case 'M': mul = 1L << 20; s = s[..^1]; break;
                case 'G': mul = 1L << 30; s = s[..^1]; break;
                case 'T': mul = 1L << 40; s = s[..^1]; break;
            }
        }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v <= 0)
            throw new ArgumentException($"サイズの指定が不正です: {s}");
        return (long)(v * mul);
    }

    public static void PrintUsage()
    {
        Console.WriteLine("""
VeriCopy (vcopy) - 検証付き高速コピー

使い方:
  vcopy <コピー元>... <コピー先> [オプション]

  エクスプローラーと同じく、コピー元はコピー先フォルダの「中に」コピーされます。
    vcopy D:\Photos E:\Backup      → E:\Backup\Photos\...
    vcopy D:\Photos\* E:\Backup    → E:\Backup\... (フォルダの中身だけ)
    vcopy D:\a.iso E:\b.iso        → ファイル名を指定してコピー
  サイズと更新日時が同じファイルは常にスキップするため、中断後の再実行で続きから再開できます。

オプション:
  --overwrite <mode>  内容が異なる既存ファイルの扱い:
                        newer (既定) コピー元の方が新しければ上書き。コピー先の方が新しければ競合として報告
                        never        上書きしない / always 常に上書き
                      上書きで置き換えた古いファイルはごみ箱へ移します (USBメモリ・ネットワーク・クラウド同期フォルダを除く)
  --no-recycle        上書き時に古いファイルをごみ箱へ移さない
  --allow-offline-cloud  同期アプリが動いていないクラウド同期フォルダ (Nextcloud・iCloud 等) からでもコピーする
  --no-verify         書き込み後の読み戻し検証を省略 (速いが安全性は下がる)
  --no-flush          ファイルごとの媒体への書き出し (FlushFileBuffers) を省略
  --ram <size>        I/Oバッファに使う物理メモリ量 (既定 1G)。例: 4G, 512M
  --chunk <size>      1回あたりのI/Oサイズ (既定 8M)
  --threads <n>       小さいファイルの並列書き込み数 (既定: 自動。SSD=CPU数(最大16), HDD/USB=8)
  --queue <n>         大きいファイルの同時I/O数 (既定 4)
  --no-auto-tune      USBメモリ・SDカード向けの I/O サイズ・同時I/O数の自動調整をしない
  --retry <n>         一時的なエラー時の再試行回数 (既定 3)
  --no-streams        代替データストリーム (「インターネットから取得」の印など) をコピーしない
  --manifest <file>   コピーしたファイルの xxh128 ハッシュ一覧を書き出す
  --log <file>        結果とエラーをログファイルに追記
  --dry-run           コピーせず、何が行われるかだけ表示
  -q, --quiet         進捗を表示しない
  -h, --help          このヘルプ

あとから検証 (コピーはしない):
  vcopy --check <一覧ファイル> [<フォルダ>]
    --manifest で書き出した一覧と、フォルダ内のファイルをディスクから読み直して照合します。
    バックアップが後から壊れていないか (ビット腐敗・不良セクタ) の確認に使えます。
    フォルダを省略すると一覧ファイルのあるフォルダを照合します。

終了コード: 0=成功, 1=一部失敗/競合あり, 2=引数・致命的エラー, 3=中断
""");
    }
}
