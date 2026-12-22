using System.Runtime.CompilerServices;

namespace VeriCopy.Gui;

public static class Program
{
    /// <summary>常駐 (--agent) と登録だけの起動では WPF を読み込まない。</summary>
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            switch (args.FirstOrDefault())
            {
                case "--agent": return DefaultCopyAgent.Run();
                case "--stop-agent": DefaultCopyAgent.Stop(); return 0;
                case "--enable-default-copy": DefaultCopy.Enable(); return 0;
                case "--disable-default-copy": DefaultCopy.Disable(); return 0;
            }
        }
        catch { return 1; }
        return RunApp();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApp()
    {
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
