using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace VeriCopy.Gui;

/// <summary>
/// 「Windows の標準コピーを VeriCopy にする」の登録 (HKEY_CURRENT_USER の Run。管理者権限不要)。
/// 有効な間は DefaultCopyAgent がサインイン時から常駐する。状態はレジストリだけで持つ。
/// </summary>
public static class DefaultCopy
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "VeriCopyDefaultCopy";   // installer\VeriCopy.iss でも参照

    private static string? Registered()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) as string;
    }

    private static bool PointsHere(string s) => s.Contains($"\"{Environment.ProcessPath}\"", StringComparison.OrdinalIgnoreCase);

    public static bool IsEnabled() => Registered() is { } s && PointsHere(s);

    /// <summary>別の場所の VeriCopy が登録されていれば、その exe のパス。</summary>
    public static string? EnabledElsewhere() => Registered() is { } s && !PointsHere(s) ? s.Split('"') is { Length: > 1 } p ? p[1] : s : null;

    public static void Enable()
    {
        DefaultCopyAgent.Stop();   // 古い版・別の場所の常駐と入れ替える
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            k.SetValue(RunValue, $"\"{Environment.ProcessPath}\" --agent");
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--agent") { UseShellExecute = true })?.Dispose();
    }

    public static void Disable()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true))
            k?.DeleteValue(RunValue, throwOnMissingValue: false);
        DefaultCopyAgent.Stop();
    }
}

/// <summary>
/// 常駐部分。エクスプローラーのファイル一覧 (またはデスクトップ) にフォーカスがあり、クリップボードにファイルがあるときの
/// Ctrl+V だけを横取りし、VeriCopy で貼り付ける。エクスプローラーには DLL を読み込ませない。
/// VeriCopy が扱わない場合 (切り取り、同じフォルダでの複製、書き込めない場所、特殊フォルダ) は Windows の貼り付けに任せる。
/// </summary>
#nullable disable warnings   // COM の遅延バインディング
public static class DefaultCopyAgent
{
    private const string MutexName = @"Local\VeriCopy.Agent", StopName = @"Local\VeriCopy.Agent.Stop";

    private static readonly BlockingCollection<(nint Root, nint Focus)> Requests = new();
    private static HookProc? _proc;   // GC に回収されないよう保持
    private static bool _swallowing;

