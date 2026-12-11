using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VeriCopy;

/// <summary>接続方式 (STORAGE_BUS_TYPE の主なもの)</summary>
public enum BusKind { Unknown, Sata, Nvme, Usb, Sd, Sas, Raid, Virtual, Network, Other }

/// <summary>
/// ディスク情報。SeekPenalty: true=HDD, false=SSD, null=判定不能。
/// Removable: リムーバブルメディア (USBメモリ・SDカードなど)。WriteCache: デバイスの書き込みキャッシュが有効か (null=不明)。
/// </summary>
internal sealed record DiskInfo(string Root, int DiskNumber, bool? SeekPenalty, bool IsNetwork,
                                BusKind Bus = BusKind.Unknown, bool Removable = false, bool? WriteCache = null,
                                string Product = "", string FileSystem = "")
{
    /// <summary>USBメモリ・SDカード類 (フラッシュ媒体だが、小さいランダム書き込みと並列書き込みが極端に遅い)</summary>
    public bool IsFlashStick => !IsNetwork && (Bus == BusKind.Sd || (Removable && Bus == BusKind.Usb));

    /// <summary>機械式ディスク、または種別が分からないもの (安全側に倒してシークを避ける)</summary>
    public bool TreatAsRotational => !IsNetwork && !IsFlashStick && SeekPenalty != false;

    public bool IsExternal => Bus is BusKind.Usb or BusKind.Sd;

    /// <summary>FAT系 (exFAT/FAT32): ジャーナルがなく、メタデータ更新とリネームが遅い</summary>
    public bool IsFat => FileSystem.Contains("FAT", StringComparison.OrdinalIgnoreCase);

    public string Kind => IsNetwork ? "ネットワーク"
        : IsFlashStick ? (Bus == BusKind.Sd ? "SDカード" : "USBメモリ")
        : SeekPenalty switch { true => "HDD", false => "SSD", null => "種別不明" };

    public string Describe()
    {
        if (IsNetwork) return $"{Root} (ネットワーク)";
        string disk = DiskNumber >= 0 ? $"Disk {DiskNumber}" : "Disk ?";
        string bus = IsFlashStick ? "" : Bus switch
        {
            BusKind.Usb => "USB ", BusKind.Nvme => "NVMe ", BusKind.Sata => "SATA ",
            _ => "",
        };
        string fs = FileSystem is "" or "NTFS" ? "" : $", {FileSystem}";
        string wc = WriteCache == false ? ", 書き込みキャッシュ無効" : "";
        return $"{Root} ({disk}, {bus}{Kind}{fs}{wc})";
    }
}

/// <summary>クラウド同期フォルダの情報 (同期アプリ名と状態)</summary>
public sealed record CloudInfo(string Provider, uint Status)
{
    /// <summary>同期アプリが動いていない・接続が切れている (クラウド上の最新版が反映されていない可能性がある)</summary>
    public bool Offline => Status is 0 or 0x40 or 0xFFFFFFFE or 0xFFFFFFFF;
    /// <summary>同期中 (ダウンロード・アップロードが終わっていない可能性がある)</summary>
    public bool Syncing => Status is >= 0x2 and <= 0x20;
    public string ProviderName => Provider.Split(' ')[0] is { Length: > 0 } n ? n : "同期アプリ";
}

/// <summary>GUI 向けの公開ヘルパー。</summary>
public static class DiskQuery
{
    public static string Describe(string path) => Native.QueryDisk(path).Describe();
    public static long? FreeSpace(string path) => Native.GetFreeSpace(path);

    /// <summary>診断用: すべてのドライブの判定結果</summary>
    public static IEnumerable<string> DescribeAll()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType is DriveType.CDRom or DriveType.NoRootDirectory) continue;
            var i = Native.QueryDisk(d.Name);
            yield return $"{i.Describe(),-56} {i.Product}  [bus={i.Bus}, removable={i.Removable}, seekPenalty={i.SeekPenalty?.ToString() ?? "?"}, writeCache={i.WriteCache?.ToString() ?? "?"}]";
        }
    }
}

