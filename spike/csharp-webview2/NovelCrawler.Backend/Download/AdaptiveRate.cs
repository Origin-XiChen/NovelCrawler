namespace NovelCrawler.Backend.Download;

/// <summary>
/// 下载抓取自适应限速：连续成功后逐步缩短间隔、提高并发；
/// 遇到限流（HTTP 429/503/403 等）立即降速并回到低并发，失败时温和放慢。
/// 仅在「自动」模式（options.Adaptive）启用；固定间隔模式保持用户所选节奏。
/// </summary>
public sealed class AdaptiveRate
{
    private const double MinDelay = 0.05;
    private const double MaxDelay = 8.0;
    private const double SuccessNoticeGap = 3.0;

    private readonly object _gate = new();
    private readonly bool _adaptive;
    private readonly int _maxWorkers;
    private double _delay;
    private int _workers;
    private int _streak;
    private double _lastSuccessNotice;

    public AdaptiveRate(double initialDelay, int initialWorkers, bool adaptive)
    {
        _delay = double.IsFinite(initialDelay)
            ? Math.Clamp(initialDelay, MinDelay, MaxDelay)
            : 0.5;
        _workers = Math.Max(1, initialWorkers);
        _adaptive = adaptive;
        // 自动模式允许加速到 6 并发（至少不低于用户起始并发，避免反被降）
        _maxWorkers = Math.Max(_workers, 6);
    }

    public bool Adaptive => _adaptive;

    public double Delay
    {
        get
        {
            lock (_gate) return _delay;
        }
    }

    public int Workers
    {
        get
        {
            lock (_gate) return _workers;
        }
    }

    private static double Now() => Environment.TickCount64 / 1000.0;

    /// <summary>连续成功时尝试提速；返回需要写入任务日志的提示（无需提示返回 null）。</summary>
    public string? OnSuccess()
    {
        if (!_adaptive) return null;
        lock (_gate)
        {
            _streak++;
            if (_streak < 2) return null;
            _streak = 0;
            string? notice = null;
            if (_delay > MinDelay + 0.011)
            {
                var next = Math.Max(MinDelay, Math.Round(_delay * 0.72, 2));
                if (next < _delay - 0.001)
                {
                    _delay = next;
                    notice = $"⚡ 自适应提速：章节间隔 → {_delay:0.##}s（并发 {_workers}）";
                }
            }
            else if (_workers < _maxWorkers)
            {
                _workers++;
                // 并发提升是重要节点：不受提示间隔限制
                return $"⚡ 自适应提速：并发 → {_workers}（间隔 {_delay:0.##}s）";
            }
            if (notice is null) return null;
            var now = Now();
            if (now - _lastSuccessNotice < SuccessNoticeGap) return null;
            _lastSuccessNotice = now;
            return notice;
        }
    }

    /// <summary>遇到站点限流/封禁信号：立即成倍放慢并降并发，不再按原节奏硬打。</summary>
    public string? OnThrottle(string reason)
    {
        lock (_gate)
        {
            _streak = 0;
            if (!_adaptive) return null;
            var nextDelay = Math.Min(MaxDelay, Math.Max(0.5, Math.Round(_delay * 2.0, 2)));
            var nextWorkers = Math.Max(1, _workers / 2);
            var changed = nextDelay > _delay + 0.001 || nextWorkers != _workers;
            _delay = nextDelay;
            _workers = nextWorkers;
            return changed
                ? $"⏳ 遇到限流/拦截({reason})，自动降速：间隔 {_delay:0.##}s，并发 {_workers}"
                : null;
        }
    }

    /// <summary>普通抓取失败（超时/解析失败等）：温和放慢并降低并发。</summary>
    public string? OnError(string reason)
    {
        lock (_gate)
        {
            _streak = 0;
            if (!_adaptive) return null;
            var nextDelay = Math.Min(MaxDelay, Math.Max(0.3, Math.Round(_delay * 1.35, 2)));
            var nextWorkers = Math.Max(1, _workers - 1);
            var changed = nextDelay > _delay + 0.001 || nextWorkers != _workers;
            _delay = nextDelay;
            _workers = nextWorkers;
            return changed
                ? $"⚠ 抓取失败({reason})，自动放慢：间隔 {_delay:0.##}s，并发 {_workers}"
                : null;
        }
    }
}