    public static void Stop()
    {
        if (!EventWaitHandle.TryOpenExisting(StopName, out var ev)) return;
        using (ev) ev.Set();
        for (int i = 0; i < 60; i++)   // 最大3秒
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return;
            m.Dispose();
            Thread.Sleep(50);
        }
    }

    public static int Run()
    {
        using var mutex = new Mutex(false, MutexName, out bool created);
        if (!created) return 0;
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopName);

        var worker = new Thread(Work) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        // キーのフックは専用スレッドに置き、クリップボードやフォルダの確認で入力全体を待たせない
        nint hook = 0;
        using var ready = new ManualResetEventSlim();
        new Thread(() =>
        {
            _proc = OnKey;
            foreach (var m in typeof(DefaultCopyAgent).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic))
                if (m.Name is nameof(OnKey) or nameof(IsFileView) or nameof(ClassOf)) RuntimeHelpers.PrepareMethod(m.MethodHandle);
            hook = SetWindowsHookExW(13 /* WH_KEYBOARD_LL */, _proc, GetModuleHandleW(null), 0);
            ready.Set();
            while (hook != 0 && GetMessageW(out _, 0, 0, 0) > 0) { }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
        ready.Wait();
        if (hook == 0) return 1;
        stop.WaitOne();
        UnhookWindowsHookEx(hook);
        return 0;
    }

    // ---------------------------------------------------------------- キーの横取り

    private static nint OnKey(int code, nint wParam, ref KBDLLHOOKSTRUCT k)
    {
        const uint VK_V = 0x56;
        if (code == 0 && k.vkCode == VK_V)
        {
            bool down = wParam is 0x100 or 0x104;
            if (!down) _swallowing = false;
            else if (_swallowing) return 1;   // 押しっぱなしの連続入力
            else if (Down(0x11) && !Down(0x10) && !Down(0x12) && !Down(0x5B) && !Down(0x5C)   // Ctrl のみ
                     && IsClipboardFormatAvailable(15 /* CF_HDROP */) && IsFileView(out nint root, out nint focus))
            {
                _swallowing = true;
                Requests.Add((root, focus));
                return 1;
            }
        }
        return CallNextHookEx(0, code, wParam, ref k);
    }

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>前面がエクスプローラーかデスクトップで、ファイル一覧にフォーカスがあるか (名前の変更中・アドレスバー・検索欄・ツリーは対象外)。</summary>
    private static bool IsFileView(out nint root, out nint focus)
    {
        focus = 0;
        root = GetForegroundWindow();
        if (root == 0 || ClassOf(root) is not ("CabinetWClass" or "Progman" or "WorkerW")) return false;
        var g = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(GetWindowThreadProcessId(root, out _), ref g) || g.hwndFocus == 0) return false;
        focus = g.hwndFocus;
        string c = ClassOf(focus);
        return c == "SHELLDLL_DefView" || c is "DirectUIHWND" or "SysListView32" && ClassOf(GetParent(focus)) == "SHELLDLL_DefView";
    }

    private static string ClassOf(nint h)
    {
        var buf = new char[64];
        return new string(buf, 0, GetClassNameW(h, buf, buf.Length));
    }

    // ---------------------------------------------------------------- 貼り付け

    private static void Work()
    {
        foreach (var (root, focus) in Requests.GetConsumingEnumerable())
        {
            bool handled = false;
            try
            {
                var files = ReadCopiedFiles();
                string? dest = files == null ? null : FolderOf(root, focus);
                if (files != null && dest != null && CanHandle(files, dest))
                {
                    Launch(files, dest);
                    handled = true;
                }
                Log($"files={files?.Count} dest={dest} handled={handled}");
            }
            catch (Exception e) { Log(e.ToString()); /* 判断できないときは Windows に任せる */ }
            if (!handled) PasteWithWindows(focus);
        }
    }

    /// <summary>「コピー」されたファイルの一覧。「切り取り」や読み取れない場合は null。</summary>
    private static List<string>? ReadCopiedFiles()
    {
        for (int i = 0; !OpenClipboard(0); i++)
        {
            if (i == 10) return null;
            Thread.Sleep(20);
        }
        try
        {
            nint effect = GetClipboardData(RegisterClipboardFormatW("Preferred DropEffect"));
            if (effect != 0)
            {
                nint p = GlobalLock(effect);
                if (p == 0) return null;
                int v = Marshal.ReadInt32(p);
                GlobalUnlock(effect);
                if ((v & 1 /* DROPEFFECT_COPY */) == 0) return null;
            }
            nint drop = GetClipboardData(15);
            if (drop == 0) return null;
            var list = new List<string>();
            uint n = DragQueryFileW(drop, uint.MaxValue, null, 0);
            for (uint i = 0; i < n; i++)
            {
                var buf = new char[DragQueryFileW(drop, i, null, 0) + 1];
                list.Add(new string(buf, 0, (int)DragQueryFileW(drop, i, buf, (uint)buf.Length)));
            }
            return list.Count > 0 ? list : null;
        }
        finally { CloseClipboard(); }
    }

    /// <summary>フォーカスのあるファイル一覧 (Windows 11 ではタブごとに別) が表示しているフォルダ。</summary>
    private static string? FolderOf(nint root, nint focus)
    {
        if (ClassOf(root) != "CabinetWClass") return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        dynamic windows = shell.Windows();
        for (int i = 0, n = windows.Count; i < n; i++)
        {
            try
            {
                dynamic w = windows.Item(i);
                if (w == null || (nint)(long)w.HWND != root) continue;
                Guid service = new("4C96BE40-915C-11CF-99D3-00AA004AE837"), iid = typeof(IShellBrowser).GUID;   // SID_STopLevelBrowser
                ((IServiceProvider)(object)w).QueryService(ref service, ref iid, out object browser);
                ((IShellBrowser)browser).GetWindow(out nint tab);
                if (tab == focus || IsChild(tab, focus)) found.Add((string)w.Document.Folder.Self.Path);
            }
            catch { /* 閉じる途中のウィンドウなど */ }
        }
        return found.Count == 1 ? found.First() : null;
    }

    public static bool CanHandle(IReadOnlyList<string> files, string dest)
    {
        if (!Path.IsPathFullyQualified(dest) || !Directory.Exists(dest)) return false;   // 「PC」・ライブラリ・検索結果など
        string d = Path.TrimEndingDirectorySeparator(dest) + "\\";
        foreach (var f in files)
        {
            // ドライブ全体、同じフォルダでの複製 (「- コピー」が付く)、自分自身の中への貼り付け
            if (Path.GetDirectoryName(f) is not { } parent) return false;
            if (string.Equals(Path.TrimEndingDirectorySeparator(parent) + "\\", d, StringComparison.OrdinalIgnoreCase)) return false;
            if (d.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase)) return false;
        }
        // Program Files など管理者の許可が要る場所は、許可を求める画面を出せる Windows に任せる
        try
        {
            using var _ = new FileStream(Path.Combine(dest, $".vericopy-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.Write,
                                         FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch { return false; }
    }

    private static void Launch(List<string> files, string dest)
    {
        // 件数が多いとコマンドラインの長さを超えるためファイルで渡す (1行目がコピー先)
        string list = Path.Combine(Path.GetTempPath(), $"vericopy-paste-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(list, files.Prepend(dest), new UTF8Encoding(false));
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            psi.ArgumentList.Add("--paste-list");
            psi.ArgumentList.Add(list);
            using var p = Process.Start(psi)!;
            AllowSetForegroundWindow(p.Id);
        }
        catch { File.Delete(list); throw; }
    }

    /// <summary>
    /// Windows の貼り付けを実行する。Ctrl+V のキー入力を送り直す方法は、Ctrl が離される瞬間と重なると貼り付けが失われるため、
    /// ファイル一覧に編集メニューの「貼り付け」と同じコマンドを送る。
    /// </summary>
    private static void PasteWithWindows(nint focus)
    {
        nint view = ClassOf(focus) == "SHELLDLL_DefView" ? focus : GetParent(focus);
        PostMessageW(view, 0x111 /* WM_COMMAND */, 0x701A /* SFVIDM_EDIT_PASTE */, 0);
    }

    /// <summary>診断用: 環境変数 VERICOPY_AGENT_LOG にファイルを指定したときだけ、判断の理由を記録する。</summary>
    private static readonly string? LogFile = Environment.GetEnvironmentVariable("VERICOPY_AGENT_LOG");

    private static void Log(string text)
    {
        if (LogFile != null) try { File.AppendAllText(LogFile, $"{DateTime.Now:HH:mm:ss.fff} {text}\n"); } catch { }
    }
    // ---------------------------------------------------------------- Win32 / COM

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        void QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(out nint hwnd);   // 以降のメソッドは使わないため省略
    }

    private delegate nint HookProc(int code, nint wParam, ref KBDLLHOOKSTRUCT k);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public nuint dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize; public uint flags;
        public nint hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, ref KBDLLHOOKSTRUCT k);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int x, y; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetParent(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsChild(nint parent, nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, [Out] char[] name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hwnd);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFileW(nint drop, uint index, [Out] char[]? buf, uint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
}
