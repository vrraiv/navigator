using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SkydiveWin.Services;

public enum UsageRequestSource
{
    Agent,
    Watcher
}

public sealed record UsageLedgerEntry(
    [property: JsonPropertyName("utc")] string Utc,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("canonicalModel")] string? CanonicalModel,
    [property: JsonPropertyName("inputTokens")] long InputTokens,
    [property: JsonPropertyName("cacheWriteTokens")] long CacheWriteTokens,
    [property: JsonPropertyName("cacheReadTokens")] long CacheReadTokens,
    [property: JsonPropertyName("outputTokens")] long OutputTokens,
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("costUsd")] double? CostUsd,
    [property: JsonPropertyName("limitCostUsd")] double LimitCostUsd,
    [property: JsonPropertyName("priceKnown")] bool PriceKnown,
    [property: JsonPropertyName("interrupted")] bool Interrupted = false,
    [property: JsonPropertyName("outputEstimated")] bool OutputEstimated = false)
{
    public static UsageLedgerEntry FromEstimate(
        DateTimeOffset utcNow,
        UsageRequestSource source,
        CostEstimate estimate,
        long inputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        long outputTokens,
        bool interrupted = false,
        bool outputEstimated = false) =>
        new(
            Utc: utcNow.ToUniversalTime().ToString("O"),
            Source: source == UsageRequestSource.Watcher ? "watcher" : "agent",
            Model: SanitizeModelId(estimate.RequestedModelId),
            CanonicalModel: estimate.CanonicalModelId,
            InputTokens: Math.Max(0, inputTokens),
            CacheWriteTokens: Math.Max(0, cacheWriteTokens),
            CacheReadTokens: Math.Max(0, cacheReadTokens),
            OutputTokens: Math.Max(0, outputTokens),
            Tier: ModelPricing.FormatTierName(estimate.Tier),
            CostUsd: estimate.KnownCostUsd,
            LimitCostUsd: estimate.LimitCostUsd,
            PriceKnown: estimate.IsPriceKnown,
            Interrupted: interrupted,
            OutputEstimated: outputEstimated);

    private static string SanitizeModelId(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return "unknown";
        }

        string trimmed = modelId.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return trimmed.Length <= 80 ? trimmed : trimmed[..80];
    }
}

public interface IUsageLedger
{
    string FilePath { get; }
    void Append(UsageLedgerEntry entry);
}

/// <summary>
/// Append-only JSON Lines ledger of API token usage and estimated cost, stored under %LocalAppData%\Navigator\
/// (outside app\) so reinstalls preserve history. Holds strictly usage telemetry — never prompt or screen text.
/// Opens with FileShare.ReadWrite, logs deferred writes and buffer drops, retries off-thread without sleeping
/// under the lock or stalling the UI thread, and buffers unwritten lines to flush on retry, next append, or shutdown.
/// </summary>
public sealed class UsageLedger : IUsageLedger
{
    public const int DefaultMaxPendingLines = 500;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly object _sync = new();
    private readonly List<string> _pendingLines = new();
    private readonly Action<string>? _onError;
    private readonly int _maxRetries;
    private readonly int _retryDelayMs;
    private readonly int _maxPendingLines;
    private bool _retryLoopActive;
    private bool _retryAgain;

    public string FilePath { get; }

    public int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _pendingLines.Count;
            }
        }
    }

    public UsageLedger(
        string? filePath = null,
        Action<string>? onError = null,
        int maxRetries = 3,
        int retryDelayMs = 40,
        int maxPendingLines = DefaultMaxPendingLines)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultLedgerPath()
            : filePath;
        _onError = onError;
        _maxRetries = Math.Clamp(maxRetries, 0, 10);
        _retryDelayMs = Math.Clamp(retryDelayMs, 0, 250);
        _maxPendingLines = Math.Clamp(maxPendingLines, 1, 10_000);
    }

    public static string GetDefaultLedgerPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Navigator",
            "usage-ledger.jsonl");

    public void Append(UsageLedgerEntry entry)
    {
        if (entry is null)
        {
            return;
        }

        string line = JsonSerializer.Serialize(entry, JsonOptions);
        string? droppedMessage = null;
        string? errorMessage;
        bool scheduleBackgroundRetry = false;

        lock (_sync)
        {
            if (_pendingLines.Count >= _maxPendingLines)
            {
                _pendingLines.RemoveAt(0);
                droppedMessage = $"Usage ledger buffer reached {_maxPendingLines} pending entries; dropped oldest entry for '{FilePath}'.";
            }

            _pendingLines.Add(line);
            bool wrote = TryWriteOnceLocked(out bool retryableIoError, out errorMessage);
            if (!wrote && retryableIoError && _maxRetries > 0)
            {
                if (!_retryLoopActive)
                {
                    _retryLoopActive = true;
                    _retryAgain = false;
                    scheduleBackgroundRetry = true;
                }
                else
                {
                    _retryAgain = true;
                }
            }
        }

        if (droppedMessage is not null)
        {
            NotifyError(droppedMessage);
        }

        if (errorMessage is not null)
        {
            NotifyError(errorMessage);
        }

        if (scheduleBackgroundRetry)
        {
            _ = Task.Run(RetryFlushBackgroundAsync);
        }
    }

    public bool TryFlush()
    {
        string? errorMessage;
        bool flushed;
        lock (_sync)
        {
            if (_pendingLines.Count == 0)
            {
                return true;
            }

            flushed = TryWriteOnceLocked(out _, out errorMessage);
        }

        if (errorMessage is not null)
        {
            NotifyError(errorMessage);
        }

        return flushed;
    }

    private async Task RetryFlushBackgroundAsync()
    {
        try
        {
            while (true)
            {
                for (int attempt = 1; attempt <= _maxRetries; attempt++)
                {
                    if (_retryDelayMs > 0)
                    {
                        await Task.Delay(_retryDelayMs * attempt).ConfigureAwait(false);
                    }

                    lock (_sync)
                    {
                        if (_pendingLines.Count == 0)
                        {
                            _retryAgain = false;
                            return;
                        }

                        if (TryWriteOnceLocked(out bool retryableIoError, out _))
                        {
                            _retryAgain = false;
                            return;
                        }

                        if (!retryableIoError)
                        {
                            _retryAgain = false;
                            return;
                        }
                    }
                }

                lock (_sync)
                {
                    if (!_retryAgain || _pendingLines.Count == 0)
                    {
                        _retryLoopActive = false;
                        return;
                    }

                    _retryAgain = false;
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                _retryLoopActive = false;
                _retryAgain = false;
            }
        }
    }

    private bool TryWriteOnceLocked(out bool retryableIoError, out string? errorMessage)
    {
        retryableIoError = false;
        errorMessage = null;
        if (_pendingLines.Count == 0)
        {
            return true;
        }

        byte[] payload = Utf8NoBom.GetBytes(string.Join("\n", _pendingLines) + "\n");
        try
        {
            string? dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var fs = new FileStream(
                FilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            fs.Write(payload, 0, payload.Length);
            fs.Flush();

            _pendingLines.Clear();
            return true;
        }
        catch (IOException ex)
        {
            retryableIoError = true;
            errorMessage = $"Usage ledger write deferred ({_pendingLines.Count} pending) for '{FilePath}': {ex.Message}";
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = $"Usage ledger write deferred ({_pendingLines.Count} pending) for '{FilePath}': {ex.Message}";
            return false;
        }
    }

    private void NotifyError(string message)
    {
        try
        {
            _onError?.Invoke(message);
        }
        catch
        {
            // Logging a ledger error must never disrupt an agent turn or watcher check.
        }
    }
}
