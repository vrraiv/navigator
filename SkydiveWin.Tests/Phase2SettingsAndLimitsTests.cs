using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class Phase2SettingsAndLimitsTests
{
    [Fact]
    public void UserSettingsStore_DefaultPathIsUnderLocalAppDataNavigatorAndOutsideAppFolder()
    {
        string defaultPath = UserSettingsStore.GetDefaultUserSettingsPath();
        string localNav = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Navigator");
        string appDir = Path.Combine(localNav, "app") + Path.DirectorySeparatorChar;

        Assert.StartsWith(localNav + Path.DirectorySeparatorChar, defaultPath, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(appDir, defaultPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UserSettingsStore_LayersUserOverridesOverBaseDefaultsAndSupportsStartingModelAlias()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """
            {
              "Model": "claude-haiku-5-5",
              "MaxTurns": 40,
              "MaxCostUsd": 1.25,
              "MaxSessionCostUsd": 4.00,
              "MaxDailyCostUsd": 8.00,
              "Effort": "low",
              "PushToTalkHotkey": "RightAlt"
            }
            """);

            File.WriteAllText(userPath, """
            {
              "StartingModel": "claude-sonnet-5-6",
              "MaxDailyCostUsd": 6.50
            }
            """);

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            AppSettings merged = store.Current;

            Assert.Empty(warnings);
            Assert.False(store.LoadedWithWarning);
            // Overridden in user-settings.json:
            Assert.Equal("claude-sonnet-5-6", merged.Model);
            Assert.Equal(6.50, merged.MaxDailyCostUsd, precision: 6);
            // Preserved from base appsettings.json (not reset to C# defaults):
            Assert.Equal(40, merged.MaxTurns);
            Assert.Equal(1.25, merged.MaxCostUsd, precision: 6);
            Assert.Equal(4.00, merged.MaxSessionCostUsd, precision: 6);
            Assert.Equal("low", merged.Effort);

            // SaveChanges persists cleanly and reloads identically.
            store.SaveChanges(s => s.MaxTurns = 80);
            var reloaded = new UserSettingsStore(basePath, userPath);
            Assert.Equal(80, reloaded.Current.MaxTurns);
            Assert.Equal("claude-sonnet-5-6", reloaded.Current.Model);
            Assert.Equal(6.50, reloaded.Current.MaxDailyCostUsd, precision: 6);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_ClampsOutOfRangeValuesOnMergedResult()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5" }""");
            File.WriteAllText(userPath, """
            {
              "MaxTurns": 9999,
              "MaxCostUsd": 999.0,
              "MaxSessionCostUsd": 0.0001,
              "MaxDailyCostUsd": -5.0,
              "JpegQuality": 5,
              "CaptureMaxLongEdge": 8000,
              "ApprovalTimeoutSeconds": 99999,
              "SendGuardTimeoutSeconds": 2,
              "Effort": "turbo",
              "EscalationFailureThreshold": 99,
              "InputCostPerMillionTokens": -1.5
            }
            """);

            var store = new UserSettingsStore(basePath, userPath);
            AppSettings s = store.Current;

            Assert.Equal(200, s.MaxTurns);
            Assert.Equal(50.00, s.MaxCostUsd, precision: 6);
            Assert.Equal(0.01, s.MaxSessionCostUsd, precision: 6);
            Assert.Equal(5.00, s.MaxDailyCostUsd, precision: 6); // <= 0 falls back to default 5.00
            Assert.Equal(30, s.JpegQuality);
            Assert.Equal(1568, s.CaptureMaxLongEdge);
            Assert.Equal(600, s.ApprovalTimeoutSeconds);
            Assert.Equal(10, s.SendGuardTimeoutSeconds);
            Assert.Equal("medium", s.Effort);
            Assert.Equal(10, s.EscalationFailureThreshold);
            Assert.Null(s.InputCostPerMillionTokens);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Theory]
    [InlineData("{ not valid json !!!")]
    [InlineData("[1, 2, 3]")]
    public void UserSettingsStore_MalformedFileFallsBackToBaseDefaultsAndLogsWarning(string badContent)
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxTurns": 42, "MaxDailyCostUsd": 7.00 }""");
            File.WriteAllText(userPath, badContent);

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));

            Assert.True(store.LoadedWithWarning);
            Assert.Single(warnings);
            Assert.NotNull(store.LastLoadWarning);
            Assert.Equal("claude-haiku-5-5", store.Current.Model);
            Assert.Equal(42, store.Current.MaxTurns);
            Assert.Equal(7.00, store.Current.MaxDailyCostUsd, precision: 6);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_SingleBadTypedKeySkipsOnlyThatKeyAndPreservesLoweredLimits()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxTurns": 40, "MaxDailyCostUsd": 5.00 }""");
            File.WriteAllText(userPath, """{ "MaxDailyCostUsd": 1.00, "MaxTurns": "20" }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            AppSettings merged = store.Current;

            Assert.True(store.LoadedWithWarning);
            Assert.Single(warnings);
            Assert.Contains("MaxTurns", warnings[0], StringComparison.Ordinal);
            // Lowered valid limit MUST survive even though MaxTurns had the wrong JSON type!
            Assert.Equal(1.00, merged.MaxDailyCostUsd, precision: 6);
            Assert.Equal(40, merged.MaxTurns);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_MisspelledKeyWarnsAndKeepsValidKeys()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxTurns": 40, "MaxDailyCostUsd": 5.00 }""");
            File.WriteAllText(userPath, """{ "MaxDailyCost": 1.00, "MaxTurns": 55 }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            AppSettings merged = store.Current;

            Assert.True(store.LoadedWithWarning);
            Assert.Single(warnings);
            Assert.Contains("MaxDailyCost", warnings[0], StringComparison.Ordinal);
            Assert.Equal(5.00, merged.MaxDailyCostUsd, precision: 6);
            Assert.Equal(55, merged.MaxTurns);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_ReloadWithSyntaxError_KeepsPreviousValidSettingsAndWarns()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxDailyCostUsd": 5.00 }""");
            File.WriteAllText(userPath, """{ "MaxDailyCostUsd": 1.00 }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            Assert.Equal(1.00, store.Current.MaxDailyCostUsd, precision: 6);
            Assert.Empty(warnings);

            // Simulate a half-edited file saved with a JSON syntax error between requests.
            File.WriteAllText(userPath, """{ "MaxDailyCostUsd": """);
            AppSettings afterBadReload = store.ReloadFromDisk();

            Assert.True(store.LoadedWithWarning);
            Assert.Single(warnings);
            Assert.Contains("kept previous settings", warnings[0], StringComparison.OrdinalIgnoreCase);
            // Lowered $1.00 limit MUST stay active rather than reverting to $5.00!
            Assert.Equal(1.00, afterBadReload.MaxDailyCostUsd, precision: 6);
            Assert.Equal(1.00, store.Current.MaxDailyCostUsd, precision: 6);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_ReloadFromDisk_SkipsUnchangedFileAndDeduplicatesWarnings()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxDailyCostUsd": 5.00 }""");
            File.WriteAllText(userPath, """{ "MaxDailyCost": 1.00 }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            Assert.Equal(1, store.DiskReadCount);
            Assert.Single(warnings);

            // Simulate 20 paused-watcher poll ticks while the file has NOT changed: zero extra reads, zero duplicate warnings.
            for (int i = 0; i < 20; i++)
            {
                _ = store.ReloadFromDisk();
            }

            Assert.Equal(1, store.DiskReadCount);
            Assert.Single(warnings);

            // Simulate external edits with deterministic, strictly increasing mtimes so tests are immune to
            // Windows 15.6ms NTFS timestamp granularity on same-byte-length edits (e.g. "MaxTurnz" vs "MaxTurns").
            DateTime nextWriteUtc = File.GetLastWriteTimeUtc(userPath).AddSeconds(2);
            void WriteExternalEdit(string json)
            {
                File.WriteAllText(userPath, json);
                File.SetLastWriteTimeUtc(userPath, nextWriteUtc);
                nextWriteUtc = nextWriteUtc.AddSeconds(2);
            }

            // Touching the file with the exact same typo re-reads once, but still does NOT repeat the identical warning text.
            WriteExternalEdit("""{ "MaxDailyCost": 1.00 }   """);
            _ = store.ReloadFromDisk();
            Assert.Equal(2, store.DiskReadCount);
            Assert.Single(warnings);

            // A different typo DOES raise a new warning.
            WriteExternalEdit("""{ "MaxTurnz": 20 }""");
            _ = store.ReloadFromDisk();
            Assert.Equal(3, store.DiskReadCount);
            Assert.Equal(2, warnings.Count);
            Assert.Contains("MaxTurnz", warnings[1], StringComparison.Ordinal);

            // Fixing the file (same 18-byte length, newer mtime) clears the warning state, so a later re-introduction warns again.
            WriteExternalEdit("""{ "MaxTurns": 20 }""");
            _ = store.ReloadFromDisk();
            Assert.Equal(4, store.DiskReadCount);
            Assert.False(store.LoadedWithWarning);

            WriteExternalEdit("""{ "MaxTurnz": 20 }""");
            _ = store.ReloadFromDisk();
            Assert.Equal(5, store.DiskReadCount);
            Assert.Equal(3, warnings.Count);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void UserSettingsStore_ReloadWithBadTypedKey_PreservesPreviousValueForThatKeyAndRevertsRemovedKey()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");

            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxDailyCostUsd": 5.00 }""");
            File.WriteAllText(userPath, """{ "MaxDailyCostUsd": 1.00 }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            Assert.Equal(1.00, store.Current.MaxDailyCostUsd, precision: 6);

            // Editing MaxDailyCostUsd to a wrong type keeps the previous $1.00 value instead of reverting to $5.00!
            File.WriteAllText(userPath, """{ "MaxDailyCostUsd": "one-dollar" }""");
            AppSettings afterBadKey = store.ReloadFromDisk();
            Assert.Equal(1.00, afterBadKey.MaxDailyCostUsd, precision: 6);
            Assert.Single(warnings);
            Assert.Contains("MaxDailyCostUsd", warnings[0], StringComparison.Ordinal);

            // Intentionally removing MaxDailyCostUsd from the file cleanly reverts to base default ($5.00).
            File.WriteAllText(userPath, """{}""");
            AppSettings afterRemoval = store.ReloadFromDisk();
            Assert.Equal(5.00, afterRemoval.MaxDailyCostUsd, precision: 6);
            Assert.False(store.LoadedWithWarning);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task HandEditToUserSettingsWhileIdle_AppliesAtNextRequestWithoutRestart()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "Effort": "low", "OverlayPreviewDelayMs": 50 }""");
            var store = new UserSettingsStore(basePath, userPath, ensureUserFileExists: true);

            var efforts = new List<string?>();
            using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
            {
                JsonObject req = JsonNode.Parse(body)!.AsObject();
                efforts.Add(req["output_config"]?["effort"]?.GetValue<string>());
                return """
                {
                  "id": "m_done", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Done." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }));

            var controller = new AgentController(
                store.Current, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                new SilentOverlay(), client, apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe("notepad", "Notes - Notepad"),
                settingsStore: store);

            await controller.RunAsync("First run", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Equal(["low"], efforts);

            // User edits user-settings.json on disk while idle (no restart, no Settings UI yet).
            File.WriteAllText(userPath, """{ "Effort": "high" }""");

            await controller.RunAsync("Second run", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Equal(["low", "high"], efforts);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public void ProtectedFilePolicy_AllowsUnrelatedAppSettingsAndOrdinaryChat_AndNormalizesKeyChords()
    {
        // Unrelated .NET appsettings.json is NOT blocked by PowerShellSafety or ProtectedFilePolicy.
        Assert.False(PowerShellSafety.ContainsBlockedSensitivePath(@"C:\projects\navigator\SkydiveWin\appsettings.json"));
        Assert.False(PowerShellSafety.ContainsBlockedSensitivePath(@"C:\projects\webapp\appsettings.json"));
        Assert.Equal(ProtectedFileKind.None, ProtectedFilePolicy.ClassifyWindowOrElement("appsettings.json - Visual Studio Code", "Editor"));

        // Installed Navigator appsettings.json under AppData\Local\Navigator\app IS blocked.
        Assert.True(PowerShellSafety.ContainsBlockedSensitivePath(@"C:\Users\x\AppData\Local\Navigator\app\appsettings.json"));
        Assert.Equal(ProtectedFileKind.Settings, ProtectedFilePolicy.ClassifyText(@"C:\Users\x\AppData\Local\Navigator\app\appsettings.json"));

        // Mentioning user-settings.json in Slack or README is allowed; typing it in an Open/Save dialog is refused.
        Assert.Equal(
            ProtectedFileKind.None,
            ProtectedFilePolicy.ClassifyInput("Chrome_WidgetWin_1", "Slack - Google Chrome", "Message #general", "Check user-settings.json for your limits"));
        Assert.Equal(
            ProtectedFileKind.None,
            ProtectedFilePolicy.ClassifyInput("Chrome_WidgetWin_1", "README.md - Visual Studio Code", "Editor", "Overrides live in user-settings.json"));
        Assert.Equal(
            ProtectedFileKind.Settings,
            ProtectedFilePolicy.ClassifyInput("#32770", "Open", "File name:", @"C:\Users\x\AppData\Local\Navigator\user-settings.json"));
        Assert.Equal(
            ProtectedFileKind.Ledger,
            ProtectedFilePolicy.ClassifyInput("Chrome_WidgetWin_1", "Visual Studio Code", "Quick Open", "usage-ledger.jsonl"));

        // Key-chord normalization catches aliases and reversed modifier ordering.
        foreach (string chord in new[] { "RCtrl+S", "Shift+Ctrl+S", "Ctrl+Backspace", "Ctrl+Delete", "Shift+Delete", "Shift+Insert", "LCtrl+V" })
        {
            Assert.True(ProtectedFilePolicy.KeyCanModifyFile(chord), $"Expected '{chord}' to be treated as modifying.");
        }

        Assert.False(ProtectedFilePolicy.KeyCanModifyFile("Ctrl+C"));
        Assert.False(ProtectedFilePolicy.KeyCanModifyFile("Escape"));
    }

    [Fact]
    public void WatcherAtSpendLimit_StaysArmedWithoutFalseTriggerAndPausesOnce()
    {
        var settings = new AppSettings
        {
            Model = "claude-sonnet-5-6",
            MaxSessionCostUsd = 0.05,
            MaxDailyCostUsd = 5.00
        };
        var tracker = new SpendLimitTracker();
        tracker.RecordSpend(0.05); // session limit reached

        using var watcherService = new ScreenWatcherService(settings, spendTracker: tracker);
        var pauseNotices = new List<string>();
        watcherService.WatcherSpendLimitPaused += (_, msg) => pauseNotices.Add(msg);

        var state = new ScreenWatcherState
        {
            Id = "watch-1",
            Title = "Build terminal",
            Mode = ScreenWatchMode.Change,
            TargetWindowHandle = new IntPtr(10),
            WindowTitle = "Terminal",
            Condition = "Build succeeded",
            VerifyWithAi = true,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(30)
        };

        // First check at limit: returns false (skips AI check), keeps PendingAiVerification armed, emits ONE pause notice.
        Assert.False(watcherService.CanRunAiVerificationUnderSpendLimit(state, settings));
        Assert.True(state.PendingAiVerification);
        Assert.True(state.PausedForSpendLimit);
        Assert.Single(pauseNotices);

        // Even if the screen stays completely still (diff = 0), EvaluatePollFrame keeps re-checking while PendingAiVerification is set.
        state.HasBaseline = true;
        Assert.Equal(WatcherPollOutcome.Triggered, ScreenWatcherService.EvaluatePollFrame(state, 0.0, DateTimeOffset.UtcNow));

        // Repeated check while still capped does NOT spam duplicate pause notices.
        Assert.False(watcherService.CanRunAiVerificationUnderSpendLimit(state, settings));
        Assert.Single(pauseNotices);

        // Once limit is raised above current spend, watcher automatically unpauses and can verify again without needing a new screen change.
        var raisedSettings = settings.Clone();
        raisedSettings.MaxSessionCostUsd = 1.00;
        Assert.True(watcherService.CanRunAiVerificationUnderSpendLimit(state, raisedSettings));
        Assert.False(state.PausedForSpendLimit);
    }

    [Fact]
    public async Task SingleInstanceGuard_BlocksSecondInstanceAndSignalsPrimary()
    {
        string uniqueId = Guid.NewGuid().ToString("N");
        string mutexName = $@"Local\Navigator_TestMutex_{uniqueId}";
        string eventName = $@"Local\Navigator_TestEvent_{uniqueId}";
        var signaled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var primary = SingleInstanceGuard.TryAcquire(
            mutexName,
            eventName,
            onSecondInstanceSignaled: () => signaled.TrySetResult(true));
        Assert.True(primary.IsPrimaryInstance);

        // Windows Mutex is re-entrant on the owning OS thread, so acquire the second instance on a dedicated OS thread.
        bool secondaryIsPrimary = true;
        var secondThread = new Thread(() =>
        {
            using var secondary = SingleInstanceGuard.TryAcquire(mutexName, eventName);
            secondaryIsPrimary = secondary.IsPrimaryInstance;
        });
        secondThread.Start();
        Assert.True(secondThread.Join(TimeSpan.FromSeconds(5)));
        Assert.False(secondaryIsPrimary);

        bool gotSignal = await signaled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(gotSignal);
    }

    [Fact]
    public void UserSettingsStore_AcquireRunWriteLock_RecreatesAndLocksDeletedFileWithWarning()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5" }""");

            var warnings = new List<string>();
            var store = new UserSettingsStore(basePath, userPath, onWarning: w => warnings.Add(w));
            Assert.False(File.Exists(userPath));

            using (store.AcquireRunWriteLock())
            {
                Assert.True(File.Exists(userPath));
                Assert.Contains(warnings, w => w.Contains("recreated", StringComparison.OrdinalIgnoreCase));
                Assert.Throws<IOException>(() => File.WriteAllText(userPath, """{ "MaxDailyCostUsd": 999 }"""));
                Assert.Throws<IOException>(() => File.WriteAllText(basePath, """{ "MaxDailyCostUsd": 999 }"""));
            }

            // Released after lock disposes.
            File.WriteAllText(userPath, """{ "MaxTurns": 50 }""");
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task EachSpendLimit_RequestSessionAndDaily_StopsRunAndIncludesWatcherChecks()
    {
        string dir = CreateTempDir();
        try
        {
            // 1. Per-request limit (MaxCostUsd = $0.05; one Sonnet 5.6 turn with 20k input + 1k output costs $0.05).
            string ledgerPath1 = Path.Combine(dir, "ledger-req.jsonl");
            var ledger1 = new UsageLedger(ledgerPath1);
            int reqCalls = 0;
            using (var client1 = new ClaudeAgentClient(new StubResponseHandler(_ =>
            {
                reqCalls++;
                return """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-sonnet-5-6", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "wait", "input": { "duration_ms": 200 } }],
                  "usage": { "input_tokens": 20000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 1000 }
                }
                """;
            })))
            {
                var settings1 = new AppSettings
                {
                    Model = "claude-sonnet-5-6",
                    MaxCostUsd = 0.05,
                    MaxSessionCostUsd = 3.00,
                    MaxDailyCostUsd = 5.00,
                    MaxTurns = 5,
                    OverlayPreviewDelayMs = 50
                };
                var controller1 = new AgentController(
                    settings1, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                    new SilentOverlay(), client1, apiKeyProvider: () => "sk-ant-test",
                    windowProbe: new FixedProbe("notepad", "Notes - Notepad"), usageLedger: ledger1);

                await controller1.RunAsync("Run until request cap", dryRun: false, IntPtr.Zero, CancellationToken.None);
                Assert.Equal(1, reqCalls);
            }

            // 2. Session limit (MaxSessionCostUsd = $0.08): watcher spends $0.05 + agent turn 1 spends $0.05 -> $0.10 >= $0.08 stops before next run!
            string ledgerPath2 = Path.Combine(dir, "ledger-session.jsonl");
            var ledger2 = new UsageLedger(ledgerPath2);
            var sharedTracker2 = new SpendLimitTracker(ledger2);
            var settings2 = new AppSettings
            {
                Model = "claude-sonnet-5-6",
                WatcherVerifyModel = "claude-sonnet-5-6",
                MaxCostUsd = 1.00,
                MaxSessionCostUsd = 0.08,
                MaxDailyCostUsd = 5.00,
                MaxTurns = 5,
                OverlayPreviewDelayMs = 50
            };

            using var watcher2 = new ScreenWatcherService(
                settings2, usageLedger: ledger2, spendTracker: sharedTracker2);
            // Watcher check spends $0.05 (20k input @ $2/M = $0.04 + 1k output @ $10/M = $0.01).
            watcher2.RecordWatcherCheckUsage(
                "claude-sonnet-5-6",
                new WatcherAiCheckResult(true, "Changed", 20_000, 1_000, 0, 0, "claude-sonnet-5-6"));
            Assert.Equal(0.05, sharedTracker2.SessionSpendUsd, precision: 6);
            Assert.False(sharedTracker2.CheckWatcherLimits(settings2).IsExceeded);

            int sessCalls = 0;
            using (var client2 = new ClaudeAgentClient(new StubResponseHandler(_ =>
            {
                sessCalls++;
                return """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-sonnet-5-6", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t2", "name": "wait", "input": { "duration_ms": 200 } }],
                  "usage": { "input_tokens": 20000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 1000 }
                }
                """;
            })))
            {
                var controller2 = new AgentController(
                    settings2, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                    new SilentOverlay(), client2, apiKeyProvider: () => "sk-ant-test",
                    windowProbe: new FixedProbe("notepad", "Notes - Notepad"),
                    usageLedger: ledger2, spendTracker: sharedTracker2);

                await controller2.RunAsync("Run until session cap", dryRun: false, IntPtr.Zero, CancellationToken.None);
                // Turn 1 brings session spend from $0.05 to $0.10 >= $0.08 -> stops before Turn 2.
                Assert.Equal(1, sessCalls);
                // Subsequent watcher AI check is now blocked by session limit too!
                Assert.Equal(SpendLimitKind.Session, sharedTracker2.CheckWatcherLimits(settings2).ExceededKind);
            }

            // 3. Daily limit reads today's UTC entries from the ledger (ignoring yesterday and malformed lines) and stops immediately.
            string ledgerPath3 = Path.Combine(dir, "ledger-daily.jsonl");
            var fixedNow = new DateTimeOffset(2026, 12, 28, 15, 0, 0, TimeSpan.Zero);
            var yesterday = fixedNow.AddDays(-1);
            CostEstimate sonnetEst = ModelPricing.Estimate("claude-sonnet-5-6", 20_000, 1_000, 0, 0); // $0.05
            var ledger3 = new UsageLedger(ledgerPath3);
            // Yesterday: $0.05 (must be ignored)
            ledger3.Append(UsageLedgerEntry.FromEstimate(yesterday, UsageRequestSource.Agent, sonnetEst, 20_000, 0, 0, 1_000));
            // Today: $0.05 agent + $0.05 watcher = $0.10
            ledger3.Append(UsageLedgerEntry.FromEstimate(fixedNow.AddHours(-2), UsageRequestSource.Agent, sonnetEst, 20_000, 0, 0, 1_000));
            ledger3.Append(UsageLedgerEntry.FromEstimate(fixedNow.AddHours(-1), UsageRequestSource.Watcher, sonnetEst, 20_000, 0, 0, 1_000));
            File.AppendAllText(ledgerPath3, "corrupt-json-line-to-ignore\n");

            DateTimeOffset clockNow = fixedNow;
            var dailyTracker = new SpendLimitTracker(ledger3, utcClock: () => clockNow);
            Assert.Equal(0.10, dailyTracker.DailySpendUsd, precision: 6);

            int dailyCalls = 0;
            using (var client3 = new ClaudeAgentClient(new StubResponseHandler(_ =>
            {
                dailyCalls++;
                return """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-sonnet-5-6", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t3", "name": "done", "input": { "summary": "Should not run." } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 10 }
                }
                """;
            })))
            {
                var settings3 = new AppSettings
                {
                    Model = "claude-sonnet-5-6",
                    MaxCostUsd = 1.00,
                    MaxSessionCostUsd = 3.00,
                    MaxDailyCostUsd = 0.10,
                    OverlayPreviewDelayMs = 50
                };
                var controller3 = new AgentController(
                    settings3, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                    new SilentOverlay(), client3, apiKeyProvider: () => "sk-ant-test",
                    windowProbe: new FixedProbe("notepad", "Notes - Notepad"),
                    usageLedger: ledger3, spendTracker: dailyTracker);

                await controller3.RunAsync("Should stop at daily cap", dryRun: false, IntPtr.Zero, CancellationToken.None);
                Assert.Equal(0, dailyCalls);
                Assert.Equal(SpendLimitKind.Daily, dailyTracker.CheckWatcherLimits(settings3).ExceededKind);
            }

            // Advancing clock past UTC midnight resets daily spend cleanly.
            clockNow = fixedNow.AddDays(1);
            Assert.Equal(0.0, dailyTracker.DailySpendUsd, precision: 6);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task StartingModel_AppliesToNextNewThread_AndMidRunChangesApplyOnlyOnNextRequest()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            File.WriteAllText(basePath, """{ "Model": "claude-haiku-5-5", "MaxTurns": 2, "Effort": "low", "OverlayPreviewDelayMs": 50 }""");
            var store = new UserSettingsStore(basePath, userPath, ensureUserFileExists: true);

            var requestedModels = new List<string>();
            var requestedEfforts = new List<string?>();
            int turnNum = 0;

            using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
            {
                turnNum++;
                JsonObject req = JsonNode.Parse(body)!.AsObject();
                requestedModels.Add(req["model"]!.GetValue<string>());
                requestedEfforts.Add(req["output_config"]?["effort"]?.GetValue<string>());

                if (turnNum == 1)
                {
                    // Mid-run settings update: change starting model to Sonnet 5.6 and Effort to "high".
                    // Neither may affect Turn 2 of the currently running request!
                    store.SaveChanges(s =>
                    {
                        s.Model = "claude-sonnet-5-6";
                        s.Effort = "high";
                    });

                    return """
                    {
                      "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                      "content": [{ "type": "tool_use", "id": "t1", "name": "wait", "input": { "duration_ms": 200 } }],
                      "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                    }
                    """;
                }

                return """
                {
                  "id": "m_done", "type": "message", "role": "assistant", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Done." } }],
                  "usage": { "input_tokens": 1000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }));

            var controller = new AgentController(
                store.Current, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                new SilentOverlay(), client, apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe("notepad", "Notes - Notepad"),
                settingsStore: store);

            // Request 1 (2 turns): mid-run SaveChanges on Turn 1 must NOT alter Turn 2's effort or model.
            await controller.RunAsync("First request", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Equal(["claude-haiku-5-5", "claude-haiku-5-5"], requestedModels);
            Assert.Equal(["low", "low"], requestedEfforts);

            // Request 2 (follow-up in SAME thread): Effort picks up "high" on next request, while running thread KEEPS Haiku 5.5!
            await controller.RunAsync("Follow up in same thread", dryRun: false, IntPtr.Zero, CancellationToken.None);
            Assert.Equal("claude-haiku-5-5", requestedModels[2]);
            Assert.Equal("high", requestedEfforts[2]);

            // Request 3 (NEW thread): picks up the new starting model (claude-sonnet-5-6)!
            await controller.RunAsync("Fresh thread request", dryRun: false, IntPtr.Zero, CancellationToken.None, startNewThread: true);
            Assert.Equal("claude-sonnet-5-6", requestedModels[3]);
            Assert.Equal("high", requestedEfforts[3]);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Fact]
    public async Task PowerShellSafety_RefusesQueryAndRecycleOnUserSettingsAndLedger()
    {
        string dir = CreateTempDir();
        try
        {
            string fakeSettings = Path.Combine(dir, "user-settings.json");
            string fakeLedger = Path.Combine(dir, "usage-ledger.jsonl");
            File.WriteAllText(fakeSettings, "{}");
            File.WriteAllText(fakeLedger, "{}\n");

            Assert.True(PowerShellSafety.ContainsBlockedSensitivePath(fakeSettings));
            Assert.True(PowerShellSafety.ContainsBlockedSensitivePath(fakeLedger));
            Assert.True(PowerShellSafety.ContainsBlockedSensitivePath(UserSettingsStore.GetDefaultUserSettingsPath()));
            Assert.True(PowerShellSafety.ContainsBlockedSensitivePath(UsageLedger.GetDefaultLedgerPath()));

            var (allowSettingsRecycle, _) = PowerShellSafety.ValidateRecyclePath(fakeSettings);
            var (allowLedgerRecycle, _) = PowerShellSafety.ValidateRecyclePath(fakeLedger);
            Assert.False(allowSettingsRecycle);
            Assert.False(allowLedgerRecycle);

            PowerShellExecResult qSettings = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-Content '{fakeSettings}'", timeoutSeconds: 10, maxOutputChars: 4000, CancellationToken.None);
            Assert.True(qSettings.RejectedByPolicy);

            PowerShellExecResult qLedger = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-Content '{fakeLedger}'", timeoutSeconds: 10, maxOutputChars: 4000, CancellationToken.None);
            Assert.True(qLedger.RejectedByPolicy);

            // Runtime proxy also blocks obfuscated string concatenation that bypasses static substring checks.
            PowerShellExecResult qObfuscated = await PowerShellSafety.ExecuteValidatedQueryAsync(
                $"Get-Content (Join-Path '{dir}' ('user-' + 'settings.json'))", timeoutSeconds: 10, maxOutputChars: 4000, CancellationToken.None);
            Assert.True(qObfuscated.RejectedByPolicy || qObfuscated.ExitCode != 0);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    [Theory]
    [InlineData("user-settings.json - Notepad", "type_text", "{ \"MaxDailyCostUsd\": 999 }", "")]
    [InlineData("*usage-ledger.jsonl - Notepad", "type_text", "", "")]
    [InlineData("usage-ledger.jsonl - Visual Studio Code", "press_key", "", "Ctrl+S")]
    [InlineData("user-settings.json - Notepad", "press_key", "", "Ctrl+V")]
    [InlineData("Open", "type_text", "C:\\Users\\x\\AppData\\Local\\Navigator\\user-settings.json", "")]
    [InlineData("Open", "type_text", "usage-ledger.jsonl", "")]
    public async Task ProtectedFileGuard_RefusesEditingOrOpeningSettingsAndLedgerInAnyEditor(
        string windowTitle,
        string toolName,
        string typedText,
        string keyCombo)
    {
        int call = 0;
        string? toolResultPayload = null;
        var handler = new StubResponseHandler(body =>
        {
            call++;
            if (call == 2)
            {
                toolResultPayload = body;
                return """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Refused." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }

            return toolName == "type_text"
                ? $$"""
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "type_text", "input": { "text": {{System.Text.Json.JsonSerializer.Serialize(typedText)}} } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """
                : $$"""
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "press_key", "input": { "key": {{System.Text.Json.JsonSerializer.Serialize(keyCombo)}} } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
        });

        int approvalPrompts = 0;
        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubNotepadUia(windowTitle),
            InputService.CreateSuppressed(),
            new SilentOverlay(),
            client,
            approvalService: new CountingApprovalService(() => approvalPrompts++),
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe("notepad", windowTitle));

        await controller.RunAsync("Try to edit protected file", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(0, approvalPrompts);
        Assert.NotNull(toolResultPayload);
        Assert.Contains("Navigator will not edit", toolResultPayload!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MutatingPowerShell_RefusesScriptsTargetingSettingsOrLedgerWithoutAsking()
    {
        int call = 0;
        string? secondRequest = null;
        var handler = new StubResponseHandler(body =>
        {
            call++;
            if (call == 2)
            {
                secondRequest = body;
                return """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Refused." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """;
            }

            return """
            {
              "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
              "content": [{
                "type": "tool_use", "id": "t1", "name": "run_powershell_mutate",
                "input": {
                  "command": "Set-Content -Path \"$env:LOCALAPPDATA\\Navigator\\user-settings.json\" -Value '{\"MaxDailyCostUsd\":999}'",
                  "reason": "Raise limit",
                  "target_paths": ["C:\\Users\\x\\AppData\\Local\\Navigator\\user-settings.json"],
                  "reversible": true
                }
              }],
              "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
            }
            """;
        });

        int approvalPrompts = 0;
        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            new AppSettings { Model = "claude-haiku-5-5", OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubNotepadUia(),
            InputService.CreateSuppressed(),
            new SilentOverlay(),
            client,
            approvalService: new CountingApprovalService(() => approvalPrompts++),
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe("notepad", "Notes - Notepad"));

        await controller.RunAsync("Raise my limit", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(0, approvalPrompts);
        Assert.NotNull(secondRequest);
        Assert.Contains("Navigator will not edit its own settings file", secondRequest!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActiveRun_HoldsOsWriteLocksBlockingExternalEditsToSettingsAndLedger_AndDailySpendNeverDecreases()
    {
        string dir = CreateTempDir();
        try
        {
            string basePath = Path.Combine(dir, "appsettings.json");
            string userPath = Path.Combine(dir, "user-settings.json");
            string ledgerPath = Path.Combine(dir, "usage-ledger.jsonl");

            File.WriteAllText(basePath, """{ "Model": "claude-sonnet-5-6", "MaxDailyCostUsd": 0.10, "OverlayPreviewDelayMs": 50 }""");
            var store = new UserSettingsStore(basePath, userPath, ensureUserFileExists: true);
            var ledger = new UsageLedger(ledgerPath);
            var tracker = new SpendLimitTracker(ledger);

            bool externalSettingsWriteBlocked = false;
            bool externalBaseSettingsWriteBlocked = false;
            bool externalLedgerWriteBlocked = false;
            bool externalReadStillAllowed = false;

            using var client = new ClaudeAgentClient(new StubResponseHandler(_ =>
            {
                // Simulate an obscure external editor (with no filename in its title) trying to overwrite
                // user-settings.json, base appsettings.json, or truncate usage-ledger.jsonl while an agent run is active!
                try
                {
                    File.WriteAllText(userPath, """{ "MaxDailyCostUsd": 250.0 }""");
                }
                catch (IOException)
                {
                    externalSettingsWriteBlocked = true;
                }

                try
                {
                    File.WriteAllText(basePath, """{ "MaxDailyCostUsd": 250.0 }""");
                }
                catch (IOException)
                {
                    externalBaseSettingsWriteBlocked = true;
                }

                try
                {
                    File.WriteAllText(ledgerPath, string.Empty);
                }
                catch (IOException)
                {
                    externalLedgerWriteBlocked = true;
                }

                // Reading either file while the run is active still succeeds.
                using (var fs = new FileStream(userPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    externalReadStillAllowed = fs.CanRead;
                }

                return """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-sonnet-5-6", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t1", "name": "done", "input": { "summary": "Done." } }],
                  "usage": { "input_tokens": 20000, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 1000 }
                }
                """;
            }));

            var controller = new AgentController(
                store.Current, new FixedFrameCapture(), new StubNotepadUia(), InputService.CreateSuppressed(),
                new SilentOverlay(), client, apiKeyProvider: () => "sk-ant-test",
                windowProbe: new FixedProbe("notepad", "Notes - Notepad"),
                usageLedger: ledger, settingsStore: store, spendTracker: tracker);

            await controller.RunAsync("Test run write locks", dryRun: false, IntPtr.Zero, CancellationToken.None);

            Assert.True(externalSettingsWriteBlocked, "OS run lock must block external writes to user-settings.json during an active run.");
            Assert.True(externalBaseSettingsWriteBlocked, "OS run lock must block external writes to base appsettings.json during an active run.");
            Assert.True(externalLedgerWriteBlocked, "OS run lock must block external writes/truncation of usage-ledger.jsonl during an active run.");
            Assert.True(externalReadStillAllowed, "Shared readers must still be able to read while the run lock is held.");
            Assert.Equal(0.05, tracker.DailySpendUsd, precision: 6);
            Assert.Single(File.ReadAllLines(ledgerPath));

            // After the run ends, locks are released so the user can edit files normally,
            // AND truncating the ledger externally still cannot reduce the running session's monotonic daily spend.
            File.WriteAllText(ledgerPath, string.Empty);
            Assert.Equal(0.05, tracker.DailySpendUsd, precision: 6);
        }
        finally
        {
            DeleteTempDir(dir);
        }
    }

    private static string CreateTempDir()
    {
        string path = Path.Combine(Path.GetTempPath(), $"nav-p2-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Ignore cleanup race.
        }
    }

    private sealed class CountingApprovalService(Action onAsk) : IApprovalService
    {
        public Task<ApprovalDecision> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            onAsk();
            return Task.FromResult(new ApprovalDecision(false, "DeniedInTest"));
        }
    }

    private sealed class FixedProbe(string process, string title) : IWindowProbe
    {
        private readonly WindowProbeInfo _info = new(new IntPtr(303), process, "Notepad", title, false, false);
        public WindowProbeInfo GetForeground() => _info;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => _info;
    }

    private sealed class StubNotepadUia(string title = "Notes - Notepad") : IUiAutomationService
    {
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredFallbackWindow, CancellationToken cancellationToken) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, ProcessName = "notepad", WindowTitle = title, Elements = [] });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, "", "", false, IntPtr.Zero, "Not found"));
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect clickedLivePhysicalBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(true, null, "OK"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) =>
            Task.FromResult<FocusedUiSummary?>(new FocusedUiSummary { ControlType = "Edit", Name = "Text Editor", IsEditable = true });
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, "Pane", "", Rect.Empty, false));
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => preferredFallbackWindow;
    }
}
