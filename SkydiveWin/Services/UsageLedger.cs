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
    [property: JsonPropertyName("interrupted")] bool Interrupted = false)
{
    public static UsageLedgerEntry FromEstimate(
        DateTimeOffset utcNow,
        UsageRequestSource source,
        CostEstimate estimate,
        long inputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        long outputTokens,
        bool interrupted = false) =>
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
            Interrupted: interrupted);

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
/// </summary>
public sealed class UsageLedger : IUsageLedger
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly object _sync = new();

    public string FilePath { get; }

    public UsageLedger(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultLedgerPath()
            : filePath;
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
        lock (_sync)
        {
            try
            {
                string? dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(FilePath, line + "\n", Utf8NoBom);
            }
            catch
            {
                // Ledger persistence is best-effort and must never crash an agent turn or watcher check.
            }
        }
    }
}
