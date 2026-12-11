using System.Diagnostics;

namespace VeriCopy;

public readonly record struct ProgressSnapshot(
    double Percent, long CopiedBytes, long TotalBytes, int FilesFinished, int TotalFiles, int FilesFailed,
    double CopyRate, TimeSpan? Eta, string Phase);

/// <summary>Stats を定期的にサンプリングし、速度 (指数移動平均) と残り時間を計算する。</summary>
public sealed class ProgressTracker(Stats s)
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private double _lastT;
    private long _lastWork, _lastCopied;
    private double _workRate, _copyRate;

    public ProgressSnapshot Sample()
    {
        double t = _sw.Elapsed.TotalSeconds;
        long c = Volatile.Read(ref s.CopiedBytes), v = Volatile.Read(ref s.VerifiedBytes);
        long total = Volatile.Read(ref s.TotalBytes);
        long work = c + v, totalWork = total * (s.VerifyEnabled ? 2 : 1);
        double dt = Math.Max(1e-3, t - _lastT);
        double wr = Math.Max(0, (work - _lastWork) / dt), cr = Math.Max(0, (c - _lastCopied) / dt);
        _workRate = _lastT == 0 ? wr : _workRate * 0.7 + wr * 0.3;
        _copyRate = _lastT == 0 ? cr : _copyRate * 0.7 + cr * 0.3;
        _lastT = t; _lastWork = work; _lastCopied = c;

        double pct = totalWork == 0 ? 0 : Math.Clamp(100.0 * work / totalWork, 0, 100);
        TimeSpan? eta = _workRate > 1 && totalWork > 0
            ? TimeSpan.FromSeconds(Math.Min((totalWork - work) / _workRate, 359999))
            : null;
        return new ProgressSnapshot(pct, c, total, s.FilesDone + s.FilesFailed, s.TotalFiles, s.FilesFailed,
                                    _copyRate, eta, s.Phase);
    }
}
