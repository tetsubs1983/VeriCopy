using System.Diagnostics;

namespace VeriCopy;

/// <summary>
/// 小さいファイルの読み込み方式を実測で選ぶ。
/// HDD は個体・ボリュームの状態 (断片化など) で最適な読み方が大きく変わるため
/// (例: USB HDD は「非バッファ・1本」が「キャッシュ経由・8本」の約 3 倍速、
///  MFT が断片化した内蔵 HDD では逆に「キャッシュ経由・8本」が約 1.5 倍速)、
/// 既定の方式が遅いときだけ、コピー中に「既定 → 代替 → 既定」と短時間ずつ試し、
/// 代替がはっきり速い (1.3倍以上) 場合に切り替える。その後も定期的に測り直す。
/// </summary>
internal sealed class ReadTuner
{
    public readonly record struct Strategy(int Threads, bool Unbuffered)
    {
        public override string ToString() => $"{(Unbuffered ? "非バッファ" : "キャッシュ経由")}・{Threads}本";
    }

    private const double WindowSec = 1.0;        // 1回の計測時間
    private const double SettleSec = 0.3;        // 開始・切り替え直後の計測しない時間
    private const double ExploitSec = 10.0;      // 決定後、測り直すまでの時間
    private const double SwitchRatio = 1.15;     // 代替がこれ以上速ければ切り替える
    // 既定 (候補0) がこれ以上出ていれば他を試さない。健全なHDDは小さいファイルで 1,000 個/秒前後、
    // MFT が断片化したボリュームは 100 個/秒程度まで落ちる。
    private const double GoodFilesPerSec = 200, GoodBytesPerSec = 60.0 * (1 << 20);

    private enum Phase { Check, TryAlt, Confirm, Exploit }
    private static readonly bool Debug = Environment.GetEnvironmentVariable("VCOPY_TUNER_DEBUG") == "1";

    private readonly Strategy[] _c;
    private readonly bool _adaptive;
    private volatile int _cur;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly object _lock = new();
    private long _bytes, _files;
    private double _winStart, _settleUntil = SettleSec, _exploitUntil;
    private volatile bool _tainted = true;
    private Phase _phase = Phase.Check;
    private double _a1, _alt;

    public ReadTuner(Strategy[] candidates, bool adaptive)
    {
        _c = candidates;
        _adaptive = adaptive && candidates.Length == 2;
    }

    public Strategy Current => _c[_cur];
    public int MaxThreads => _c.Max(c => c.Threads);
    public bool Adaptive => _adaptive;
    public int Switches { get; private set; }

    /// <summary>読み込み担当 index 番が今動いてよいか</summary>
    public bool IsActive(int index) => index < _c[_cur].Threads;

    public void Record(long bytes)
    {
        Interlocked.Add(ref _bytes, bytes);
        Interlocked.Increment(ref _files);
    }

    /// <summary>計測に向かない処理 (大きいファイルの単独コピーなど) があった区間は捨てる</summary>
    public void Taint() => _tainted = true;

    public void Tick()
    {
        if (!_adaptive) return;
        double now = _sw.Elapsed.TotalSeconds;
        if (now < _settleUntil || (!_tainted && now - _winStart < WindowSec)) return;
        lock (_lock)
        {
            if (now < _settleUntil) return;
            if (_tainted)
            {
                // 計測区間をここから始め直す
                Interlocked.Exchange(ref _bytes, 0);
                Interlocked.Exchange(ref _files, 0);
                _winStart = now;
                _tainted = false;
                return;
            }
            double dur = now - _winStart;
            if (dur < WindowSec) return;
            if (_phase == Phase.Exploit && now < _exploitUntil)
            {
                Interlocked.Exchange(ref _bytes, 0);
                Interlocked.Exchange(ref _files, 0);
                _winStart = now;
                return;
            }
            long b = Interlocked.Exchange(ref _bytes, 0), f = Interlocked.Exchange(ref _files, 0);
            _winStart = now;
            if (f < 3 && b < 4 << 20) return;   // サンプルが少なすぎる
            // ファイル数とバイト数の両方を評価 (小さいファイルは「1ファイルあたりの手間」が支配的)
            double score = (b + f * 32768.0) / dur;
            bool good = f / dur >= GoodFilesPerSec || b / dur >= GoodBytesPerSec;
            if (Debug) Console.Error.WriteLine($"[tuner {now:F1}s] {_phase} {_c[_cur]}: {f / dur:F0} files/s {b / dur / (1 << 20):F0} MB/s score {score / (1 << 20):F1}{(good ? " good" : "")}");

            switch (_phase)
            {
                case Phase.Check:
                case Phase.Exploit when _cur == 0:
                    if (good) { Exploit(now); break; }   // 既定で十分速い: 試すコストを払わない
                    _a1 = score;
                    Switch(1, Phase.TryAlt);
                    break;
                case Phase.Exploit:
                    // 代替方式で運用中: 既定に戻して比べ直す
                    _alt = score;
                    _a1 = 0;
                    Switch(0, Phase.Confirm);
                    break;
                case Phase.TryAlt:
                    _alt = score;
                    Switch(0, Phase.Confirm);
                    break;
                case Phase.Confirm:
                    // 既定を2回測った良い方と比べる (ディスクの回転開始などの一時的な遅さで誤判定しないため)
                    double a = Math.Max(_a1, score);
                    if (!good && _alt > a * SwitchRatio) Switch(1, Phase.Exploit);
                    Exploit(now);
                    break;
            }
        }
    }

    private void Exploit(double now)
    {
        _phase = Phase.Exploit;
        _exploitUntil = now + ExploitSec;
    }

    private void Switch(int i, Phase next)
    {
        _phase = next;
        if (i == _cur) return;
        Switches++;
        _cur = i;
        _settleUntil = _sw.Elapsed.TotalSeconds + SettleSec;
        _tainted = true;
    }
}
