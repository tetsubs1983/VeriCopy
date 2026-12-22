using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;

namespace VeriCopy.Gui;

public partial class SettingsWindow : Window
{
    private AppSettings _edit;
    private readonly long _physicalMB;
    public AppSettings Result { get; private set; }

    public SettingsWindow(AppSettings current)
    {
        Resources["InvertBool"] = new InvertBoolConverter();
        InitializeComponent();
        Result = current;
        _edit = current.Clone();

        _physicalMB = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20;
        // 搭載メモリの半分まで (上限 32 GB)
        RamSlider.Maximum = Math.Max(1024, Math.Min(_physicalMB / 2, 32768) / 256 * 256);
        RamMaxText.Text = CopyEngine.Fmt((long)RamSlider.Maximum << 20);
        ChunkBox.ItemsSource = new[] { 1, 2, 4, 8, 16, 32, 64 };

        ContextMenuCheck.IsChecked = ContextMenuRegistrar.IsRegistered();
        UpdateContextMenuStatus();
        DefaultCopyCheck.IsChecked = DefaultCopy.IsEnabled();
        DefaultCopyStatus.Text = DefaultCopy.IsEnabled() ? "有効です。"
            : DefaultCopy.EnabledElsewhere() is { } other ? $"別の場所の VeriCopy で有効です ({other})。チェックを入れて保存すると、この exe に切り替えます。"
            : "現在は無効です (Windows の標準コピーを使います)。";
        var ver = typeof(SettingsWindow).Assembly.GetName().Version;
        AboutText.Text = $"VeriCopy {ver?.ToString(3)}\n実行ファイル: {Environment.ProcessPath}\n設定ファイル: {AppSettings.FilePath}";
        Bind();
    }

    private void Bind()
    {
        DataContext = null;
        DataContext = _edit;
        OverwriteBox.SelectedIndex = (int)_edit.Overwrite;
        ThreadsPanel.IsEnabled = !_edit.ThreadsAuto;
        UpdateRamText();
    }

    private void UpdateContextMenuStatus()
    {
        string? elsewhere = ContextMenuRegistrar.RegisteredExeElsewhere();
        ContextMenuStatus.Text = ContextMenuRegistrar.IsRegistered() ? "登録済みです。"
            : elsewhere != null ? $"別の場所の VeriCopy が登録されています ({elsewhere})。チェックを入れて保存すると、この exe で登録し直します。"
            : "現在は登録されていません。";
    }

    private void ThreadsAuto_Changed(object sender, RoutedEventArgs e)
    {
        if (ThreadsPanel != null) ThreadsPanel.IsEnabled = ThreadsAutoCheck.IsChecked != true;
    }

    private void RamSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdateRamText();

    private void UpdateRamText()
    {
        if (RamText == null) return;
        long mb = (long)RamSlider.Value;
        RamText.Text = $"{CopyEngine.Fmt(mb << 20)}  (搭載 {CopyEngine.Fmt(_physicalMB << 20)} の {100.0 * mb / Math.Max(1, _physicalMB):F1}%)";
    }

    // ---------------------------------------------------------------- プリセット

    private void PresetBalanced_Click(object sender, RoutedEventArgs e)
    {
        Collect();
        _edit.RamMB = 1024; _edit.ChunkMB = 8; _edit.ThreadsAuto = true; _edit.QueueDepth = 4; _edit.AutoTune = true;
        _edit.Verify = true; _edit.Flush = true; _edit.Retries = 3;
        Bind();
    }

    private void PresetFast_Click(object sender, RoutedEventArgs e)
    {
        Collect();
        _edit.RamMB = (int)Math.Min(RamSlider.Maximum, Math.Max(1024, Math.Min(4096, _physicalMB / 8) / 256 * 256));
        _edit.ChunkMB = 16; _edit.ThreadsAuto = true; _edit.QueueDepth = 8; _edit.AutoTune = true;
        _edit.Verify = false; _edit.Flush = true; _edit.Retries = 2;
        Bind();
    }

    private void PresetSafe_Click(object sender, RoutedEventArgs e)
    {
        Collect();
        _edit.RamMB = 1024; _edit.ChunkMB = 8; _edit.ThreadsAuto = true; _edit.QueueDepth = 4; _edit.AutoTune = true;
        _edit.Verify = true; _edit.Flush = true; _edit.Retries = 5; _edit.Overwrite = OverwriteMode.Newer;
        Bind();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var recent = _edit.RecentDestinations;
        _edit = new AppSettings { RecentDestinations = recent };
        Bind();
    }

    // ---------------------------------------------------------------- その他

    private void BrowseLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "ログの保存先フォルダ" };
        if (dlg.ShowDialog(this) == true) { Collect(); _edit.LogDir = dlg.FolderName; Bind(); }
    }

    private void OpenLog_Click(object sender, RoutedEventArgs e)
    {
        Collect();
        string dir = string.IsNullOrWhiteSpace(_edit.LogDir) ? AppSettings.DefaultLogDir : _edit.LogDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
    }

    private void Collect()
    {
        // バインディング外の値を反映
        _edit.Overwrite = (OverwriteMode)Math.Max(0, OverwriteBox.SelectedIndex);
        _edit.RamMB = (int)RamSlider.Value;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Collect();
        try
        {
            bool want = ContextMenuCheck.IsChecked == true;
            if (want && !ContextMenuRegistrar.IsRegistered()) ContextMenuRegistrar.Register();
            else if (!want && (ContextMenuRegistrar.IsRegistered() || ContextMenuRegistrar.RegisteredExeElsewhere() != null)) ContextMenuRegistrar.Unregister();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"右クリックメニューの登録に失敗しました:\n{ex.Message}", "VeriCopy", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            bool want = DefaultCopyCheck.IsChecked == true;
            // 別の場所の VeriCopy で有効な場合、チェックを入れずに保存しただけでは変更しない
            if (want && !DefaultCopy.IsEnabled()) DefaultCopy.Enable();
            else if (!want && DefaultCopy.IsEnabled()) DefaultCopy.Disable();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"標準コピーの設定に失敗しました:\n{ex.Message}", "VeriCopy", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try { _edit.Save(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"設定を保存できませんでした:\n{ex.Message}", "VeriCopy", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Result = _edit;
        DialogResult = true;
    }
}

public sealed class InvertBoolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is not true;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => value is not true;
}