internal static unsafe partial class Native
{
    private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
    private const int StorageDeviceProperty = 0, StorageDeviceWriteCacheProperty = 4, StorageDeviceSeekPenaltyProperty = 7;
    private const int FileAllocationInfo = 5, FileEndOfFileInfo = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_NUMBER { public uint DeviceType, DeviceNumber, PartitionNumber; }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_PROPERTY_QUERY { public int PropertyId; public int QueryType; public byte AdditionalParameters; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_SEEK_PENALTY_DESCRIPTOR { public uint Version, Size; public byte IncursSeekPenalty; }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_DEVICE_DESCRIPTOR
    {
        public uint Version, Size;
        public byte DeviceType, DeviceTypeModifier, RemovableMedia, CommandQueueing;
        public uint VendorIdOffset, ProductIdOffset, ProductRevisionOffset, SerialNumberOffset;
        public int BusType;
        public uint RawPropertiesLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STORAGE_WRITE_CACHE_PROPERTY
    {
        public uint Version, Size;
        public int WriteCacheType, WriteCacheEnabled, WriteCacheChangeable, WriteThroughSupported;
        public byte FlushCacheSupported, UserDefinedPowerProtection, NVCacheEnabled;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, char* name, uint nameLen, uint* serial, uint* maxComp, uint* flags, char* fs, uint fsLen);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint sa, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle h, uint code, void* inBuf, uint inSize, void* outBuf, uint outSize, uint* returned, nint overlapped);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumePathName(string fileName, char* buf, uint len);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeNameForVolumeMountPoint(string mountPoint, char* buf, uint len);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string dir, out ulong freeAvail, out ulong total, out ulong totalFree);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle h, int cls, void* info, uint size);

    [LibraryImport("kernel32.dll", EntryPoint = "FlushFileBuffers", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlushFileBuffersNative(SafeFileHandle h);

    private static IOException LastError(string what)
    {
        int err = Marshal.GetLastPInvokeError();
        return new IOException($"{what}: {new Win32Exception(err).Message}", unchecked((int)0x80070000 | err));
    }

    /// <summary>OSキャッシュとディスク内部の書き込みキャッシュを媒体まで書き出す。</summary>
    public static void Flush(SafeFileHandle h)
    {
        if (!FlushFileBuffersNative(h)) throw LastError("FlushFileBuffers");
    }

    public static void SetEndOfFile(SafeFileHandle h, long size)
    {
        long v = size;
        if (!SetFileInformationByHandle(h, FileEndOfFileInfo, &v, sizeof(long))) throw LastError("ファイルサイズの確定");
    }

    /// <summary>事前に領域を確保して断片化を防ぐ (失敗しても続行可)。</summary>
    public static bool TryPreallocate(SafeFileHandle h, long size)
    {
        long v = size;
        return SetFileInformationByHandle(h, FileAllocationInfo, &v, sizeof(long));
    }

    public static long? GetFreeSpace(string path)
    {
        string? p = Path.GetFullPath(path);
        while (p != null && !Directory.Exists(p)) p = Path.GetDirectoryName(p);
        if (p == null) return null;
        return GetDiskFreeSpaceEx(p, out ulong free, out _, out _) ? (long)free : null;
    }

    public static string? GetVolumeRoot(string path)
    {
        char* buf = stackalloc char[1024];
        return GetVolumePathName(Path.GetFullPath(path), buf, 1024) ? new string(buf) : null;
    }

    public static DiskInfo QueryDisk(string path)
    {
        string? root = GetVolumeRoot(path);
        if (root == null) return new DiskInfo(path, -1, null, false);
        if (root.StartsWith(@"\\", StringComparison.Ordinal) && !root.StartsWith(@"\\?\", StringComparison.Ordinal))
            return new DiskInfo(root, -1, null, true);

        char* vbuf = stackalloc char[128];
        string dev = GetVolumeNameForVolumeMountPoint(root, vbuf, 128)
            ? new string(vbuf).TrimEnd('\\')
            : @"\\.\" + root.TrimEnd('\\');

        using var vol = CreateFile(dev, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
        if (vol.IsInvalid) return new DiskInfo(root, -1, null, false, FileSystem: GetFileSystem(root));

        uint ret;
        int disk = -1;
        STORAGE_DEVICE_NUMBER sdn;
        if (DeviceIoControl(vol, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, &sdn, (uint)sizeof(STORAGE_DEVICE_NUMBER), &ret, 0))
            disk = (int)sdn.DeviceNumber;
        else
        {
            // ダイナミックディスク・記憶域スペース等: ボリュームが載っている物理ディスクをエクステントから求める
            const int ExtLen = 8 + 24 * 16;
            byte* eb = stackalloc byte[ExtLen];
            if (DeviceIoControl(vol, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, eb, ExtLen, &ret, 0) && *(uint*)eb > 0)
                disk = (int)*(uint*)(eb + 8);
        }

        // 物性 (HDD/SSD・接続方式) は物理ディスクに問い合わせる (ダイナミックボリュームは直接答えないため)
        using var phys = disk >= 0 ? CreateFile($@"\\.\PhysicalDrive{disk}", 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0) : null;
        var h = phys is { IsInvalid: false } ? phys : vol;

        bool? seek = null;
        var q = new STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceSeekPenaltyProperty, QueryType = 0 };
        DEVICE_SEEK_PENALTY_DESCRIPTOR d;
        if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, &q, (uint)sizeof(STORAGE_PROPERTY_QUERY), &d, (uint)sizeof(DEVICE_SEEK_PENALTY_DESCRIPTOR), &ret, 0))
            seek = d.IncursSeekPenalty != 0;

        // 接続方式・リムーバブル・製品名
        var bus = BusKind.Unknown;
        bool removable = false;
        string product = "";
        const int DescLen = 1024;
        byte* db = stackalloc byte[DescLen];
        q = new STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty, QueryType = 0 };
        if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, &q, (uint)sizeof(STORAGE_PROPERTY_QUERY), db, DescLen, &ret, 0)
            && ret >= sizeof(STORAGE_DEVICE_DESCRIPTOR))
        {
            var sd = (STORAGE_DEVICE_DESCRIPTOR*)db;
            uint got = ret;
            removable = sd->RemovableMedia != 0;
            bus = sd->BusType switch
            {
                7 => BusKind.Usb, 11 => BusKind.Sata, 3 => BusKind.Sata /*ATA*/, 17 => BusKind.Nvme,
                12 => BusKind.Sd, 13 => BusKind.Sd /*MMC*/, 10 => BusKind.Sas, 8 => BusKind.Raid, 1 => BusKind.Sas /*SCSI*/,
                14 or 15 => BusKind.Virtual, 9 => BusKind.Network /*iSCSI*/, 0 => BusKind.Unknown, _ => BusKind.Other,
            };
            uint vo = sd->VendorIdOffset, po = sd->ProductIdOffset;
            string v = vo > 0 && vo < got ? new string((sbyte*)db + vo).Trim() : "";
            string pr = po > 0 && po < got ? new string((sbyte*)db + po).Trim() : "";
            product = $"{v} {pr}".Trim();
        }

        // 書き込みキャッシュ (USBメモリは「クイック削除」設定で無効のことが多い)
        bool? wc = null;
        q = new STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceWriteCacheProperty, QueryType = 0 };
        STORAGE_WRITE_CACHE_PROPERTY w;
        if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, &q, (uint)sizeof(STORAGE_PROPERTY_QUERY), &w, (uint)sizeof(STORAGE_WRITE_CACHE_PROPERTY), &ret, 0)
            && ret >= 16)
            wc = w.WriteCacheEnabled switch { 1 => false, 2 => true, _ => null };

        return new DiskInfo(root, disk, seek, false, bus, removable, wc, product, GetFileSystem(root));
    }

    public static string GetFileSystem(string root)
    {
        char* fs = stackalloc char[64];
        return GetVolumeInformation(root, null, 0, null, null, null, fs, 64) ? new string(fs) : "";
    }

    // ---------------------------------------------------------------- 代替データストリーム (ADS)

    private const uint FILE_NAMED_STREAMS = 0x00040000;
    private const int FileStreamInfo = 7;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle h, int cls, void* buf, uint size);

    /// <summary>ボリュームが名前付きストリームを保存できるか (NTFS/ReFS: はい、exFAT/FAT: いいえ)</summary>
    public static bool SupportsNamedStreams(string path)
    {
        string? root = GetVolumeRoot(path);
        if (root == null) return false;
        uint flags;
        return GetVolumeInformation(root, null, 0, null, null, &flags, null, 0) && (flags & FILE_NAMED_STREAMS) != 0;
    }

    /// <summary>
    /// 開いているファイルの名前付きストリーム (":Zone.Identifier:$DATA" など) を返す。既定のデータストリームだけなら null。
    /// FILE_STREAM_INFO はファイルのレコードから返るので追加のディスクアクセスはほぼない。
    /// </summary>
    public static string[]? GetNamedStreams(SafeFileHandle h)
    {
        const int Len = 4096;
        byte* buf = stackalloc byte[Len];
        if (!GetFileInformationByHandleEx(h, FileStreamInfo, buf, Len))
        {
            int err = Marshal.GetLastPInvokeError();
            if (err != 234 /*ERROR_MORE_DATA*/) return null;   // FAT系などストリーム非対応
            return GetNamedStreamsLarge(h);
        }
        return ParseStreams(buf);
    }

    private static string[]? GetNamedStreamsLarge(SafeFileHandle h)
    {
        for (int len = 64 * 1024; len <= 4 * 1024 * 1024; len *= 4)
        {
            var arr = new byte[len];
            fixed (byte* p = arr)
            {
                if (GetFileInformationByHandleEx(h, FileStreamInfo, p, (uint)len)) return ParseStreams(p);
                if (Marshal.GetLastPInvokeError() != 234) return null;
            }
        }
        return null;
    }

    // FILE_STREAM_INFO: NextEntryOffset(4) StreamNameLength(4) StreamSize(8) StreamAllocationSize(8) StreamName(WCHAR[])
    private static string[]? ParseStreams(byte* p)
    {
        List<string>? list = null;
        while (true)
        {
            uint next = *(uint*)p, nameLen = *(uint*)(p + 4);
            var name = new string((char*)(p + 24), 0, (int)(nameLen / 2));
            if (name.Length > 0 && !name.Equals("::$DATA", StringComparison.OrdinalIgnoreCase))
                (list ??= new()).Add(name);
            if (next == 0) break;
            p += next;
        }
        return list?.ToArray();
    }

    // ---------------------------------------------------------------- クラウド同期フォルダ (Nextcloud / iCloud / OneDrive など)

    [LibraryImport("cldapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CfGetSyncRootInfoByPath(string path, int infoClass, void* buf, uint len, uint* ret);

    /// <summary>
    /// path がクラウド同期フォルダ (Windows のクラウドファイル API を使う同期アプリの管理下) にあれば、その情報を返す。
    /// ProviderStatus: 0=未接続 (同期アプリが動いていない), 1=待機中, 2〜0x20=同期中, 0x40=接続切れ, 0xFFFFFFFE/0xFFFFFFFF=終了/エラー
    /// </summary>
    public static CloudInfo? GetCloudInfo(string path)
    {
        try
        {
            string? p = Path.GetFullPath(path);
            while (p != null && !Directory.Exists(p) && !File.Exists(p)) p = Path.GetDirectoryName(p);
            if (p == null) return null;
            const int Len = 4096;
            byte* b = stackalloc byte[Len];
            uint ret;
            // CF_SYNC_ROOT_INFO_STANDARD: FileId(8) Hydration(4) Population(4) InSync(4) HardLink(4) ProviderStatus(4) ProviderName(WCHAR[256]) ...
            if (CfGetSyncRootInfoByPath(p, 1, b, Len, &ret) != 0) return null;
            uint status = *(uint*)(b + 24);
            string name = new string((char*)(b + 28), 0, 256).Split('\0')[0];
            return new CloudInfo(name, status);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException or ArgumentException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- ごみ箱・ハードリンク

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newName, string existing, nint sa);

    public static bool TryCreateHardLink(string newName, string existing) => CreateHardLink(newName, existing, 0);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public nint hNameMappings;
        public string? lpszProgressTitle;
    }

#pragma warning disable SYSLIB1054 // 文字列を含む構造体のため DllImport を使う
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW op);
#pragma warning restore SYSLIB1054

    /// <summary>
    /// ファイルをごみ箱へ移す。ごみ箱のないドライブ (USBメモリ・ネットワーク) では完全に削除されてしまうため、
    /// 呼び出し側で <see cref="HasRecycleBin"/> を確認してから使う。
    /// </summary>
    public static bool MoveToRecycleBin(string path)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path) + "\0",   // 二重 NUL 終端 (マーシャラーが1つ足す)
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        return SHFileOperationW(ref op) == 0 && op.fAnyOperationsAborted == 0 && !File.Exists(path);
    }

    /// <summary>ごみ箱が使えるドライブか (ローカルの固定ディスク。USB HDD も含む)</summary>
    public static bool HasRecycleBin(string path)
    {
        try
        {
            string? root = GetVolumeRoot(path);
            if (root == null || root.StartsWith(@"\\")) return false;
            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- スリープ抑止

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);

    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x00000001;

    /// <summary>
    /// コピー中にPCが自動スリープしないようにする (画面は消えてよい。ユーザーが明示的に選んだスリープは妨げない)。
    /// Dispose で元に戻す。
    /// SetThreadExecutionState はスレッド単位なので、専用スレッドで保持する。
    /// </summary>
    public static IDisposable KeepAwake()
    {
        var done = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
            done.Wait();
            SetThreadExecutionState(ES_CONTINUOUS);
        }) { IsBackground = true, Name = "KeepAwake" };
        t.Start();
        return new Releaser(() => { done.Set(); t.Join(1000); done.Dispose(); });
    }

    private sealed class Releaser(Action a) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) a(); }
    }
}
