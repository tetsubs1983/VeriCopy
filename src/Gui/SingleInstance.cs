using System.IO;
using System.IO.Pipes;
using System.Text;

namespace VeriCopy.Gui;

/// <summary>
/// 右クリックメニューで複数項目を選ぶと、エクスプローラーは項目ごとに VeriCopy を起動する。
/// 最初に起動したプロセスが名前付きパイプで待ち受け、後から起動したプロセスはパスを渡してすぐ終了する。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private static readonly string Id = "VeriCopy.Gui." + Environment.UserName;
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    public bool IsPrimary { get; }

    public SingleInstance()
    {
        _mutex = new Mutex(true, @"Local\" + Id, out bool created);
        IsPrimary = created;
    }

    /// <summary>既存のウィンドウにパスを送る。成功したら true。</summary>
    public static bool TrySend(IEnumerable<string> paths)
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", Id, PipeDirection.Out);
                client.Connect(250);
                var data = Encoding.UTF8.GetBytes(string.Join("\n", paths));
                client.Write(data);
                client.Flush();
                return true;
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                Thread.Sleep(100);   // 1つ目のプロセスがまだ待ち受けを開始していない
            }
        }
        return false;
    }

    public void Listen(Action<string[]> onReceived)
    {
        Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(Id, PipeDirection.In, 1,
                                                                 PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var ms = new MemoryStream();
                    await server.CopyToAsync(ms, _cts.Token);
                    var paths = Encoding.UTF8.GetString(ms.ToArray())
                                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (paths.Length > 0) onReceived(paths);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(100); }
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (IsPrimary) { try { _mutex.ReleaseMutex(); } catch { } }
        _mutex.Dispose();
    }
}
