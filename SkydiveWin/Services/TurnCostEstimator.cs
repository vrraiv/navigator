using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public enum EstimateBasis
{
    DirectModelHistory,
    RepricedFromRecentUsage,
    NoUsageHistory,
    PriceUnknown
}

public sealed record RunLengthCostEstimate(
    int Turns,
    double? EstimatedCostUsd,
    double? CostPerTurnUsd,
    int SampleTurns,
    EstimateBasis Basis,
    string Text,
    string BasisNote);

/// <summary>
/// Estimates run-length spend (e.g. "about $0.09 for 100 turns on this model") dynamically from recorded agent
/// turns in usage-ledger.jsonl. Excludes watcher checks and interrupted/estimated lines so averages reflect real
/// completed agent turns. When the selected model has no direct history yet, reprices the user's recent measured
/// agent turns at the selected model's rates rather than inventing hardcoded numbers.
/// </summary>
public sealed class TurnCostEstimator
{
    public const int DefaultMaxRecentTurns = 500;

    private readonly IReadOnlyList<UsageLedgerEntry> _agentTurns;

    private TurnCostEstimator(IReadOnlyList<UsageLedgerEntry> agentTurns)
    {
        _agentTurns = agentTurns;
    }

    public int RecordedAgentTurnCount => _agentTurns.Count;

    public static TurnCostEstimator Empty { get; } = new(Array.Empty<UsageLedgerEntry>());

    public static TurnCostEstimator FromEntries(
        IEnumerable<UsageLedgerEntry>? entries,
        int maxRecentTurns = DefaultMaxRecentTurns)
    {
        if (entries is null)
        {
            return Empty;
        }

        int cap = Math.Clamp(maxRecentTurns, 1, 10_000);
        var recent = new Queue<UsageLedgerEntry>(Math.Min(cap, 256));
        foreach (UsageLedgerEntry entry in entries)
        {
            if (!IsEligibleAgentTurn(entry))
            {
                continue;
            }

            if (recent.Count >= cap)
            {
                recent.Dequeue();
            }

            recent.Enqueue(entry);
        }

        return recent.Count == 0 ? Empty : new TurnCostEstimator(recent.ToArray());
    }

    public static TurnCostEstimator LoadFromFile(
        string? ledgerFilePath,
        int maxRecentTurns = DefaultMaxRecentTurns)
    {
        if (string.IsNullOrWhiteSpace(ledgerFilePath) || !File.Exists(ledgerFilePath))
        {
            return Empty;
        }

        int cap = Math.Clamp(maxRecentTurns, 1, 10_000);
        var recent = new Queue<UsageLedgerEntry>(Math.Min(cap, 256));

        try
        {
            using var fs = new FileStream(ledgerFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (!TryParseLedgerEntry(line, out UsageLedgerEntry? entry) || entry is null || !IsEligibleAgentTurn(entry))
                {
                    continue;
                }

                if (recent.Count >= cap)
                {
                    recent.Dequeue();
                }

                recent.Enqueue(entry);
            }
        }
        catch
        {
            // Return whatever valid entries were parsed; never fail opening Settings on a transient read error.
        }

        return recent.Count == 0 ? Empty : new TurnCostEstimator(recent.ToArray());
    }

