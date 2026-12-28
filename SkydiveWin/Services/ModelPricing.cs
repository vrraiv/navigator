namespace SkydiveWin.Services;

public enum PricingTier
{
    Base,
    LongContext,
    Override,
    Unknown
}

public sealed record ModelRateSet(
    double InputPerMillion,
    double CacheWritePerMillion,
    double CacheReadPerMillion,
    double OutputPerMillion)
{
    public double ComputeCostUsd(long inputTokens, long cacheWriteTokens, long cacheReadTokens, long outputTokens)
    {
        long i = Math.Max(0, inputTokens);
        long w = Math.Max(0, cacheWriteTokens);
        long r = Math.Max(0, cacheReadTokens);
        long o = Math.Max(0, outputTokens);

        return (i * InputPerMillion
              + w * CacheWritePerMillion
              + r * CacheReadPerMillion
              + o * OutputPerMillion) / 1_000_000.0;
    }
}

public sealed record ModelPriceOverrides(
    double? InputPerMillion,
    double? CacheWritePerMillion,
    double? CacheReadPerMillion,
    double? OutputPerMillion)
{
    public static readonly ModelPriceOverrides None = new(null, null, null, null);

    public bool HasAny =>
        InputPerMillion.HasValue
        || CacheWritePerMillion.HasValue
        || CacheReadPerMillion.HasValue
        || OutputPerMillion.HasValue;

    public bool HasAllFour =>
        InputPerMillion.HasValue
        && CacheWritePerMillion.HasValue
        && CacheReadPerMillion.HasValue
        && OutputPerMillion.HasValue;

    public static ModelPriceOverrides CreateSanitized(
        double? inputPerMillion,
        double? cacheWritePerMillion,
        double? cacheReadPerMillion,
        double? outputPerMillion) =>
        new(
            Sanitize(inputPerMillion),
            Sanitize(cacheWritePerMillion),
            Sanitize(cacheReadPerMillion),
            Sanitize(outputPerMillion));

    private static double? Sanitize(double? value) =>
        value.HasValue && double.IsFinite(value.Value) && value.Value >= 0.0
            ? value.Value
            : null;
}

public sealed record CostEstimate(
    string RequestedModelId,
    string? CanonicalModelId,
    bool IsPriceKnown,
    PricingTier Tier,
    ModelRateSet Rates,
    double LimitCostUsd,
    double? KnownCostUsd)
{
    public const string PriceUnknownText = "price unknown";

    /// <summary>Cost used for spend limits: exact known cost when priced, otherwise highest-table-rate upper bound.</summary>
    public double EffectiveCostUsd => KnownCostUsd ?? LimitCostUsd;
}

/// <summary>
/// Single source of truth for Anthropic API token pricing.
/// Keyed strictly by canonical model ID (supporting dated or suffixed variants such as "-20260301", "-latest", or
/// "@20260301", never substring matches like "sonnet"). Unknown models are reported as "price unknown" and costed
/// for spend limits at the component-wise maximum rates in the table so a run can stop early but never late.
/// </summary>
public static class ModelPricing
{
    public const long Haiku55LongContextThresholdTokens = 100_000;

    private sealed record ModelPriceRow(
        string CanonicalId,
        ModelRateSet BaseRates,
        long? LongContextThresholdTokens = null,
        ModelRateSet? LongContextRates = null);

    // Rates in US dollars per million tokens (5-minute ephemeral cache write), read from
    // https://platform.claude.com/docs/en/about-claude/pricing on December 28, 2026.
    private static readonly ModelPriceRow[] PriceTable =
    [
        new(
            "claude-haiku-5-5",
            BaseRates: new ModelRateSet(0.10, 0.125, 0.01, 0.50),
            LongContextThresholdTokens: Haiku55LongContextThresholdTokens,
            LongContextRates: new ModelRateSet(0.50, 0.625, 0.05, 2.50)),
        new("claude-haiku-4-5", new ModelRateSet(1.00, 1.25, 0.10, 5.00)),
        new("claude-sonnet-4-6", new ModelRateSet(3.00, 3.75, 0.30, 15.00)),
        new("claude-sonnet-5-6", new ModelRateSet(2.00, 2.50, 0.10, 10.00)),
        new("claude-opus-5-6", new ModelRateSet(4.00, 5.00, 0.20, 20.00)),
        new("claude-fable-5-2", new ModelRateSet(8.00, 10.00, 0.20, 40.00))
    ];

