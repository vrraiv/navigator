using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase1CostTests
{
    // Exact hand-worked rows from docs/IMPLEMENTATION_PLAN.md (Phase 1: accurate cost).
    [Theory]
    [InlineData("claude-haiku-5-5", 4_000, 4_000, 80_000, 300, 0.00185, PricingTier.Base)]
    [InlineData("claude-haiku-5-5", 4_000, 4_000, 95_000, 300, 0.0100, PricingTier.LongContext)]
    [InlineData("claude-haiku-5-5", 10_000, 0, 90_000, 0, 0.0019, PricingTier.Base)]
    [InlineData("claude-haiku-5-5", 10_001, 0, 90_000, 0, 0.0095005, PricingTier.LongContext)]
    [InlineData("claude-sonnet-4-6", 4_000, 4_000, 80_000, 300, 0.0555, PricingTier.Base)]
    [InlineData("claude-sonnet-5-6", 4_000, 4_000, 80_000, 300, 0.029, PricingTier.Base)]
    [InlineData("claude-opus-5-6", 4_000, 4_000, 80_000, 300, 0.058, PricingTier.Base)]
    [InlineData("claude-fable-5-2", 4_000, 4_000, 80_000, 300, 0.10, PricingTier.Base)]
    public void ModelPricing_MatchesEveryHandWorkedTableRow(
        string modelId,
        long inputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        long outputTokens,
        double expectedCostUsd,
        PricingTier expectedTier)
    {
        CostEstimate est = ModelPricing.Estimate(
            modelId,
            inputTokens: inputTokens,
            outputTokens: outputTokens,
            cacheWriteTokens: cacheWriteTokens,
            cacheReadTokens: cacheReadTokens);

        Assert.True(est.IsPriceKnown);
        Assert.Equal(modelId, est.CanonicalModelId);
        Assert.Equal(expectedTier, est.Tier);
        Assert.NotNull(est.KnownCostUsd);
        Assert.Equal(expectedCostUsd, est.KnownCostUsd!.Value, precision: 9);
        Assert.Equal(expectedCostUsd, est.LimitCostUsd, precision: 9);
        Assert.Equal(expectedCostUsd, est.EffectiveCostUsd, precision: 9);
    }

    [Theory]
    [InlineData("claude-haiku-5-5-20260301", "claude-haiku-5-5")]
    [InlineData("claude-haiku-5-5-latest", "claude-haiku-5-5")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-sonnet-4-6-20250929", "claude-sonnet-4-6")]
    [InlineData("claude-sonnet-5-6-preview", "claude-sonnet-5-6")]
    [InlineData("claude-opus-5-6@20260401", "claude-opus-5-6")]
    [InlineData("CLAUDE-FABLE-5-2-20260501", "claude-fable-5-2")]
    public void ModelPricing_ResolvesDatedAndSuffixedModelIds(string requestedId, string expectedCanonical)
    {
        Assert.Equal(expectedCanonical, ModelPricing.ResolveCanonicalModelId(requestedId));

        CostEstimate dated = ModelPricing.Estimate(requestedId, 4_000, 300, 4_000, 80_000);
        CostEstimate canonical = ModelPricing.Estimate(expectedCanonical, 4_000, 300, 4_000, 80_000);

        Assert.True(dated.IsPriceKnown);
        Assert.Equal(canonical.KnownCostUsd, dated.KnownCostUsd);
        Assert.Equal(canonical.Tier, dated.Tier);
    }

    [Theory]
    [InlineData("claude-future-9-9")]
    [InlineData("my-sonnet-custom")]
    [InlineData("opus")]
    [InlineData("claude-sonnet-3-7")]
    [InlineData("claude-opus-4-6")]
    [InlineData("claude-haiku-5-50")]
    [InlineData("claude-haiku-5-5-")]
    [InlineData("")]
    public void ModelPricing_UnknownModelIdsAreReportedUnknownAndCostedAtHighestRates(string unknownId)
    {
        CostEstimate est = ModelPricing.Estimate(
            unknownId,
            inputTokens: 4_000,
            outputTokens: 300,
            cacheWriteTokens: 4_000,
            cacheReadTokens: 80_000);

        Assert.False(est.IsPriceKnown);
        Assert.Null(est.CanonicalModelId);
        Assert.Null(est.KnownCostUsd);
        Assert.Equal(PricingTier.Unknown, est.Tier);

        // Component-wise max across the table: Input=8, CacheWrite=10, CacheRead=0.30 (Sonnet 4.6), Output=40.
        double expectedHighest = (4_000 * 8.0 + 4_000 * 10.0 + 80_000 * 0.30 + 300 * 40.0) / 1_000_000.0;
        Assert.Equal(expectedHighest, est.LimitCostUsd, precision: 9);
        Assert.Equal(expectedHighest, est.EffectiveCostUsd, precision: 9);

        // Guaranteed >= every known model for the same token mix.
        foreach (string known in new[]
                 {
                     "claude-haiku-5-5", "claude-haiku-4-5", "claude-sonnet-4-6",
                     "claude-sonnet-5-6", "claude-opus-5-6", "claude-fable-5-2"
                 })
        {
            double knownCost = ModelPricing.Estimate(known, 4_000, 300, 4_000, 80_000).EffectiveCostUsd;
            Assert.True(est.LimitCostUsd >= knownCost, $"{est.LimitCostUsd} should be >= {known} ({knownCost})");
        }
    }

    [Fact]
    public void ModelPricing_OverrideRules_ApplyOnlyToUnknownPrimaryModelAndPreserveEchoedId()
    {
        // 1. Overrides NEVER override a model in the built-in table (preserving Haiku 5.5's >100k tier).
        var knownWithOverrides = new AppSettings
        {
            Model = "claude-haiku-5-5",
            InputCostPerMillionTokens = 0.01,
            CacheWriteCostPerMillionTokens = 0.01,
            CacheReadCostPerMillionTokens = 0.01,
            OutputCostPerMillionTokens = 0.01
        };
        CostEstimate haikuBase = knownWithOverrides.EstimateCostForModel("claude-haiku-5-5", 4_000, 300, 4_000, 80_000);
        Assert.True(haikuBase.IsPriceKnown);
        Assert.Equal(PricingTier.Base, haikuBase.Tier);
        Assert.Equal(0.00185, haikuBase.KnownCostUsd!.Value, precision: 9);

        CostEstimate haikuLong = knownWithOverrides.EstimateCostForModel("claude-haiku-5-5", 4_000, 300, 4_000, 95_000);
        Assert.True(haikuLong.IsPriceKnown);
        Assert.Equal(PricingTier.LongContext, haikuLong.Tier);
        Assert.Equal(0.0100, haikuLong.KnownCostUsd!.Value, precision: 9);

        // Partial override on a known model is also ignored so table tiers stay intact.
        var knownWithPartial = new AppSettings
        {
            Model = "claude-haiku-5-5",
            OutputCostPerMillionTokens = 9.0
        };
        CostEstimate haikuPartial = knownWithPartial.EstimateCostForModel("claude-haiku-5-5-20260301", 4_000, 300, 4_000, 95_000);
        Assert.Equal(PricingTier.LongContext, haikuPartial.Tier);
        Assert.Equal(0.0100, haikuPartial.KnownCostUsd!.Value, precision: 9);

        // 2. All four overrides set on an unknown primary model -> priced cleanly as Override,
        //    even when the API echoes a different/dated ID for that unknown model.
        var customSettings = new AppSettings
        {
            Model = "claude-custom",
            InputCostPerMillionTokens = 2.0,
            CacheWriteCostPerMillionTokens = 2.5,
            CacheReadCostPerMillionTokens = 0.2,
            OutputCostPerMillionTokens = 10.0
        };
        CostEstimate echoedCustom = customSettings.EstimateCostForModel(
            requestedModelId: "claude-custom",
            inputTokens: 50_000,
            outputTokens: 1_000,
            cacheWriteTokens: 0,
            cacheReadTokens: 0,
            responseModelId: "claude-custom-20270101");
        Assert.True(echoedCustom.IsPriceKnown);
        Assert.Equal(PricingTier.Override, echoedCustom.Tier);
        Assert.Equal("claude-custom-20270101", echoedCustom.RequestedModelId);
        Assert.Null(echoedCustom.CanonicalModelId);
        Assert.Equal(0.11, echoedCustom.KnownCostUsd!.Value, precision: 9);

        // Overrides do NOT apply when pricing a different model (known OR unknown).
        CostEstimate otherKnown = customSettings.EstimateCostForModel("claude-haiku-5-5", 4_000, 300, 4_000, 80_000);
        Assert.Equal(PricingTier.Base, otherKnown.Tier);
        Assert.Equal(0.00185, otherKnown.KnownCostUsd!.Value, precision: 9);

        CostEstimate otherUnknown = customSettings.EstimateCostForModel("claude-other-unknown", 50_000, 1_000, 0, 0);
        Assert.False(otherUnknown.IsPriceKnown);
        Assert.Equal(PricingTier.Unknown, otherUnknown.Tier);
        Assert.Equal(0.44, otherUnknown.LimitCostUsd, precision: 9);

        // 3. Partial override on an unknown primary model stays "price unknown" until all four rates are supplied.
        var partialUnknown = new AppSettings
        {
            Model = "claude-future-9-9",
            OutputCostPerMillionTokens = 12.0
        };
        CostEstimate partialUnkEst = partialUnknown.EstimateCostForModel("claude-future-9-9", 4_000, 300, 4_000, 80_000);
        Assert.False(partialUnkEst.IsPriceKnown);
        Assert.Null(partialUnkEst.KnownCostUsd);
        Assert.Equal(PricingTier.Unknown, partialUnkEst.Tier);

        // 4. Negative or NaN overrides are ignored.
        var invalidOverrides = new AppSettings
        {
            Model = "claude-custom",
            InputCostPerMillionTokens = -5.0,
            CacheWriteCostPerMillionTokens = 2.5,
            CacheReadCostPerMillionTokens = 0.2,
            OutputCostPerMillionTokens = double.NaN
        };
        CostEstimate sanitized = invalidOverrides.EstimateCostForModel("claude-custom", 50_000, 1_000, 0, 0);
        Assert.False(sanitized.IsPriceKnown);
        Assert.Equal(PricingTier.Unknown, sanitized.Tier);
        Assert.Equal(0.44, sanitized.LimitCostUsd, precision: 9);
    }

    [Fact]
    public async Task EchoedUnrecognizedModel_FallsBackToRequestedTableRowAndLogsEchoedId()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-fallback-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);
            var settings = new AppSettings
            {
                Model = "claude-haiku-5-5",
                WatcherVerifyModel = "claude-haiku-5-5",
                OverlayPreviewDelayMs = 50
            };

            // Echoed ID does not resolve in the table, while requested model (claude-haiku-5-5) does.
            string agentJson = """
            {
              "id": "msg_fb_1",
              "type": "message",
              "role": "assistant",
              "model": "claude-haiku-unlisted-20270101",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "Done." } }
              ],
              "usage": {
                "input_tokens": 4000,
                "cache_creation_input_tokens": 4000,
                "cache_read_input_tokens": 95000,
                "output_tokens": 300
              }
            }
            """;

            using var client = new ClaudeAgentClient(new StubResponseHandler(_ => agentJson));
            var controller = new AgentController(
                settings,
                new FixedFrameCapture(),
                new StubUia("notepad", "Notes"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await controller.RunAsync("Fallback test", dryRun: false, IntPtr.Zero, CancellationToken.None);

            Assert.False(controller.SessionUsage.HasUnknownPrice);
            Assert.Equal(0.0100, controller.SessionUsage.EstimatedCostUsd, precision: 9);

            // Watcher path should behave identically.
            using var watcher = new ScreenWatcherService(settings, client, apiKeyProvider: () => "sk-ant-test", usageLedger: ledger);
            CostEstimate watcherEst = watcher.RecordWatcherCheckUsage(
                "claude-haiku-5-5",
                new WatcherAiCheckResult(true, "Done", 4_000, 300, 4_000, 95_000, "claude-haiku-unlisted-20270101"));
            Assert.True(watcherEst.IsPriceKnown);
            Assert.Equal("claude-haiku-5-5", watcherEst.CanonicalModelId);
            Assert.Equal(0.0100, watcherEst.KnownCostUsd!.Value, precision: 9);

            // Both ledger lines record the echoed ID under "model" and the resolved fallback under "canonicalModel".
            string[] lines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(2, lines.Length);
            foreach (string rawLine in lines)
            {
                JsonObject line = JsonNode.Parse(rawLine)!.AsObject();
                Assert.Equal("claude-haiku-unlisted-20270101", line["model"]!.GetValue<string>());
                Assert.Equal("claude-haiku-5-5", line["canonicalModel"]!.GetValue<string>());
                Assert.True(line["priceKnown"]!.GetValue<bool>());
                Assert.Equal("long_context", line["tier"]!.GetValue<string>());
                Assert.Equal(0.0100, line["costUsd"]!.GetValue<double>(), precision: 9);
            }

            // Conversely, when the echoed ID DOES resolve to a known row, the echoed ID wins over the requested ID.
            CostEstimate echoedWins = settings.EstimateCostForModel(
                requestedModelId: "claude-haiku-5-5",
                inputTokens: 4_000,
                outputTokens: 300,
                cacheWriteTokens: 4_000,
                cacheReadTokens: 80_000,
                responseModelId: "claude-sonnet-4-6-20250929");
            Assert.Equal("claude-sonnet-4-6", echoedWins.CanonicalModelId);
            Assert.Equal(0.0555, echoedWins.KnownCostUsd!.Value, precision: 9);
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public void UsageLedger_AllowsConcurrentReadWriteReaderAndBuffersOnExclusiveLock()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-lock-{Guid.NewGuid():N}.jsonl");
        try
        {
            var errors = new List<string>();
            var ledger = new UsageLedger(tempLedgerPath, onError: msg => errors.Add(msg), maxRetries: 0);
            CostEstimate est = ModelPricing.Estimate("claude-haiku-5-5", 4_000, 300, 4_000, 80_000);
            UsageLedgerEntry entry1 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 4_000, 4_000, 80_000, 300);
            UsageLedgerEntry entry2 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Watcher, est, 4_000, 4_000, 80_000, 300);
            UsageLedgerEntry entry3 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 4_000, 4_000, 80_000, 300);

            // Seed the file, then hold a shared ReadWrite reader (like an editor/tail) — Append must succeed immediately.
            ledger.Append(entry1);
            using (new FileStream(tempLedgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                ledger.Append(entry2);
            }

            Assert.Empty(errors);
            Assert.Equal(0, ledger.PendingCount);
            Assert.Equal(2, File.ReadAllLines(tempLedgerPath).Length);

            // Now hold an EXCLUSIVE lock (FileShare.None, like Excel) — Append must log, keep the entry buffered, and not throw.
            using (new FileStream(tempLedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ledger.Append(entry3);
                Assert.Single(errors);
                Assert.Equal(1, ledger.PendingCount);
            }

            // Once the lock is released, the next Append (or TryFlush) flushes the buffered entry in order without dropping it.
            ledger.Append(entry1);
            Assert.Equal(0, ledger.PendingCount);

            string[] allLines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(4, allLines.Length);
            Assert.Equal("agent", JsonNode.Parse(allLines[0])!["source"]!.GetValue<string>());
            Assert.Equal("watcher", JsonNode.Parse(allLines[1])!["source"]!.GetValue<string>());
            Assert.Equal("agent", JsonNode.Parse(allLines[2])!["source"]!.GetValue<string>());
            Assert.Equal("agent", JsonNode.Parse(allLines[3])!["source"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public async Task UsageLedger_BackgroundRetryFlushesWithoutBlockingCaller()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-bgretry-{Guid.NewGuid():N}.jsonl");
        try
        {
            var errors = new List<string>();
            var ledger = new UsageLedger(tempLedgerPath, onError: msg => errors.Add(msg), maxRetries: 6, retryDelayMs: 40);
            CostEstimate est = ModelPricing.Estimate("claude-haiku-5-5", 4_000, 300, 4_000, 80_000);
            UsageLedgerEntry entry1 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 4_000, 4_000, 80_000, 300);
            UsageLedgerEntry entry2 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Watcher, est, 4_000, 4_000, 80_000, 300);

            ledger.Append(entry1);

            // Hold exclusive lock; Append must return immediately (not sleep ~840ms for 6 retries) and schedule off-thread retry.
            using (new FileStream(tempLedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                ledger.Append(entry2);
                sw.Stop();

                Assert.True(sw.ElapsedMilliseconds < 250, $"Append blocked caller for {sw.ElapsedMilliseconds}ms");
                Assert.Single(errors);
                Assert.Equal(1, ledger.PendingCount);
            }

            // Without calling Append again, background retry should flush entry2 once the lock is released.
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (ledger.PendingCount > 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.Equal(0, ledger.PendingCount);
            string[] lines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(2, lines.Length);
            Assert.Equal("watcher", JsonNode.Parse(lines[1])!["source"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public void UsageLedger_LogsWhenBufferDropsOldestEntry()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-drop-{Guid.NewGuid():N}.jsonl");
        try
        {
            var errors = new List<string>();
            var ledger = new UsageLedger(tempLedgerPath, onError: msg => errors.Add(msg), maxRetries: 0, maxPendingLines: 2);
            CostEstimate est = ModelPricing.Estimate("claude-haiku-5-5", 4_000, 300, 4_000, 80_000);
            UsageLedgerEntry seed = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 100, 0, 0, 10);
            UsageLedgerEntry dropped = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 1_000, 0, 0, 10);
            UsageLedgerEntry kept1 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 2_000, 0, 0, 10);
            UsageLedgerEntry kept2 = UsageLedgerEntry.FromEstimate(DateTimeOffset.UtcNow, UsageRequestSource.Agent, est, 3_000, 0, 0, 10);

            ledger.Append(seed);

            using (new FileStream(tempLedgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                ledger.Append(dropped);
                ledger.Append(kept1);
                ledger.Append(kept2); // exceeds maxPendingLines=2 -> drops oldest and logs warning
                Assert.Equal(2, ledger.PendingCount);
            }

            Assert.Contains(errors, e => e.Contains("dropped oldest entry", StringComparison.OrdinalIgnoreCase));
            Assert.True(ledger.TryFlush());
            Assert.Equal(0, ledger.PendingCount);

            string[] lines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(3, lines.Length);
            Assert.Equal(100, JsonNode.Parse(lines[0])!["inputTokens"]!.GetValue<long>());
            Assert.Equal(2_000, JsonNode.Parse(lines[1])!["inputTokens"]!.GetValue<long>());
            Assert.Equal(3_000, JsonNode.Parse(lines[2])!["inputTokens"]!.GetValue<long>());
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public void UsageLedger_DefaultPathIsUnderLocalAppDataNavigatorAndOutsideAppFolder()
    {
        string defaultPath = UsageLedger.GetDefaultLedgerPath();
        string localNav = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Navigator");
        string appDir = Path.Combine(localNav, "app") + Path.DirectorySeparatorChar;

        Assert.StartsWith(localNav + Path.DirectorySeparatorChar, defaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(appDir, defaultPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentTurnAndWatcherCheck_UseOneCodePathAndMatchCostExactly()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-ledger-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);
            var settings = new AppSettings
            {
                Model = "claude-haiku-5-5",
                WatcherVerifyModel = "claude-haiku-5-5",
                OverlayPreviewDelayMs = 50
            };

            // 1. Agent turn with I=4000, W=4000, R=95000 (prompt 103,000 > 100k), O=300 on dated Haiku 5.5.
            string agentJson = """
            {
              "id": "msg_agent_1",
              "type": "message",
              "role": "assistant",
              "model": "claude-haiku-5-5-20260301",
              "stop_reason": "tool_use",
              "content": [
                { "type": "tool_use", "id": "t_done", "name": "done", "input": { "summary": "TOP_SECRET_SCREEN_TEXT_SHOULD_NOT_BE_IN_LEDGER" } }
              ],
              "usage": {
                "input_tokens": 4000,
                "cache_creation_input_tokens": 4000,
                "cache_read_input_tokens": 95000,
                "output_tokens": 300
              }
            }
            """;

            using var client = new ClaudeAgentClient(new StubResponseHandler(_ => agentJson));
            var controller = new AgentController(
                settings,
                new FixedFrameCapture(),
                new StubUia("notepad", "SECRET_WINDOW_TITLE_DO_NOT_LOG"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await controller.RunAsync("SECRET_USER_PROMPT_DO_NOT_LOG", dryRun: false, IntPtr.Zero, CancellationToken.None);
            double agentCost = controller.SessionUsage.EstimatedCostUsd;

            // 2. Watcher check with the exact same model and token counts.
            using var watcher = new ScreenWatcherService(settings, client, apiKeyProvider: () => "sk-ant-test", usageLedger: ledger);
            var watcherResult = new WatcherAiCheckResult(
                Triggered: true,
                Summary: "SECRET_WATCHER_SUMMARY_DO_NOT_LOG",
                InputTokens: 4_000,
                OutputTokens: 300,
                CacheCreationInputTokens: 4_000,
                CacheReadInputTokens: 95_000,
                ResponseModel: "claude-haiku-5-5-20260301");
            CostEstimate watcherEstimate = watcher.RecordWatcherCheckUsage("claude-haiku-5-5", watcherResult);

            Assert.Equal(0.0100, agentCost, precision: 9);
            Assert.Equal(agentCost, watcherEstimate.EffectiveCostUsd, precision: 9);
            Assert.Equal(PricingTier.LongContext, watcherEstimate.Tier);

            // 3. Verify ledger has exactly 2 lines (agent + watcher) and zero prompt/screen/window/summary text.
            string rawLedger = File.ReadAllText(tempLedgerPath);
            Assert.DoesNotContain("SECRET_USER_PROMPT", rawLedger);
            Assert.DoesNotContain("SECRET_WINDOW_TITLE", rawLedger);
            Assert.DoesNotContain("SECRET_SCREEN_TEXT", rawLedger);
            Assert.DoesNotContain("SECRET_WATCHER_SUMMARY", rawLedger);

            string[] lines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(2, lines.Length);

            JsonObject line1 = JsonNode.Parse(lines[0])!.AsObject();
            Assert.Equal("agent", line1["source"]!.GetValue<string>());
            Assert.Equal("claude-haiku-5-5-20260301", line1["model"]!.GetValue<string>());
            Assert.Equal("claude-haiku-5-5", line1["canonicalModel"]!.GetValue<string>());
            Assert.Equal(4_000, line1["inputTokens"]!.GetValue<long>());
            Assert.Equal(4_000, line1["cacheWriteTokens"]!.GetValue<long>());
            Assert.Equal(95_000, line1["cacheReadTokens"]!.GetValue<long>());
            Assert.Equal(300, line1["outputTokens"]!.GetValue<long>());
            Assert.Equal("long_context", line1["tier"]!.GetValue<string>());
            Assert.Equal(0.0100, line1["costUsd"]!.GetValue<double>(), precision: 9);
            Assert.True(line1["priceKnown"]!.GetValue<bool>());
            Assert.False(line1["interrupted"]!.GetValue<bool>());
            Assert.True(DateTimeOffset.TryParse(line1["utc"]!.GetValue<string>(), out var parsedUtc));
            Assert.Equal(TimeSpan.Zero, parsedUtc.Offset);

            JsonObject line2 = JsonNode.Parse(lines[1])!.AsObject();
            Assert.Equal("watcher", line2["source"]!.GetValue<string>());
            Assert.Equal(line1["costUsd"]!.GetValue<double>(), line2["costUsd"]!.GetValue<double>(), precision: 9);
            Assert.Equal("long_context", line2["tier"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public async Task Haiku55Tiering_IsEvaluatedPerRequestNotFromRunningTotals()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-tier-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);
            int turn = 0;
            var handler = new StubResponseHandler(_ =>
            {
                turn++;
                return turn switch
                {
                    // Turn 1: prompt = 88,000 (<= 100,000) -> base tier ($0.00185)
                    1 => """
                    {
                      "id": "m1", "type": "message", "role": "assistant", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "t1", "name": "wait", "input": { "ms": 100 } }],
                      "usage": { "input_tokens": 4000, "cache_creation_input_tokens": 4000, "cache_read_input_tokens": 80000, "output_tokens": 300 }
                    }
                    """,
                    // Turn 2: prompt = 103,000 (> 100,000) -> long_context tier ($0.0100)
                    2 => """
                    {
                      "id": "m2", "type": "message", "role": "assistant", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "t2", "name": "wait", "input": { "ms": 100 } }],
                      "usage": { "input_tokens": 4000, "cache_creation_input_tokens": 4000, "cache_read_input_tokens": 95000, "output_tokens": 300 }
                    }
                    """,
                    // Turn 3: context edited back down to prompt = 88,000 -> base tier again ($0.00185)
                    _ => """
                    {
                      "id": "m3", "type": "message", "role": "assistant", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "t3", "name": "done", "input": { "summary": "Done." } }],
                      "usage": { "input_tokens": 4000, "cache_creation_input_tokens": 4000, "cache_read_input_tokens": 80000, "output_tokens": 300 }
                    }
                    """
                };
            });

            using var client = new ClaudeAgentClient(handler);
            var controller = new AgentController(
                new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
                new FixedFrameCapture(),
                new StubUia("notepad", "Notes"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await controller.RunAsync("Test tiering", dryRun: false, IntPtr.Zero, CancellationToken.None);

            Assert.Equal(0.00185 + 0.0100 + 0.00185, controller.SessionUsage.EstimatedCostUsd, precision: 9);

            string[] lines = File.ReadAllLines(tempLedgerPath);
            Assert.Equal(3, lines.Length);
            Assert.Equal("base", JsonNode.Parse(lines[0])!["tier"]!.GetValue<string>());
            Assert.Equal("long_context", JsonNode.Parse(lines[1])!["tier"]!.GetValue<string>());
            Assert.Equal("base", JsonNode.Parse(lines[2])!["tier"]!.GetValue<string>());
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public async Task UnknownModel_StopsAtMaxCostConservativelyAndReportsPriceUnknown()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-unk-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);
            int calls = 0;
            var handler = new StubResponseHandler(_ =>
            {
                calls++;
                return """
                {
                  "id": "m_unk", "type": "message", "role": "assistant", "model": "claude-unknown-9-9", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "wait", "input": { "ms": 100 } }],
                  "usage": { "input_tokens": 50000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 1000 }
                }
                """;
            });

            // At highest table rates ($8/M in + $40/M out), one turn is $0.40 + $0.04 = $0.44 >= $0.40 cap -> stops before turn 2!
            using var client = new ClaudeAgentClient(handler);
            var controller = new AgentController(
                new AppSettings { Model = "claude-unknown-9-9", MaxCostUsd = 0.40, MaxTurns = 5, OverlayPreviewDelayMs = 50 },
                new FixedFrameCapture(),
                new StubUia("notepad", "Notes"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await controller.RunAsync("Run on unknown model", dryRun: false, IntPtr.Zero, CancellationToken.None);

            Assert.Equal(1, calls);
            Assert.True(controller.SessionUsage.HasUnknownPrice);
            Assert.Equal(0.44, controller.SessionUsage.EstimatedCostUsd, precision: 6);
            Assert.Equal("price unknown", MainWindow.FormatSessionSpend(controller.SessionUsage));

            JsonObject entry = JsonNode.Parse(File.ReadAllLines(tempLedgerPath).Single())!.AsObject();
            Assert.False(entry["priceKnown"]!.GetValue<bool>());
            Assert.Equal("unknown", entry["tier"]!.GetValue<string>());
            Assert.Null(entry["costUsd"]);
            Assert.Equal(0.44, entry["limitCostUsd"]!.GetValue<double>(), precision: 6);
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public async Task InterruptedSseStream_StillRecordsReportedUsageAndWritesLedgerLine()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-int-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);

            // SSE stream that sends message_start + a delta with tokens, then disconnects abruptly before message_stop!
            string truncatedSse =
                "event: message_start\n" +
                "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_trunc\",\"model\":\"claude-haiku-5-5-20260301\",\"usage\":{\"input_tokens\":4000,\"cache_creation_input_tokens\":4000,\"cache_read_input_tokens\":80000,\"output_tokens\":10}}}\n\n" +
                "event: content_block_start\n" +
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Working...\"}}\n\n" +
                "event: message_delta\n" +
                "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":300}}\n\n";

            var handler = new SseStubHandler(truncatedSse);
            using var client = new ClaudeAgentClient(handler);
            var controller = new AgentController(
                new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
                new FixedFrameCapture(),
                new StubUia("notepad", "Notes"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await Assert.ThrowsAsync<IOException>(() =>
                controller.RunAsync("Interrupted run", dryRun: false, IntPtr.Zero, CancellationToken.None));

            // Usage reported before the abrupt EOF MUST be recorded in session totals and the ledger.
            Assert.Equal(4_000, controller.SessionUsage.InputTokens);
            Assert.Equal(4_000, controller.SessionUsage.CacheCreationInputTokens);
            Assert.Equal(80_000, controller.SessionUsage.CacheReadInputTokens);
            Assert.Equal(300, controller.SessionUsage.OutputTokens);
            Assert.Equal(0.00185, controller.SessionUsage.EstimatedCostUsd, precision: 9);

            JsonObject entry = JsonNode.Parse(File.ReadAllLines(tempLedgerPath).Single())!.AsObject();
            Assert.Equal("agent", entry["source"]!.GetValue<string>());
            Assert.True(entry["interrupted"]!.GetValue<bool>());
            Assert.False(entry["outputEstimated"]!.GetValue<bool>());
            Assert.Equal(0.00185, entry["costUsd"]!.GetValue<double>(), precision: 9);
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public async Task CancelledSseStream_EstimatesOutputFromStreamedContentWhenMessageDeltaNeverArrived()
    {
        string tempLedgerPath = Path.Combine(Path.GetTempPath(), $"nav-cancel-{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new UsageLedger(tempLedgerPath);
            using var cts = new CancellationTokenSource();

            // Realistic Anthropic SSE: message_start has placeholder output_tokens=1, while real output arrives
            // via content_block_delta (here 300 thinking + 300 text + 300 tool JSON = 900 chars -> 300 est. tokens at ~3 chars/token)
            // before cancellation cuts off the stream prior to message_delta.
            string thinking300 = new('t', 300);
            string text300 = new('a', 300);
            string json300 = new('j', 300);
            string firstChunk =
                "event: message_start\n" +
                "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_c\",\"model\":\"claude-sonnet-5-6-20260401\",\"usage\":{\"input_tokens\":4000,\"cache_creation_input_tokens\":4000,\"cache_read_input_tokens\":80000,\"output_tokens\":1}}}\n\n" +
                "event: content_block_start\n" +
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n" +
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"" + thinking300 + "\"}}\n\n" +
                "event: content_block_start\n" +
                "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n" +
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"text_delta\",\"text\":\"" + text300 + "\"}}\n\n" +
                "event: content_block_start\n" +
                "data: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"render_artifact\"}}\n\n" +
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"" + json300 + "\"}}\n\n";

            var handler = new CancelAfterFirstChunkSseHandler(firstChunk, cts);
            using var client = new ClaudeAgentClient(handler);
            var controller = new AgentController(
                new AppSettings { Model = "claude-sonnet-5-6", OverlayPreviewDelayMs = 50 },
                new FixedFrameCapture(),
                new StubUia("notepad", "Notes"),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe(),
                usageLedger: ledger);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                controller.RunAsync("Cancelled mid-stream", dryRun: false, IntPtr.Zero, cts.Token));

            Assert.Equal(300, controller.SessionUsage.OutputTokens);
            Assert.Equal(0.029, controller.SessionUsage.EstimatedCostUsd, precision: 9);

            JsonObject entry = JsonNode.Parse(File.ReadAllLines(tempLedgerPath).Single())!.AsObject();
            Assert.Equal("agent", entry["source"]!.GetValue<string>());
            Assert.Equal("claude-sonnet-5-6", entry["canonicalModel"]!.GetValue<string>());
            Assert.Equal(300, entry["outputTokens"]!.GetValue<long>());
            Assert.True(entry["interrupted"]!.GetValue<bool>());
            Assert.True(entry["outputEstimated"]!.GetValue<bool>());
            Assert.Equal(0.029, entry["costUsd"]!.GetValue<double>(), precision: 9);
        }
        finally
        {
            if (File.Exists(tempLedgerPath)) File.Delete(tempLedgerPath);
        }
    }

    [Fact]
    public void FormatSessionSpend_ShowsMixedKnownAndUnknownClearly()
    {
        var knownOnly = TokenUsageSnapshot.Zero.Add(4_000, 300, 4_000, 80_000, 0.00185, isPriceKnown: true, knownCostUsd: 0.00185);
        Assert.Equal("$0.0019", MainWindow.FormatSessionSpend(knownOnly));

        var mixed = knownOnly.Add(4_000, 300, 0, 0, 0.044, isPriceKnown: false, knownCostUsd: null);
        Assert.Equal("$0.0019 + price unknown", MainWindow.FormatSessionSpend(mixed));
    }

    private sealed class SseStubHandler(string sseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(resp);
        }
    }

    private sealed class CancelAfterFirstChunkSseHandler(string firstChunk, CancellationTokenSource cts) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var stream = new CancelOnSecondReadStream(Encoding.UTF8.GetBytes(firstChunk), cts);
            var content = new StreamContent(stream);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class CancelOnSecondReadStream(byte[] firstBytes, CancellationTokenSource cts) : Stream
        {
            private int _offset;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (_offset < firstBytes.Length)
                {
                    int n = Math.Min(buffer.Length, firstBytes.Length - _offset);
                    firstBytes.AsMemory(_offset, n).CopyTo(buffer);
                    _offset += n;
                    return n;
                }

                // Cancel once the reader finishes parsing message_start and asks for the next chunk.
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
        }
    }

    private sealed class FixedProbe : IWindowProbe
    {
        private static readonly WindowProbeInfo Notepad = new(new IntPtr(101), "notepad", "Notepad", "Notes", false, false);
        public WindowProbeInfo GetForeground() => Notepad;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => Notepad;
    }

    private sealed class StubUia(string process, string title) : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = process, WindowTitle = title, Elements = [] });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, "", "", false, IntPtr.Zero, "Not found"));
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect clickedLivePhysicalBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(new FocusedUiSummary { ControlType = "Edit", Name = "Editor", IsEditable = true });
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, "Pane", "", Rect.Empty, false));
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }
}