    public RunLengthCostEstimate EstimateForModel(
        string? modelId,
        int turns,
        AppSettings? overrideSettings = null)
    {
        int safeTurns = Math.Max(1, turns);
        string targetModel = (modelId ?? string.Empty).Trim();
        string plainName = ModelPricing.FormatPlainName(targetModel);

        ModelPriceOverrides overrides = overrideSettings is not null
            ? ModelPriceOverrides.CreateSanitized(
                overrideSettings.InputCostPerMillionTokens,
                overrideSettings.CacheWriteCostPerMillionTokens,
                overrideSettings.CacheReadCostPerMillionTokens,
                overrideSettings.OutputCostPerMillionTokens)
            : ModelPriceOverrides.None;
        bool overridesApply = overrideSettings is not null
            && ModelPricing.IsSameConfiguredModel(targetModel, overrideSettings.Model);

        CostEstimate priceProbe = ModelPricing.Estimate(
            targetModel,
            inputTokens: 1_000,
            outputTokens: 100,
            cacheWriteTokens: 0,
            cacheReadTokens: 0,
            overrides: overrides,
            overridesApply: overridesApply);

        if (!priceProbe.IsPriceKnown)
        {
            return new RunLengthCostEstimate(
                Turns: safeTurns,
                EstimatedCostUsd: null,
                CostPerTurnUsd: null,
                SampleTurns: 0,
                Basis: EstimateBasis.PriceUnknown,
                Text: "price unknown for this model",
                BasisNote: "This model isn't in Navigator's price table.");
        }

        if (_agentTurns.Count == 0)
        {
            return new RunLengthCostEstimate(
                Turns: safeTurns,
                EstimatedCostUsd: null,
                CostPerTurnUsd: null,
                SampleTurns: 0,
                Basis: EstimateBasis.NoUsageHistory,
                Text: "no usage history yet",
                BasisNote: "Cost estimates appear after a few completed turns.");
        }

        // 1. Prefer directly recorded agent turns on this exact/canonical model.
        double directSum = 0.0;
        int directCount = 0;
        foreach (UsageLedgerEntry entry in _agentTurns)
        {
            string entryModel = !string.IsNullOrWhiteSpace(entry.CanonicalModel)
                ? entry.CanonicalModel
                : entry.Model;
            if (!ModelPricing.IsSameConfiguredModel(entryModel, targetModel))
            {
                continue;
            }

            if (entry.PriceKnown && entry.CostUsd.HasValue && double.IsFinite(entry.CostUsd.Value) && entry.CostUsd.Value >= 0.0)
            {
                directSum += entry.CostUsd.Value;
                directCount++;
            }
            else if (overridesApply && overrides.HasAllFour)
            {
                CostEstimate est = ModelPricing.Estimate(
                    targetModel,
                    entry.InputTokens,
                    entry.OutputTokens,
                    entry.CacheWriteTokens,
                    entry.CacheReadTokens,
                    overrides: overrides,
                    overridesApply: true);
                if (est.KnownCostUsd.HasValue)
                {
                    directSum += est.KnownCostUsd.Value;
                    directCount++;
                }
            }
        }

        if (directCount > 0)
        {
            double avgPerTurn = directSum / directCount;
            double estimatedTotal = avgPerTurn * safeTurns;
            string turnWord = directCount == 1 ? "turn" : "turns";
            return new RunLengthCostEstimate(
                Turns: safeTurns,
                EstimatedCostUsd: estimatedTotal,
                CostPerTurnUsd: avgPerTurn,
                SampleTurns: directCount,
                Basis: EstimateBasis.DirectModelHistory,
                Text: FormatEstimateText(estimatedTotal, safeTurns),
                BasisNote: $"Based on {directCount} recorded {turnWord} on {plainName}.");
        }

        // 2. No direct turns on this model yet: reprice recent measured agent turns at this model's rates.
        double repricedSum = 0.0;
        int repricedCount = 0;
        foreach (UsageLedgerEntry entry in _agentTurns)
        {
            CostEstimate est = ModelPricing.Estimate(
                targetModel,
                entry.InputTokens,
                entry.OutputTokens,
                entry.CacheWriteTokens,
                entry.CacheReadTokens,
                overrides: overrides,
                overridesApply: overridesApply);
            if (est.IsPriceKnown && est.KnownCostUsd.HasValue && double.IsFinite(est.KnownCostUsd.Value))
            {
                repricedSum += est.KnownCostUsd.Value;
                repricedCount++;
            }
        }

        if (repricedCount > 0)
        {
            double avgPerTurn = repricedSum / repricedCount;
            double estimatedTotal = avgPerTurn * safeTurns;
            string turnWord = repricedCount == 1 ? "turn" : "turns";
            return new RunLengthCostEstimate(
                Turns: safeTurns,
                EstimatedCostUsd: estimatedTotal,
                CostPerTurnUsd: avgPerTurn,
                SampleTurns: repricedCount,
                Basis: EstimateBasis.RepricedFromRecentUsage,
                Text: FormatEstimateText(estimatedTotal, safeTurns),
                BasisNote: $"Estimated from {repricedCount} recent {turnWord} at {plainName} rates.");
        }

        return new RunLengthCostEstimate(
            Turns: safeTurns,
            EstimatedCostUsd: null,
            CostPerTurnUsd: null,
            SampleTurns: 0,
            Basis: EstimateBasis.NoUsageHistory,
            Text: "no usage history yet",
            BasisNote: "Cost estimates appear after a few completed turns.");
    }

    public static string FormatEstimateText(double totalUsd, int turns)
    {
        int safeTurns = Math.Max(1, turns);
        string turnsLabel = safeTurns == 1 ? "1 turn" : $"{safeTurns} turns";
        if (!double.IsFinite(totalUsd) || totalUsd < 0.0)
        {
            return "no usage history yet";
        }

        if (totalUsd > 0.0 && totalUsd < 0.01)
        {
            return $"under $0.01 for {turnsLabel} on this model";
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            "about ${0:F2} for {1} on this model",
            totalUsd,
            turnsLabel);
    }

    private static bool IsEligibleAgentTurn(UsageLedgerEntry entry)
    {
        if (entry is null)
        {
            return false;
        }

        if (!string.Equals(entry.Source, "agent", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (entry.Interrupted || entry.OutputEstimated)
        {
            return false;
        }

        long totalTokens = Math.Max(0, entry.InputTokens)
                         + Math.Max(0, entry.CacheWriteTokens)
                         + Math.Max(0, entry.CacheReadTokens)
                         + Math.Max(0, entry.OutputTokens);
        return totalTokens > 0;
    }

    private static bool TryParseLedgerEntry(string line, out UsageLedgerEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        try
        {
            entry = JsonSerializer.Deserialize<UsageLedgerEntry>(line);
            return entry is not null;
        }
        catch
        {
            return false;
        }
    }
}