    // Sorted longest canonical ID first so a more specific ID would always win if a shorter prefix existed.
    private static readonly ModelPriceRow[] TableByDescendingKeyLength =
        PriceTable.OrderByDescending(r => r.CanonicalId.Length).ToArray();

    /// <summary>
    /// Component-wise maximum across every row in the price table (including cache read, where Sonnet 4.6 is 0.30
    /// vs Fable 5.2's 0.20), guaranteeing an unknown model's limit cost is never below any known model's cost.
    /// </summary>
    public static readonly ModelRateSet HighestTableRates = ComputeHighestTableRates();

    public static string? ResolveCanonicalModelId(string? modelId) =>
        FindRow(modelId)?.CanonicalId;

    /// <summary>
    /// Estimates cost for one API request.
    /// Override rule:
    /// - Overrides apply only when <paramref name="overridesApply"/> is true (configured primary model).
    /// - All four overrides set: flat custom rate set (Tier = Override, IsPriceKnown = true), bypassing table & tiering.
    /// - 1–3 overrides set on a known model: replace only those rate components on the request's selected tier (Tier = Override, IsPriceKnown = true).
    /// - 1–3 overrides set on an unknown model: price remains unknown (Tier = Unknown, IsPriceKnown = false); unset
    ///   components use HighestTableRates for the spend-limit bound.
    /// </summary>
    public static CostEstimate Estimate(
        string? modelId,
        long inputTokens,
        long outputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        ModelPriceOverrides? overrides = null,
        bool overridesApply = false)
    {
        string requested = (modelId ?? string.Empty).Trim();
        long safeInput = Math.Max(0, inputTokens);
        long safeWrite = Math.Max(0, cacheWriteTokens);
        long safeRead = Math.Max(0, cacheReadTokens);
        long safeOutput = Math.Max(0, outputTokens);
        long promptTokens = safeInput + safeWrite + safeRead;

        ModelPriceRow? row = FindRow(requested);
        ModelPriceOverrides activeOverrides = overridesApply && overrides is not null
            ? overrides
            : ModelPriceOverrides.None;

        if (activeOverrides.HasAllFour)
        {
            var customRates = new ModelRateSet(
                activeOverrides.InputPerMillion!.Value,
                activeOverrides.CacheWritePerMillion!.Value,
                activeOverrides.CacheReadPerMillion!.Value,
                activeOverrides.OutputPerMillion!.Value);
            double cost = customRates.ComputeCostUsd(safeInput, safeWrite, safeRead, safeOutput);
            return new CostEstimate(
                RequestedModelId: requested,
                CanonicalModelId: row?.CanonicalId,
                IsPriceKnown: true,
                Tier: PricingTier.Override,
                Rates: customRates,
                LimitCostUsd: cost,
                KnownCostUsd: cost);
        }

        if (row is not null)
        {
            bool isLongContext = row.LongContextThresholdTokens.HasValue
                && row.LongContextRates is not null
                && promptTokens > row.LongContextThresholdTokens.Value;
            ModelRateSet tierRates = isLongContext ? row.LongContextRates! : row.BaseRates;

            if (activeOverrides.HasAny)
            {
                var mergedRates = new ModelRateSet(
                    activeOverrides.InputPerMillion ?? tierRates.InputPerMillion,
                    activeOverrides.CacheWritePerMillion ?? tierRates.CacheWritePerMillion,
                    activeOverrides.CacheReadPerMillion ?? tierRates.CacheReadPerMillion,
                    activeOverrides.OutputPerMillion ?? tierRates.OutputPerMillion);
                double mergedCost = mergedRates.ComputeCostUsd(safeInput, safeWrite, safeRead, safeOutput);
                return new CostEstimate(
                    RequestedModelId: requested,
                    CanonicalModelId: row.CanonicalId,
                    IsPriceKnown: true,
                    Tier: PricingTier.Override,
                    Rates: mergedRates,
                    LimitCostUsd: mergedCost,
                    KnownCostUsd: mergedCost);
            }

            double knownCost = tierRates.ComputeCostUsd(safeInput, safeWrite, safeRead, safeOutput);
            return new CostEstimate(
                RequestedModelId: requested,
                CanonicalModelId: row.CanonicalId,
                IsPriceKnown: true,
                Tier: isLongContext ? PricingTier.LongContext : PricingTier.Base,
                Rates: tierRates,
                LimitCostUsd: knownCost,
                KnownCostUsd: knownCost);
        }

        // Unknown model: report "price unknown" and cost spend limits conservatively at HighestTableRates.
        var fallbackRates = activeOverrides.HasAny
            ? new ModelRateSet(
                activeOverrides.InputPerMillion ?? HighestTableRates.InputPerMillion,
                activeOverrides.CacheWritePerMillion ?? HighestTableRates.CacheWritePerMillion,
                activeOverrides.CacheReadPerMillion ?? HighestTableRates.CacheReadPerMillion,
                activeOverrides.OutputPerMillion ?? HighestTableRates.OutputPerMillion)
            : HighestTableRates;

        double limitCost = fallbackRates.ComputeCostUsd(safeInput, safeWrite, safeRead, safeOutput);
        return new CostEstimate(
            RequestedModelId: requested,
            CanonicalModelId: null,
            IsPriceKnown: false,
            Tier: PricingTier.Unknown,
            Rates: fallbackRates,
            LimitCostUsd: limitCost,
            KnownCostUsd: null);
    }

