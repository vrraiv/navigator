using SkydiveWin.Models;

namespace SkydiveWin.Services;

public enum SpendLimitKind
{
    None,
    Request,
    Session,
    Daily
}

public sealed record SpendLimitCheckResult(
    SpendLimitKind ExceededKind,
    double CurrentSpendUsd,
    double LimitUsd,
    string UserMessage,
    string LogMessage)
{
    public bool IsExceeded => ExceededKind != SpendLimitKind.None;
    public static readonly SpendLimitCheckResult Allowed = new(SpendLimitKind.None, 0.0, 0.0, string.Empty, string.Empty);
}

/// <summary>
/// Tracks session spend and today's UTC daily spend across both agent turns and background screen watchers.
/// Daily spend is seeded from UsageLedger on startup and on UTC day rollover, and is strictly monotonic
/// within a UTC day so external tampering/truncation of the ledger file can never reset the active daily cap.
/// </summary>
public sealed class SpendLimitTracker
{
    private readonly object _sync = new();
    private readonly IUsageLedger? _ledger;
    private readonly Func<DateTimeOffset> _utcClock;

    private double _sessionSpendUsd;
    private DateOnly _currentUtcDate;
    private double _dailySpendUsd;

    public SpendLimitTracker(IUsageLedger? ledger = null, Func<DateTimeOffset>? utcClock = null)
    {
        _ledger = ledger;
        _utcClock = utcClock ?? (() => DateTimeOffset.UtcNow);

        DateOnly today = DateOnly.FromDateTime(_utcClock().UtcDateTime);
        _currentUtcDate = today;
        _dailySpendUsd = Math.Max(0.0, _ledger?.SumLimitCostForUtcDate(today) ?? 0.0);
    }

    public double SessionSpendUsd
    {
        get
        {
            lock (_sync)
            {
                return _sessionSpendUsd;
            }
        }
    }

    public double DailySpendUsd
    {
        get
        {
            lock (_sync)
            {
                EnsureCurrentUtcDateLocked();
                return _dailySpendUsd;
            }
        }
    }

    public void RecordSpend(double limitCostUsd)
    {
        if (!double.IsFinite(limitCostUsd) || limitCostUsd <= 0.0)
        {
            return;
        }

        lock (_sync)
        {
            EnsureCurrentUtcDateLocked();
            _sessionSpendUsd += limitCostUsd;
            _dailySpendUsd += limitCostUsd;
        }
    }

    /// <summary>
    /// Checks daily, session, and per-request limits for an agent turn.
    /// </summary>
    public SpendLimitCheckResult CheckAgentLimits(double runSpendUsd, AppSettings settings)
    {
        double sessionSpend;
        double dailySpend;
        lock (_sync)
        {
            EnsureCurrentUtcDateLocked();
            sessionSpend = _sessionSpendUsd;
            dailySpend = _dailySpendUsd;
        }

        if (dailySpend >= settings.MaxDailyCostUsd)
        {
            return new SpendLimitCheckResult(
                SpendLimitKind.Daily,
                dailySpend,
                settings.MaxDailyCostUsd,
                $"Stopped — reached today's spend limit (${settings.MaxDailyCostUsd:F2}).",
                $"Stopped: today's UTC spend (${dailySpend:F4}) reached MaxDailyCostUsd (${settings.MaxDailyCostUsd:F2}).");
        }

        if (sessionSpend >= settings.MaxSessionCostUsd)
        {
            return new SpendLimitCheckResult(
                SpendLimitKind.Session,
                sessionSpend,
                settings.MaxSessionCostUsd,
                $"Stopped — reached this session's spend limit (${settings.MaxSessionCostUsd:F2}).",
                $"Stopped: session spend (${sessionSpend:F4}) reached MaxSessionCostUsd (${settings.MaxSessionCostUsd:F2}).");
        }

        if (runSpendUsd >= settings.MaxCostUsd)
        {
            return new SpendLimitCheckResult(
                SpendLimitKind.Request,
                runSpendUsd,
                settings.MaxCostUsd,
                $"Paused — reached this request's spend limit (${settings.MaxCostUsd:F2}).",
                $"Stopped: request spend (${runSpendUsd:F4}) reached MaxCostUsd (${settings.MaxCostUsd:F2}).");
        }

        return SpendLimitCheckResult.Allowed;
    }

    /// <summary>
    /// Checks daily and session limits before a background screen watcher issues an AI verification call.
    /// </summary>
    public SpendLimitCheckResult CheckWatcherLimits(AppSettings settings)
    {
        double sessionSpend;
        double dailySpend;
        lock (_sync)
        {
            EnsureCurrentUtcDateLocked();
            sessionSpend = _sessionSpendUsd;
            dailySpend = _dailySpendUsd;
        }

        if (dailySpend >= settings.MaxDailyCostUsd)
        {
            return new SpendLimitCheckResult(
                SpendLimitKind.Daily,
                dailySpend,
                settings.MaxDailyCostUsd,
                $"Skipped watcher AI check — reached today's spend limit (${settings.MaxDailyCostUsd:F2}).",
                $"Watcher AI check skipped: today's UTC spend (${dailySpend:F4}) reached MaxDailyCostUsd (${settings.MaxDailyCostUsd:F2}).");
        }

        if (sessionSpend >= settings.MaxSessionCostUsd)
        {
            return new SpendLimitCheckResult(
                SpendLimitKind.Session,
                sessionSpend,
                settings.MaxSessionCostUsd,
                $"Skipped watcher AI check — reached this session's spend limit (${settings.MaxSessionCostUsd:F2}).",
                $"Watcher AI check skipped: session spend (${sessionSpend:F4}) reached MaxSessionCostUsd (${settings.MaxSessionCostUsd:F2}).");
        }

        return SpendLimitCheckResult.Allowed;
    }

    private void EnsureCurrentUtcDateLocked()
    {
        DateOnly today = DateOnly.FromDateTime(_utcClock().UtcDateTime);
        if (today != _currentUtcDate)
        {
            _currentUtcDate = today;
            _dailySpendUsd = Math.Max(0.0, _ledger?.SumLimitCostForUtcDate(today) ?? 0.0);
        }
    }
}
