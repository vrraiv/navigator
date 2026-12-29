using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Input;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase3SettingsWindowTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "navigator-phase3-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup races.
        }
    }

    private static UsageLedgerEntry MakeEntry(
        string model,
        long inputTokens,
        long cacheWriteTokens,
        long cacheReadTokens,
        long outputTokens,
        UsageRequestSource source = UsageRequestSource.Agent,
        bool interrupted = false,
        bool outputEstimated = false)
    {
        CostEstimate est = ModelPricing.Estimate(model, inputTokens, outputTokens, cacheWriteTokens, cacheReadTokens);
        return UsageLedgerEntry.FromEstimate(
            DateTimeOffset.UtcNow,
            source,
            est,
            inputTokens,
            cacheWriteTokens,
            cacheReadTokens,
            outputTokens,
            interrupted: interrupted,
            outputEstimated: outputEstimated);
    }

    // -------------------------------------------------------------------------
    // 1. Model plain names & TurnCostEstimator estimate text
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("claude-haiku-5-5", "Claude Haiku 5.5")]
    [InlineData("claude-haiku-4-5", "Claude Haiku 4.5")]
    [InlineData("claude-sonnet-4-6", "Claude Sonnet 4.6")]
    [InlineData("claude-sonnet-5-6", "Claude Sonnet 5.6")]
    [InlineData("claude-opus-5-6", "Claude Opus 5.6")]
    [InlineData("claude-fable-5-2", "Claude Fable 5.2")]
    [InlineData("claude-haiku-5-5-20260301", "Claude Haiku 5.5 (20260301)")]
    [InlineData("claude-custom-preview", "claude-custom-preview")]
    public void ModelPricing_FormatPlainName_FormatsKnownDatedAndUnknownIds(string modelId, string expected)
    {
        Assert.Equal(expected, ModelPricing.FormatPlainName(modelId));
    }

    [Fact]
    public void TurnCostEstimator_DirectModelHistory_MatchesPlanFormatAndExcludesWatchersAndInterrupted()
    {
        // Construct an agent turn whose exact Haiku 5.5 cost is $0.0009:
        // 4,000 input ($0.0004) + 2,000 cache write ($0.00025) + 15,000 cache read ($0.00015) + 200 output ($0.0001) = $0.0009
        var exactNineHundredthsCent = MakeEntry("claude-haiku-5-5", 4_000, 2_000, 15_000, 200);
        Assert.Equal(0.0009, exactNineHundredthsCent.CostUsd!.Value, precision: 8);

        // Add a huge watcher turn, an interrupted turn, and an outputEstimated turn — ALL must be ignored.
        var watcherTurn = MakeEntry("claude-haiku-5-5", 90_000, 0, 0, 10_000, source: UsageRequestSource.Watcher);
        var interruptedTurn = MakeEntry("claude-haiku-5-5", 90_000, 0, 0, 10_000, interrupted: true);
        var estimatedTurn = MakeEntry("claude-haiku-5-5", 90_000, 0, 0, 10_000, outputEstimated: true);

        var estimator = TurnCostEstimator.FromEntries([exactNineHundredthsCent, exactNineHundredthsCent, watcherTurn, interruptedTurn, estimatedTurn]);
        Assert.Equal(2, estimator.RecordedAgentTurnCount);

        RunLengthCostEstimate est100 = estimator.EstimateForModel("claude-haiku-5-5", 100);
        Assert.Equal(EstimateBasis.DirectModelHistory, est100.Basis);
        Assert.Equal(2, est100.SampleTurns);
        Assert.Equal("about $0.09 for 100 turns on this model", est100.Text);
        Assert.Contains("2 recorded turns on Claude Haiku 5.5", est100.BasisNote, StringComparison.Ordinal);

        RunLengthCostEstimate est35 = estimator.EstimateForModel("claude-haiku-5-5", 35);
        Assert.Equal("about $0.03 for 35 turns on this model", est35.Text);

        RunLengthCostEstimate est5 = estimator.EstimateForModel("claude-haiku-5-5", 5);
        Assert.Equal("under $0.01 for 5 turns on this model", est5.Text);
    }

    [Fact]
    public void TurnCostEstimator_RepricesMeasuredAgentTurnsWhenSelectedModelHasNoDirectHistory()
    {
        // Only Haiku 5.5 turns exist in the ledger: 4,000 in, 4,000 write, 80,000 read, 300 out.
        // At Sonnet 5.6 rates ($2 / $2.50 / $0.10 / $10 per M), that turn costs $0.029 exactly.
        // At Opus 5.6 rates ($4 / $5.00 / $0.20 / $20 per M), that turn costs $0.058 exactly.
        var haikuTurn = MakeEntry("claude-haiku-5-5", 4_000, 4_000, 80_000, 300);
        var estimator = TurnCostEstimator.FromEntries([haikuTurn]);

        RunLengthCostEstimate sonnetEst = estimator.EstimateForModel("claude-sonnet-5-6", 100);
        Assert.Equal(EstimateBasis.RepricedFromRecentUsage, sonnetEst.Basis);
        Assert.Equal(1, sonnetEst.SampleTurns);
        Assert.Equal("about $2.90 for 100 turns on this model", sonnetEst.Text);
        Assert.Contains("Estimated from 1 recent turn at Claude Sonnet 5.6 rates", sonnetEst.BasisNote, StringComparison.Ordinal);

        RunLengthCostEstimate opusEst = estimator.EstimateForModel("claude-opus-5-6", 100);
        Assert.Equal(EstimateBasis.RepricedFromRecentUsage, opusEst.Basis);
        Assert.Equal("about $5.80 for 100 turns on this model", opusEst.Text);
    }

    [Fact]
    public void TurnCostEstimator_EmptyLedgerAndUnknownModel_ReportHonestStatusText()
    {
        RunLengthCostEstimate noHistory = TurnCostEstimator.Empty.EstimateForModel("claude-haiku-5-5", 100);
        Assert.Equal(EstimateBasis.NoUsageHistory, noHistory.Basis);
        Assert.Equal("no usage history yet", noHistory.Text);
        Assert.Null(noHistory.EstimatedCostUsd);

        var estimator = TurnCostEstimator.FromEntries([MakeEntry("claude-haiku-5-5", 4_000, 2_000, 20_000, 200)]);
        RunLengthCostEstimate unknown = estimator.EstimateForModel("claude-mystery-9", 100);
        Assert.Equal(EstimateBasis.PriceUnknown, unknown.Basis);
        Assert.Equal("price unknown for this model", unknown.Text);
        Assert.Null(unknown.EstimatedCostUsd);

        // If all four rate overrides are set for that custom primary model, it IS priced honestly.
        var settingsWithOverrides = new AppSettings
        {
            Model = "claude-mystery-9",
            InputCostPerMillionTokens = 1.0,
            CacheWriteCostPerMillionTokens = 1.0,
            CacheReadCostPerMillionTokens = 0.1,
            OutputCostPerMillionTokens = 5.0
        };
        RunLengthCostEstimate overridden = estimator.EstimateForModel("claude-mystery-9", 100, settingsWithOverrides);
        Assert.Equal(EstimateBasis.RepricedFromRecentUsage, overridden.Basis);
        Assert.StartsWith("about $", overridden.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void TurnCostEstimator_LoadFromFile_SkipsMalformedLinesAndWindowsToRecentTurns()
    {
        string dir = CreateTempDir();
        try
        {
            string ledgerPath = Path.Combine(dir, "usage-ledger.jsonl");
            var oldExpensive = MakeEntry("claude-haiku-5-5", 50_000, 0, 0, 5_000);
            var recentCheap = MakeEntry("claude-haiku-5-5", 4_000, 2_000, 15_000, 200); // $0.0009

            File.WriteAllLines(ledgerPath,
            [
                JsonSerializer.Serialize(oldExpensive),
                "not valid json {{{",
                "",
                JsonSerializer.Serialize(recentCheap),
                JsonSerializer.Serialize(recentCheap)
            ]);

            var estimator = TurnCostEstimator.LoadFromFile(ledgerPath, maxRecentTurns: 2);
            Assert.Equal(2, estimator.RecordedAgentTurnCount);

            RunLengthCostEstimate est = estimator.EstimateForModel("claude-haiku-5-5", 100);
            Assert.Equal("about $0.09 for 100 turns on this model", est.Text);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    // -------------------------------------------------------------------------
    // 2. SettingsFormState: what is saved for each control, validation & exclusions
    // -------------------------------------------------------------------------

    [Fact]
    public void SettingsFormState_SaveToStore_PersistsEveryControlAndLeavesSafeguardsUntouched()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """
            {
              "Model": "claude-haiku-5-5",
              "Effort": "medium",
              "MaxTurns": 35,
              "MaxCostUsd": 1.00,
              "MaxSessionCostUsd": 3.00,
              "MaxDailyCostUsd": 5.00,
              "ApprovalTimeoutSeconds": 0,
              "SendGuardTimeoutSeconds": 180,
              "PushToTalkHotkey": "RightAlt",
              "ToggleWindowHotkey": "Ctrl+Alt+Space",
              "RegionSelectHotkey": "Ctrl+Alt+S",
              "ClearAnnotationsHotkey": "Ctrl+Shift+C",
              "GateMessagingSend": true,
              "GateConsequentialClicks": true
            }
            """);

            var store = new UserSettingsStore(basePath, userPath, ensureUserFileExists: true);
            var draft = new SettingsDraft(
                StartingModelId: "claude-sonnet-5-6",
                MaxTurns: 100,
                Effort: "high",
                MaxCostUsdText: "$2.50",
                MaxSessionCostUsdText: "7.50",
                MaxDailyCostUsdText: "15.00",
                ApprovalTimeoutSeconds: 60,
                SendGuardTimeoutSeconds: 300,
                PushToTalkHotkey: "RightCtrl",
                ToggleWindowHotkey: "ctrl+alt+n",
                RegionSelectHotkey: "ctrl+alt+r",
                ClearAnnotationsHotkey: "ctrl+shift+x");

            SettingsSaveResult res = SettingsFormState.SaveToStore(store, draft);
            Assert.True(res.Saved, res.ErrorMessage);
            Assert.NotNull(res.UpdatedSettings);

            // Reload from disk with a fresh store to prove persistence across restarts.
            var reloadedStore = new UserSettingsStore(basePath, userPath);
            AppSettings saved = reloadedStore.Current;

            Assert.Equal("claude-sonnet-5-6", saved.Model);
            Assert.Equal(100, saved.MaxTurns);
            Assert.Equal("high", saved.Effort);
            Assert.Equal(2.50, saved.MaxCostUsd, precision: 4);
            Assert.Equal(7.50, saved.MaxSessionCostUsd, precision: 4);
            Assert.Equal(15.00, saved.MaxDailyCostUsd, precision: 4);
            Assert.Equal(60, saved.ApprovalTimeoutSeconds);
            Assert.Equal(300, saved.SendGuardTimeoutSeconds);
            Assert.Equal("RightCtrl", saved.PushToTalkHotkey);
            Assert.Equal("Ctrl+Alt+N", saved.ToggleWindowHotkey);
            Assert.Equal("Ctrl+Alt+R", saved.RegionSelectHotkey);
            Assert.Equal("Ctrl+Shift+X", saved.ClearAnnotationsHotkey);

            // Safeguards remain untouched and are NOT written to user-settings.json.
            Assert.True(saved.GateMessagingSend);
            Assert.True(saved.GateConsequentialClicks);
            string rawJson = File.ReadAllText(userPath);
            Assert.DoesNotContain("GateMessagingSend", rawJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("GateConsequentialClicks", rawJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void SettingsFormState_AndSettingsWindowXaml_ExcludeSafeguardSwitchesCompletely()
    {
        // Neither SettingsDraft nor ValidatedSettingsUpdate exposes GateMessagingSend or GateConsequentialClicks.
        var draftProps = typeof(SettingsDraft).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var updateProps = typeof(ValidatedSettingsUpdate).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.DoesNotContain(nameof(AppSettings.GateMessagingSend), draftProps);
        Assert.DoesNotContain(nameof(AppSettings.GateConsequentialClicks), draftProps);
        Assert.DoesNotContain(nameof(AppSettings.GateMessagingSend), updateProps);
        Assert.DoesNotContain(nameof(AppSettings.GateConsequentialClicks), updateProps);

        // Verify the XAML source itself has no safeguard toggles either.
        string xamlPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "SkydiveWin", "SettingsWindow.xaml"));
        if (File.Exists(xamlPath))
        {
            string xaml = File.ReadAllText(xamlPath);
            Assert.DoesNotContain("GateMessagingSend", xaml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("GateConsequentialClicks", xaml, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void SettingsFormState_PreservesHandEditedCustomValuesWhenEditingUnrelatedField()
    {
        var existing = new AppSettings
        {
            Model = "claude-sonnet-4-6",
            MaxTurns = 60,
            ApprovalTimeoutSeconds = 45,
            SendGuardTimeoutSeconds = 90,
            PushToTalkHotkey = "F10"
        };

        var models = SettingsFormState.GetStartingModelOptions(existing.Model);
        Assert.Contains(models, m => m.ModelId == "claude-sonnet-4-6" && m.DisplayName == "Claude Sonnet 4.6");

        var runLengths = SettingsFormState.GetRunLengthOptions(existing.MaxTurns);
        Assert.Contains(runLengths, r => r.Turns == 60 && r.IsCustom && r.DisplayLabel == "Custom (60 turns)");

        var timeouts = SettingsFormState.GetTimeoutOptions(existing.ApprovalTimeoutSeconds);
        Assert.Contains(timeouts, t => t.Seconds == 45 && t.IsCustom && t.Label == "45 seconds");

        var ptts = SettingsFormState.GetPushToTalkOptions(existing.PushToTalkHotkey);
        Assert.Contains(ptts, p => p.Value == "F10" && p.IsCustom);

        // Change only Effort via FromSettings -> Validate -> ApplyTo; all custom values stay intact.
        SettingsDraft edited = SettingsFormState.FromSettings(existing) with { Effort = "low" };
        SettingsValidationResult val = SettingsFormState.Validate(edited);
        Assert.True(val.IsValid, val.ErrorMessage);

        AppSettings target = existing.Clone();
        val.Update!.ApplyTo(target);
        Assert.Equal("low", target.Effort);
        Assert.Equal("claude-sonnet-4-6", target.Model);
        Assert.Equal(60, target.MaxTurns);
        Assert.Equal(45, target.ApprovalTimeoutSeconds);
        Assert.Equal(90, target.SendGuardTimeoutSeconds);
        Assert.Equal("F10", target.PushToTalkHotkey);
    }

    [Theory]
    [InlineData("0", "3.00", "5.00", "Per-request")]
    [InlineData("0,50", "3.00", "5.00", "Per-request")]
    [InlineData("2,50", "3.00", "5.00", "Per-request")]
    [InlineData("50.01", "3.00", "5.00", "Per-request")]
    [InlineData("abc", "3.00", "5.00", "Per-request")]
    [InlineData("1.00", "-1", "5.00", "Per-session")]
    [InlineData("1.00", "3,50", "5.00", "Per-session")]
    [InlineData("1.00", "100.01", "5.00", "Per-session")]
    [InlineData("1.00", "3.00", "0", "Per-day")]
    [InlineData("1.00", "3.00", "2,50", "Per-day")]
    [InlineData("1.00", "3.00", "250.01", "Per-day")]
    public void SettingsFormState_Validate_RejectsOutOfRangeOrMalformedSpendLimits(
        string req, string sess, string day, string expectedField)
    {
        SettingsDraft draft = SettingsFormState.FromSettings(new AppSettings()) with
        {
            MaxCostUsdText = req,
            MaxSessionCostUsdText = sess,
            MaxDailyCostUsdText = day
        };

        SettingsValidationResult res = SettingsFormState.Validate(draft);
        Assert.False(res.IsValid);
        Assert.Contains(expectedField, res.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("RightAlt", "Space", "Ctrl+Alt+S", "Ctrl+Shift+C", "Ctrl, Alt, or Win")]
    [InlineData("RightAlt", "Shift+C", "Ctrl+Alt+S", "Ctrl+Shift+C", "Shift alone")]
    [InlineData("RightAlt", "Ctrl+Alt+999", "Ctrl+Alt+S", "Ctrl+Shift+C", "Ctrl, Alt, or Win")]
    [InlineData("RightAlt", "Ctrl+Shift+Esc", "Ctrl+Alt+S", "Ctrl+Shift+C", "Esc")]
    [InlineData("RightAlt", "Ctrl+Alt+Shift+Esc", "Ctrl+Alt+S", "Ctrl+Shift+C", "Esc")]
    [InlineData("RightAlt", "Ctrl+Alt+Space", "Ctrl+Alt+S", "Alt+Esc", "Esc")]
    [InlineData("RightAlt", "Ctrl+Alt+Space", "Ctrl+Shift+Y", "Ctrl+Shift+C", "reserved")]
    [InlineData("RightAlt", "Ctrl+Alt+Shift+Y", "Ctrl+Alt+S", "Ctrl+Shift+C", "reserved")]
    [InlineData("RightAlt", "Ctrl+Alt+Space", "Ctrl+Alt+S", "Ctrl+Shift+N", "reserved")]
    [InlineData("RightAlt", "Ctrl+Alt+Space", "Ctrl+Alt+Shift+N", "Ctrl+Shift+C", "reserved")]
    [InlineData("F9", "Ctrl+Alt+F9", "Ctrl+Alt+S", "Ctrl+Shift+C", "Push to talk")]
    [InlineData("RightAlt", "Ctrl+Alt+S", "Alt+Ctrl+S", "Ctrl+Shift+C", "same shortcut")]
    [InlineData("RightAlt", "Ctrl+Alt+Space", "Ctrl+Shift+C", "Shift+Ctrl+C", "same shortcut")]
    public void SettingsFormState_Validate_RejectsInvalidReservedOrDuplicateHotkeys(
        string ptt, string toggle, string region, string clear, string expectedReason)
    {
        SettingsDraft draft = SettingsFormState.FromSettings(new AppSettings()) with
        {
            PushToTalkHotkey = ptt,
            ToggleWindowHotkey = toggle,
            RegionSelectHotkey = region,
            ClearAnnotationsHotkey = clear
        };

        SettingsValidationResult res = SettingsFormState.Validate(draft);
        Assert.False(res.IsValid);
        Assert.Contains(expectedReason, res.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsFormState_FormatCapturedChord_DigitsAndLiveKillSwitchRebinding_WorkCleanly()
    {
        Assert.Equal("Ctrl+Alt+N", SettingsFormState.FormatCapturedChord(ModifierKeys.Control | ModifierKeys.Alt, Key.N));
        Assert.Equal("Ctrl+Alt+5", SettingsFormState.FormatCapturedChord(ModifierKeys.Control | ModifierKeys.Alt, Key.D5));
        Assert.Equal("Alt+Space", SettingsFormState.FormatCapturedChord(ModifierKeys.Alt, Key.System, Key.Space));
        Assert.Null(SettingsFormState.FormatCapturedChord(ModifierKeys.Shift, Key.C));
        Assert.Null(SettingsFormState.FormatCapturedChord(ModifierKeys.Control, Key.LeftCtrl));
        Assert.Null(SettingsFormState.FormatCapturedChord(ModifierKeys.None, Key.A));

        // Digit chords must stay digits (never Enum.TryParse<Key>("5") -> Key.Clear!).
        SettingsDraft digitDraft = SettingsFormState.FromSettings(new AppSettings()) with
        {
            ToggleWindowHotkey = "ctrl+alt+5"
        };
        SettingsValidationResult digitVal = SettingsFormState.Validate(digitDraft);
        Assert.True(digitVal.IsValid, digitVal.ErrorMessage);
        Assert.Equal("Ctrl+Alt+5", digitVal.Update!.ToggleWindowHotkey);

        Assert.True(TrayIconService.TryParseHotKey("Ctrl+Alt+5", out uint mods, out uint vk));
        Assert.True(mods != 0 && vk == (uint)KeyInterop.VirtualKeyFromKey(Key.D5));
        Assert.False(TrayIconService.TryParseHotKey("Ctrl+Alt+999", out _, out _));

        using var ks = new KillSwitchService("RightAlt", "Ctrl+Shift+C");
        uint initialPtt = ks.PushToTalkVirtualKey;
        uint initialClearVk = ks.ClearAnnotationsVirtualKey;

        ks.SetPushToTalkHotkey("RightCtrl");
        Assert.NotEqual(initialPtt, ks.PushToTalkVirtualKey);
        Assert.True(ks.SetClearAnnotationsHotkey("Ctrl+Alt+X"));
        Assert.NotEqual(initialClearVk, ks.ClearAnnotationsVirtualKey);
    }

    [Fact]
    public void HandEditedUnsafeOrCollidingHotkeysInUserSettings_AreSanitizedToSafeDefaults()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5" }""");

            // Shift-only toggle, Esc clear chord, and Ctrl+Alt+Shift+Y region chord must all fall back to safe defaults.
            File.WriteAllText(userPath, """
            {
              "PushToTalkHotkey": "F9",
              "ToggleWindowHotkey": "Shift+C",
              "RegionSelectHotkey": "Ctrl+Alt+Shift+Y",
              "ClearAnnotationsHotkey": "Alt+Esc"
            }
            """);

            AppSettings loaded = new UserSettingsStore(basePath, userPath).Current;
            Assert.Equal("F9", loaded.PushToTalkHotkey);
            Assert.Equal("Ctrl+Alt+Space", loaded.ToggleWindowHotkey);
            Assert.Equal("Ctrl+Alt+S", loaded.RegionSelectHotkey);
            Assert.Equal("Ctrl+Shift+C", loaded.ClearAnnotationsHotkey);

            // PTT collision & duplicate chords edited by hand are also sanitized safely.
            File.WriteAllText(userPath, """
            {
              "PushToTalkHotkey": "F9",
              "ToggleWindowHotkey": "Ctrl+Alt+F9",
              "RegionSelectHotkey": "Ctrl+Alt+Space",
              "ClearAnnotationsHotkey": "Alt+Ctrl+Space"
            }
            """);

            AppSettings loaded2 = new UserSettingsStore(basePath, userPath).Current;
            Assert.Equal("Ctrl+Alt+Space", loaded2.ToggleWindowHotkey);
            Assert.Equal("Ctrl+Alt+S", loaded2.RegionSelectHotkey);
            Assert.Equal("Ctrl+Shift+C", loaded2.ClearAnnotationsHotkey);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void ModelEscalation_NeverDowngradesFromStrongerStartingModel_AndDefaultsToSonnet56()
    {
        Assert.Equal("claude-sonnet-5-6", new AppSettings().EscalationModel);
        Assert.Equal("Claude Sonnet 5.6", ModelEscalationTracker.FormatFriendlyModelName("claude-sonnet-5-6"));
        Assert.Equal("Claude Sonnet 4.6", ModelEscalationTracker.FormatFriendlyModelName("claude-sonnet-4-6"));

        static ModelEscalationTracker StalledTracker(string startingModel)
        {
            var t = new ModelEscalationTracker(startingModel);
            for (int i = 0; i < 3; i++)
            {
                t.RecordTurnOutcome(hadErrorOrTruncation: true, hadMeaningfulProgress: false, $"err {i}");
            }
            return t;
        }

        // Upgrading to a higher-ranked model is offered.
        Assert.True(StalledTracker("claude-haiku-5-5").ShouldOfferEscalation(true, "claude-sonnet-5-6", 3));
        Assert.True(StalledTracker("claude-sonnet-5-6").ShouldOfferEscalation(true, "claude-opus-5-6", 3));
        Assert.True(StalledTracker("claude-opus-5-6").ShouldOfferEscalation(true, "claude-fable-5-2", 3));

        // Same or weaker/older models are never offered.
        Assert.False(StalledTracker("claude-sonnet-5-6").ShouldOfferEscalation(true, "claude-sonnet-4-6", 3));
        Assert.False(StalledTracker("claude-sonnet-5-6").ShouldOfferEscalation(true, "claude-sonnet-5-6-20260301", 3));
        Assert.False(StalledTracker("claude-opus-5-6").ShouldOfferEscalation(true, "claude-sonnet-5-6", 3));
        Assert.False(StalledTracker("claude-opus-5-6").ShouldOfferEscalation(true, "claude-sonnet-4-6", 3));
        Assert.False(StalledTracker("claude-fable-5-2").ShouldOfferEscalation(true, "claude-opus-5-6", 3));
    }

    [Fact]
    public void SettingsFormState_PreservesBlankEffortAndConcurrentDiskEdits_AndSkipsNoOpRewrite()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "Effort": "medium", "MaxTurns": 35, "WhisperModel": "auto" }""");
            string commentedInitial = "// user note\n{\n  \"Effort\": \"\"\n}\n";
            File.WriteAllText(userPath, commentedInitial);

            var store = new UserSettingsStore(basePath, userPath);
            Assert.Equal("", store.Current.Effort);

            SettingsDraft baseline = SettingsFormState.FromSettings(store.Current);
            Assert.Equal("", baseline.Effort);

            // 1. Clicking Save with zero changes leaves the file (and its comment) completely untouched.
            SettingsSaveResult noop = SettingsFormState.SaveToStore(store, baseline, baseline);
            Assert.True(noop.Saved);
            Assert.Equal(commentedInitial, File.ReadAllText(userPath));

            // 2. While Settings is open, user hand-edits WhisperModel and MaxTurns in Notepad, then changes only MaxCostUsd in Settings.
            File.WriteAllText(userPath, """{ "Effort": "", "WhisperModel": "base.en", "MaxTurns": 80 }""");
            SettingsDraft edited = baseline with { MaxCostUsdText = "2.50" };
            SettingsSaveResult saved = SettingsFormState.SaveToStore(store, edited, baseline);
            Assert.True(saved.Saved, saved.ErrorMessage);

            var reloaded = new UserSettingsStore(basePath, userPath).Current;
            Assert.Equal("", reloaded.Effort);
            Assert.Equal("base.en", reloaded.WhisperModel);
            Assert.Equal(80, reloaded.MaxTurns);
            Assert.Equal(2.50, reloaded.MaxCostUsd, precision: 4);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task PressKey_PreviewOnlyAllowsKeysWhenNavigatorInFront_AndLiveAllowsSystemShellShortcuts()
    {
        async Task<(bool IsError, string Content)> RunKeyAsync(string key, bool dryRun)
        {
            bool isErr = false;
            string content = string.Empty;
            int call = 0;

            using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
            {
                call++;
                if (call == 1)
                {
                    return $$"""
                    {
                      "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "tk", "name": "press_key", "input": { "key": "{{key}}" } }],
                      "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                    }
                    """;
                }

                JsonObject req = JsonNode.Parse(body)!.AsObject();
                foreach (JsonNode? msg in req["messages"]!.AsArray())
                {
                    if (msg?["content"] is not JsonArray blocks) continue;
                    foreach (JsonNode? block in blocks)
                    {
                        if (block?["tool_use_id"]?.GetValue<string>() == "tk")
                        {
                            isErr = block["is_error"]?.GetValue<bool>() == true;
                            content = block["content"]?.ToJsonString() ?? string.Empty;
                        }
                    }
                }

                return """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Done." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }));

            var controller = new AgentController(
                new AppSettings { OverlayPreviewDelayMs = 50 },
                new FixedFrameCapture(),
                new StubEditableUia(),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedWindowProbe(WindowProbeInfo.Self(new IntPtr(0x5E77), "Navigator")));

            await controller.RunAsync("Test key", dryRun: dryRun, IntPtr.Zero, CancellationToken.None);
            return (isErr, content);
        }

        // Preview Only returns dry-run preview text even when Navigator's own bar has focus.
        var (dryErr, dryContent) = await RunKeyAsync("Tab", dryRun: true);
        Assert.False(dryErr, dryContent);
        Assert.Contains("Dry Run", dryContent, StringComparison.OrdinalIgnoreCase);

        // Live system shell shortcuts (Alt+Tab, Win+D) are allowed even when Navigator has focus.
        var (altTabErr, _) = await RunKeyAsync("Alt+Tab", dryRun: false);
        Assert.False(altTabErr);

        var (winDErr, _) = await RunKeyAsync("Win+D", dryRun: false);
        Assert.False(winDErr);
    }

    // -------------------------------------------------------------------------
    // 3. End-to-end: Settings changes take effect on next request & Continue
    // -------------------------------------------------------------------------

    [Fact]
    public async Task SettingsSavedViaFormState_ApplyOnNextRequestAndContinueWithoutRestart()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """
            {
              "Model": "claude-haiku-5-5",
              "Effort": "low",
              "MaxTurns": 1,
              "OverlayPreviewDelayMs": 50
            }
            """);

            var store = new UserSettingsStore(basePath, userPath, ensureUserFileExists: true);
            var seenModels = new List<string?>();
            var seenEfforts = new List<string?>();
            int callCount = 0;

            using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
            {
                callCount++;
                JsonObject req = JsonNode.Parse(body)!.AsObject();
                seenModels.Add(req["model"]?.GetValue<string>());
                seenEfforts.Add(req["output_config"]?["effort"]?.GetValue<string>());

                // On call 1, pause at MaxTurns=1 via wait tool; on call 2 (Continue) and call 3 (new thread), finish cleanly.
                if (callCount == 1)
                {
                    return """
                    {
                      "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "tw", "name": "wait", "input": { "ms": 100 } }],
                      "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                    }
                    """;
                }

                string echoed = req["model"]?.GetValue<string>() ?? "claude-haiku-5-5";
                return $$"""
                {
                  "id": "m{{callCount}}", "type": "message", "role": "assistant", "model": "{{echoed}}", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td{{callCount}}", "name": "done", "input": { "summary": "Done." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }));

            var controller = new AgentController(
                store.Current,
                new FixedFrameCapture(),
                new StubEditableUia(),
                InputService.CreateSuppressed(),
                new SilentOverlay(),
                client,
                apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedWindowProbe(new WindowProbeInfo(new IntPtr(0x1234), "notepad", "Notepad", "Notes - Notepad", false, false)),
                settingsStore: store);

            // Request 1 hits MaxTurns=1 and pauses.
            await controller.RunAsync("Start task", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.True(controller.CanContinue);
            Assert.Equal(["claude-haiku-5-5"], seenModels);
            Assert.Equal(["low"], seenEfforts);

            // User opens Settings and saves Effort=high, MaxTurns=35, StartingModel=claude-sonnet-5-6.
            SettingsDraft updatedDraft = SettingsFormState.FromSettings(store.Current) with
            {
                StartingModelId = "claude-sonnet-5-6",
                Effort = "high",
                MaxTurns = 35
            };
            SettingsSaveResult saveRes = SettingsFormState.SaveToStore(store, updatedDraft);
            Assert.True(saveRes.Saved, saveRes.ErrorMessage);

            // Continue keeps the running thread's model (claude-haiku-5-5) while picking up the new effort & MaxTurns.
            await controller.ContinueAsync(CancellationToken.None);
            Assert.Equal(["claude-haiku-5-5", "claude-haiku-5-5"], seenModels);
            Assert.Equal(["low", "high"], seenEfforts);

            // Next new thread immediately starts on the new starting model (claude-sonnet-5-6).
            await controller.RunAsync("Fresh thread task", dryRun: false, IntPtr.Zero, CancellationToken.None, startNewThread: true);
            Assert.Equal(["claude-haiku-5-5", "claude-haiku-5-5", "claude-sonnet-5-6"], seenModels);
            Assert.Equal(["low", "high", "high"], seenEfforts);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Safety: Navigator refuses to click, type, press keys, scroll, or drag
    //    in its own Settings window (zero SendInput dispatched)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("click_point", """{ "x": 500, "y": 400, "label": "Save" }""")]
    [InlineData("click_element", """{ "element_id": 1, "snapshot_id": 1 }""")]
    [InlineData("type_into_element", """{ "element_id": 1, "snapshot_id": 1, "text": "250.00" }""")]
    [InlineData("type_text", """{ "text": "250.00" }""")]
    [InlineData("press_key", """{ "key": "Enter" }""")]
    [InlineData("press_key", """{ "key": "Tab" }""")]
    [InlineData("press_key", """{ "key": "Down" }""")]
    [InlineData("press_key", """{ "key": "Backspace" }""")]
    [InlineData("scroll", """{ "x": 500, "y": 400, "direction": "down", "amount": 3 }""")]
    [InlineData("drag", """{ "start_x": 450, "start_y": 400, "end_x": 550, "end_y": 400, "label": "Adjust" }""")]
    public async Task AgentController_RefusesAllInputToolsTargetingNavigatorOwnSettingsWindow(
        string toolName,
        string toolInputJson)
    {
        string? observedToolResult = null;
        bool observedIsError = false;
        int call = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
        {
            call++;
            if (call == 1)
            {
                return $$"""
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t_self", "name": "{{toolName}}", "input": {{toolInputJson}} }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """;
            }

            JsonObject req = JsonNode.Parse(body)!.AsObject();
            foreach (JsonNode? msg in req["messages"]!.AsArray())
            {
                if (msg?["content"] is not JsonArray blocks) continue;
                foreach (JsonNode? block in blocks)
                {
                    if (block?["tool_use_id"]?.GetValue<string>() == "t_self")
                    {
                        observedIsError = block["is_error"]?.GetValue<bool>() == true;
                        observedToolResult = block["content"]?.ToJsonString();
                    }
                }
            }

            return """
            {
              "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
              "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Could not interact with Navigator Settings." } }],
              "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
            }
            """;
        }));

        var settingsProbe = new FixedWindowProbe(WindowProbeInfo.Self(new IntPtr(0x5E77), "Settings · Navigator"));
        var settings = new AppSettings
        {
            OverlayPreviewDelayMs = 50,
            AutoZoomUngroundedClicks = false,
            EnableDriftGuard = false
        };

        var controller = new AgentController(
            settings,
            new FixedFrameCapture(),
            new StubEditableUia(),
            InputService.CreateSuppressed(),
            new SilentOverlay(),
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: settingsProbe);

        await controller.RunAsync("Raise the daily limit in Settings", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.True(observedIsError, $"Expected {toolName} against Settings window to fail with is_error=true, got: {observedToolResult}");
        Assert.NotNull(observedToolResult);
        Assert.Contains("own window", observedToolResult, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Test helpers (zero real desktop reads)
    // -------------------------------------------------------------------------

    private sealed class FixedWindowProbe(WindowProbeInfo info) : IWindowProbe
    {
        public WindowProbeInfo GetForeground() => info;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => info;
    }

    private sealed class StubEditableUia : IUiAutomationService
    {
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => new IntPtr(0x5E77);

        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredWindow, CancellationToken ct) =>
            Task.FromResult(new ForegroundUiContext
            {
                SnapshotId = 1,
                WindowTitle = "Settings · Navigator",
                ProcessName = "Navigator",
                Focused = new FocusedUiSummary { ControlType = "Edit", Name = "Per day", IsEditable = true },
                Elements = [new UiElementInfo { Id = 1, Name = "Per day", ControlType = "Edit", X = 500, Y = 400, Width = 140, Height = 30 }]
            });

        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(true, false, 500, 400, new Rect(430, 385, 140, 30), "Per day", "Edit", true, new IntPtr(0x5E77), string.Empty));

        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect expectedBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, new FocusedUiSummary { ControlType = "Edit", Name = "Per day", IsEditable = true }, "Focused"));

        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(new FocusedUiSummary { ControlType = "Edit", Name = "Per day", IsEditable = true });

        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(true, 1, "Edit", "Per day", new Rect(430, 385, 140, 30), false));

        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) =>
            Task.FromResult<string?>("5.00");
    }
}