    public static bool IsSameConfiguredModel(string? actualModelId, string? configuredModelId)
    {
        string actual = (actualModelId ?? string.Empty).Trim();
        string configured = (configuredModelId ?? string.Empty).Trim();
        if (actual.Length == 0 || configured.Length == 0)
        {
            return false;
        }

        if (actual.Equals(configured, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string? actualCanonical = ResolveCanonicalModelId(actual);
        string? configuredCanonical = ResolveCanonicalModelId(configured);
        return actualCanonical is not null
            && configuredCanonical is not null
            && actualCanonical.Equals(configuredCanonical, StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatTierName(PricingTier tier) => tier switch
    {
        PricingTier.Base => "base",
        PricingTier.LongContext => "long_context",
        PricingTier.Override => "override",
        _ => "unknown"
    };

    private static ModelPriceRow? FindRow(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        string normalized = modelId.Trim().ToLowerInvariant();
        if (normalized.Any(char.IsWhiteSpace))
        {
            return null;
        }

        foreach (ModelPriceRow row in TableByDescendingKeyLength)
        {
            if (normalized.Equals(row.CanonicalId, StringComparison.Ordinal))
            {
                return row;
            }

            if (normalized.Length > row.CanonicalId.Length + 1
                && normalized.StartsWith(row.CanonicalId, StringComparison.Ordinal)
                && (normalized[row.CanonicalId.Length] == '-' || normalized[row.CanonicalId.Length] == '@'))
            {
                return row;
            }
        }

        return null;
    }

    private static ModelRateSet ComputeHighestTableRates()
    {
        double maxIn = 0, maxWrite = 0, maxRead = 0, maxOut = 0;
        foreach (ModelPriceRow row in PriceTable)
        {
            Accumulate(row.BaseRates);
            if (row.LongContextRates is not null)
            {
                Accumulate(row.LongContextRates);
            }
        }

        return new ModelRateSet(maxIn, maxWrite, maxRead, maxOut);

        void Accumulate(ModelRateSet r)
        {
            if (r.InputPerMillion > maxIn) maxIn = r.InputPerMillion;
            if (r.CacheWritePerMillion > maxWrite) maxWrite = r.CacheWritePerMillion;
            if (r.CacheReadPerMillion > maxRead) maxRead = r.CacheReadPerMillion;
            if (r.OutputPerMillion > maxOut) maxOut = r.OutputPerMillion;
        }
    }
}
