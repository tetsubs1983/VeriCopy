using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VeriCopy.Gui;

/// <summary>ユーザー設定。%APPDATA%\VeriCopy\settings.json に保存する。</summary>
public sealed class AppSettings
{
    // パフォーマンス
    public int RamMB { get; set; } = 1024;
    public int ChunkMB { get; set; } = 8;
    public bool ThreadsAuto { get; set; } = true;
    public int Threads { get; set; } = 8;
    public int QueueDepth { get; set; } = 4;
    /// <summary>ドライブの種類・状態に合わせた自動調整 (USBメモリ向け I/O、HDD の読み方の実測選択)</summary>
    public bool AutoTune { get; set; } = true;

    // 安全性
    public bool Verify { get; set; } = true;
    public bool Flush { get; set; } = true;
    public int Retries { get; set; } = 3;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public OverwriteMode Overwrite { get; set; } = OverwriteMode.Newer;

    /// <summary>設定ファイルの形式の版 (古い既定値を移行するため)</summary>
    public int SettingsVersion { get; set; } = CurrentVersion;
    private const int CurrentVersion = 2;

    // 動作
    public bool WriteLog { get; set; } = true;
    public string LogDir { get; set; } = DefaultLogDir;
    public bool OpenDestWhenDone { get; set; }
    public bool PlaySoundWhenDone { get; set; } = true;
    public bool AutoStartOnPaste { get; set; } = true;

    public List<string> RecentDestinations { get; set; } = new();

    [JsonIgnore] public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VeriCopy");
    [JsonIgnore] public static string FilePath => Path.Combine(Dir, "settings.json");
    [JsonIgnore] public static string DefaultLogDir => Path.Combine(Dir, "logs");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var s = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new AppSettings();
                // v0.4 以前の既定値「上書きしない」では、クラウド同期フォルダ等で更新された最新版がコピーされなかった。
                // 古い形式の設定は一度だけ「コピー元が新しければ上書き」(古い版はごみ箱へ) に移行する。
                if (!json.Contains("\"SettingsVersion\"", StringComparison.Ordinal) || s.SettingsVersion < 2)
                {
                    if (s.Overwrite == OverwriteMode.Never) s.Overwrite = OverwriteMode.Newer;
                    s.SettingsVersion = CurrentVersion;
                    try { s.Save(); } catch { }
                }
                return s;
            }
        }
        catch { /* 壊れた設定は既定値で起動 */ }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, Json), Json)!;

    public void AddRecent(string dest)
    {
        RecentDestinations.RemoveAll(d => string.Equals(d, dest, StringComparison.OrdinalIgnoreCase));
        RecentDestinations.Insert(0, dest);
        if (RecentDestinations.Count > 10) RecentDestinations.RemoveRange(10, RecentDestinations.Count - 10);
    }

    public Options ToOptions(IEnumerable<string> sources, string dest, bool? verifyOverride = null, OverwriteMode? overwriteOverride = null,
                             bool allowOfflineCloud = false)
    {
        var o = new Options
        {
            AllowOfflineCloud = allowOfflineCloud,
            Dest = dest,
            Verify = verifyOverride ?? Verify,
            Flush = Flush,
            Overwrite = overwriteOverride ?? Overwrite,
            RamBytes = Math.Max((long)RamMB << 20, (long)ChunkMB * 4 << 20),
            ChunkBytes = ChunkMB << 20,
            Threads = ThreadsAuto ? null : Threads,
            QueueDepth = QueueDepth,
            AutoTune = AutoTune,
            Retries = Retries,
            Quiet = true,
            LogPath = WriteLog ? Path.Combine(string.IsNullOrWhiteSpace(LogDir) ? DefaultLogDir : LogDir, $"vcopy-{DateTime.Now:yyyyMMdd}.log") : null,
        };
        o.Sources.AddRange(sources);
        return o;
    }
}
