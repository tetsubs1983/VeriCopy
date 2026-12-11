using Microsoft.Win32;

namespace VeriCopy.Gui;

/// <summary>
/// エクスプローラーの右クリックメニューへの登録 (HKEY_CURRENT_USER のみ。管理者権限不要)。
///   ファイル/フォルダ: 「VeriCopy でコピー...」 → 選択項目をコピー元にして VeriCopy を開く
///   フォルダ/背景/ドライブ: 「VeriCopy でここに貼り付け」 → エクスプローラーでコピー (Ctrl+C) した項目をここへコピー
/// Windows 11 では「その他のオプションを確認」(Shift+右クリック) の中に表示される。
/// </summary>
public static class ContextMenuRegistrar
{
    public const string CopyVerb = "VeriCopy.Copy";
    public const string PasteVerb = "VeriCopy.Paste";

    /// <summary>テスト用に登録先のルートを差し替えられるようにしている。</summary>
    public static string ClassesRoot { get; set; } = @"Software\Classes";

    private static readonly (string Parent, string Verb, string Label, string Args)[] Entries =
    [
        (@"*\shell",                    CopyVerb,  "VeriCopy でコピー...",       "--add \"%1\""),
        (@"Directory\shell",            CopyVerb,  "VeriCopy でコピー...",       "--add \"%1\""),
        (@"Directory\shell",            PasteVerb, "VeriCopy でここに貼り付け",  "--paste \"%1\""),
        (@"Directory\Background\shell", PasteVerb, "VeriCopy でここに貼り付け",  "--paste \"%V\""),
        (@"Drive\shell",                PasteVerb, "VeriCopy でここに貼り付け",  "--paste \"%1\""),
    ];

    public static string ExePath => Environment.ProcessPath!;

    public static bool IsRegistered()
    {
        using var k = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\*\shell\{CopyVerb}\command");
        return k?.GetValue(null) is string s && s.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>登録されているが、別の場所の exe を指している (exe を移動した) か。</summary>
    public static string? RegisteredExeElsewhere()
    {
        using var k = Registry.CurrentUser.OpenSubKey($@"{ClassesRoot}\*\shell\{CopyVerb}\command");
        if (k?.GetValue(null) is not string s || s.Contains(ExePath, StringComparison.OrdinalIgnoreCase)) return null;
        int a = s.IndexOf('"'), b = a >= 0 ? s.IndexOf('"', a + 1) : -1;
        return b > a ? s[(a + 1)..b] : s;
    }

    public static void Register()
    {
        string exe = ExePath;
        foreach (var (parent, verb, label, args) in Entries)
        {
            using var k = Registry.CurrentUser.CreateSubKey($@"{ClassesRoot}\{parent}\{verb}");
            k.SetValue("MUIVerb", label);
            k.SetValue("Icon", $"\"{exe}\",0");
            // Player: 選択数の上限 (既定15個) をなくす。複数起動は SingleInstance で1つのウィンドウにまとめる
            k.SetValue("MultiSelectModel", "Player");
            using var c = k.CreateSubKey("command");
            c.SetValue(null, $"\"{exe}\" {args}");
        }
    }

    public static void Unregister()
    {
        foreach (var (parent, verb, _, _) in Entries)
            Registry.CurrentUser.DeleteSubKeyTree($@"{ClassesRoot}\{parent}\{verb}", throwOnMissingSubKey: false);
    }
}
