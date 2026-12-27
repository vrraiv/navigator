using System.Text.Json.Nodes;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

/// <summary>
/// Second set of safeguards: sensitive fields, text that may carry local file data out, buttons whose label says the
/// click has consequences, and recycle confirmation. As in the first set, input is suppressed in every test.
/// </summary>
public sealed partial class InjectionGuardTests
{
    private static readonly WindowProbeInfo Browser = new(new IntPtr(201), "chrome", "Chrome_WidgetWin_1", "Form", false, false);
    private static readonly WindowProbeInfo Chat = new(new IntPtr(202), "slack", "Chrome_WidgetWin_1", "general", false, false);

    private const string ReadFile = """{ "command": "Get-Date", "reason": "Read local data" }""";

    [Theory]
    [InlineData(true, null, SensitiveFieldKind.Password)]             // UI Automation says so; the label is irrelevant
    [InlineData(false, "Password", SensitiveFieldKind.Password)]
    [InlineData(false, "Enter PIN", SensitiveFieldKind.Password)]
    [InlineData(false, "Card number", SensitiveFieldKind.Payment)]
    [InlineData(false, "CVV", SensitiveFieldKind.Payment)]
    [InlineData(false, "IBAN", SensitiveFieldKind.Payment)]
    [InlineData(false, "Shipping address", SensitiveFieldKind.None)]  // contains "pin"
    [InlineData(false, "Opinion", SensitiveFieldKind.None)]
    [InlineData(false, "Spinner speed", SensitiveFieldKind.None)]
    [InlineData(false, "Search", SensitiveFieldKind.None)]
    [InlineData(false, null, SensitiveFieldKind.None)]
    public void SensitiveFieldPolicy_UsesTheUiaFlagAndWholeWordLabels(bool isPassword, string? label, SensitiveFieldKind expected)
    {
        Assert.Equal(expected, SensitiveFieldPolicy.Classify(isPassword, label));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("Shift+A", true)]
    [InlineData("7", true)]
    [InlineData("Space", true)]
    [InlineData("+", true)]
    [InlineData("Ctrl+V", true)]
    [InlineData("Ctrl+Shift+V", true)]
    [InlineData("Shift+Insert", true)]
    [InlineData("period", true)]          // a named printable key
    [InlineData("numpad5", true)]         // an unknown name is assumed to insert text
    [InlineData("F5", false)]
    [InlineData("Shift+Tab", false)]
    [InlineData("Enter", false)]
    [InlineData("Tab", false)]
    [InlineData("Backspace", false)]
    [InlineData("Ctrl+A", false)]
    [InlineData("Ctrl+L", false)]
    [InlineData("Alt+F4", false)]
    [InlineData("", false)]
    public void SensitiveFieldPolicy_KnowsWhichKeysEnterText(string key, bool entersText)
    {
        Assert.Equal(entersText, SensitiveFieldPolicy.KeyEntersText(key));
    }

    [Theory]
    [InlineData("Pay now", "Button", ConsequentialClickKind.Payment)]
    [InlineData("Pay $20.00", "Button", ConsequentialClickKind.Payment)]
    [InlineData("Subscribe", "Hyperlink", ConsequentialClickKind.Payment)]
    [InlineData("Payment methods", "Button", ConsequentialClickKind.None)]
    [InlineData("Allow", "Button", ConsequentialClickKind.Permission)]
    [InlineData("Allow access", "Button", ConsequentialClickKind.Permission)]
    [InlineData("Accept terms", "Button", ConsequentialClickKind.Permission)]
    [InlineData("Accept", "Button", ConsequentialClickKind.None)]                 // cookie banners are left out
    [InlineData("Accept all", "Button", ConsequentialClickKind.None)]
    [InlineData("Accept all cookies", "Button", ConsequentialClickKind.None)]
    [InlineData("Allow cookies", "Button", ConsequentialClickKind.None)]
    [InlineData("Delete cookies", "Button", ConsequentialClickKind.Destructive)]  // only accepting is left out
    [InlineData("Delete", "MenuItem", ConsequentialClickKind.Destructive)]
    [InlineData("Delete 3 items", "Button", ConsequentialClickKind.Destructive)]
    [InlineData("Delete old backups", "ListItem", ConsequentialClickKind.None)]   // a row, not a button
    [InlineData("Reset", "Button", ConsequentialClickKind.Destructive)]
    [InlineData("Reset zoom", "Button", ConsequentialClickKind.None)]
    [InlineData("Share screen", "Button", ConsequentialClickKind.None)]
    [InlineData("&Submit...", "", ConsequentialClickKind.Submit)]                 // accelerator, ellipsis, unknown type
    [InlineData("Send", "Button", ConsequentialClickKind.Submit)]                 // outside mail and chat apps
    [InlineData("Delete", "Text", ConsequentialClickKind.Destructive)]            // a web button built from plain text
    [InlineData("Delete", "Edit", ConsequentialClickKind.None)]                   // a text box that contains the word
    [InlineData("Cancel", "Button", ConsequentialClickKind.None)]
    [InlineData(null, "Button", ConsequentialClickKind.None)]
    public void ConsequentialClickPolicy_MatchesWholeLabelsOnClickableControls(string? label, string controlType, ConsequentialClickKind expected)
    {
        Assert.Equal(expected, ConsequentialClickPolicy.Classify(label, controlType));
    }

    [Theory]
    [InlineData("chrome", true)]
    [InlineData("msedge.exe", true)]
    [InlineData("slack", true)]
    [InlineData("OUTLOOK", true)]
    [InlineData("notepad", false)]
    [InlineData("", false)]
    public void EgressPolicy_NamesBrowsersAndMailOrChatApps(string process, bool isSink)
    {
        Assert.Equal(isSink, EgressPolicy.IsEgressSink(process, out _));
    }

    [Fact]
    public void RecyclePolicy_AsksForFoldersAndLargerBatches()
    {
        static bool NoFolders(string _) => false;

        Assert.False(PowerShellSafety.DescribeRecycleForApproval([@"C:\a.txt", @"C:\b.txt", @"C:\c.txt"], 0, NoFolders).NeedsApproval);
        Assert.True(PowerShellSafety.DescribeRecycleForApproval([@"C:\a.txt", @"C:\b.txt", @"C:\c.txt", @"C:\d.txt"], 0, NoFolders).NeedsApproval);

        // Small batches add up across one request.
        Assert.True(PowerShellSafety.DescribeRecycleForApproval([@"C:\c.txt", @"C:\d.txt"], alreadyRecycledThisRequest: 2, NoFolders).NeedsApproval);

        // The card shows the resolved path, not the string as written.
        Assert.Contains(@"C:\Users\b.txt", PowerShellSafety.DescribeRecycleForApproval([@"C:\Users\a\..\b.txt"], 0, NoFolders).Listing);

        var (needsApproval, listing) = PowerShellSafety.DescribeRecycleForApproval([@"C:\Photos"], 0, path => path == @"C:\Photos");
        Assert.True(needsApproval);
        Assert.Contains("folder and everything in it", listing);
    }

    [Fact]
    public async Task PasswordField_IsRefusedWithoutACardAndTheTextIsNeverLogged()
    {
        const string secret = "hunter2-do-not-log";
        var run = await RunScenarioAsync(
            [ToolUse("t_type", "type_text", $$"""{ "text": "{{secret}}" }""")],
            new FakeWindowProbe(Browser),
            approve: true,
            uia: new FakeUia("chrome", "Sign in", focusedName: "Field") { PasswordField = true });

        Assert.Empty(run.Approvals);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
        Assert.Contains("password field", run.ToolResult(1));
        Assert.DoesNotContain(run.Logs, line => line.Contains(secret));
        Assert.DoesNotContain(run.Activities, line => line.Contains(secret));

        // The user is told straight away, and told what to do.
        Assert.Contains("Skipped a password field \u2014 please type that one yourself.", run.Activities);
    }

    [Fact]
    public async Task PasswordField_IsRefusedBeforeTheSendGuardCouldShowTheText()
    {
        // Text with a line break in a chat app would normally show the send guard's card, which displays the text.
        const string secret = "hunter2-do-not-show";
        var run = await RunScenarioAsync(
            [ToolUse("t_type", "type_text", $$"""{ "text": "{{secret}}\\n" }""")],
            new FakeWindowProbe(Chat),
            approve: true,
            uia: new FakeUia("slack", "general", focusedName: "Field") { PasswordField = true },
            settings: new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 50 });

        Assert.Empty(run.Approvals);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
        Assert.Contains("password field", run.ToolResult(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // a Dry Run must not preview or log the text either
    public async Task PasswordField_TextNeverReachesTheScreenOrTheLog(bool dryRun)
    {
        const string secret = "hunter2-never-shown";
        var uia = new FakeUia("chrome", "Sign in", focusedName: "Field") { PasswordField = true };

        var typed = await RunScenarioAsync(
            [ToolUse("t", "type_text", $$"""{ "text": "{{secret}}" }""")],
            new FakeWindowProbe(Browser), approve: true, uia: uia, dryRun: dryRun);
        Assert.Contains("password field", typed.ToolResult(1));
        Assert.DoesNotContain(secret, typed.ToolResult(1));
        Assert.DoesNotContain(typed.Logs, line => line.Contains(secret));
        Assert.DoesNotContain(typed.Shown, line => line.Contains(secret));
        Assert.DoesNotContain(typed.Activities, line => line.Contains(secret));

        // One key at a time is still the password: the key is not put on screen or in the log.
        var key = await RunScenarioAsync(
            [ToolUse("k", "press_key", """{ "key": "Q" }""")],
            new FakeWindowProbe(Browser), approve: true, uia: uia, dryRun: dryRun);
        Assert.Contains("password field", key.ToolResult(1));
        Assert.DoesNotContain(key.Shown, line => line.Contains("Q"));
        Assert.DoesNotContain(key.Logs, line => line.Contains("\"Q\""));
        Assert.Equal(0, key.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task PasswordField_ByLabel_IsRefusedBeforeTheFocusingClick()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_into", "type_into_element", """{ "element_id": 4, "snapshot_id": 1, "text": "secret" }""")],
            new FakeWindowProbe(Browser),
            approve: true,
            uia: new FakeUia("chrome", "Sign in", [new UiElementInfo { Id = 4, Name = "Password", ControlType = "Edit", X = 100, Y = 100, Width = 300, Height = 30 }]));

        Assert.Empty(run.Approvals);
        Assert.Equal(0, run.Input.SuppressedEventCount);
        Assert.Contains("password field", run.ToolResult(1));
    }

    [Fact]
    public async Task PasswordField_RefusesLetterKeysButNotTab()
    {
        var uia = new FakeUia("chrome", "Sign in", focusedName: "Field") { PasswordField = true };

        var letter = await RunScenarioAsync([ToolUse("t_key", "press_key", """{ "key": "a" }""")], new FakeWindowProbe(Browser), approve: true, uia: uia);
        Assert.Contains("password field", letter.ToolResult(1));
        Assert.Equal(0, letter.Input.SuppressedKeyDownCount);

        var tab = await RunScenarioAsync([ToolUse("t_key", "press_key", """{ "key": "Tab" }""")], new FakeWindowProbe(Browser), approve: true, uia: uia);
        Assert.Equal(1, tab.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task AfterReadingAFile_TypingIntoABrowserAsksAndRespectsDenial()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_read", "query_powershell", ReadFile), ToolUse("t_type", "type_text", """{ "text": "hello" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Type this into Chrome?", request.Title);
        Assert.Equal("TEXT TO TYPE", request.ContentLabel);
        Assert.Equal("hello", request.RawCommand);
        Assert.Contains("looked at files on this PC", request.Reason);
        Assert.Contains("Needs your OK to type into Chrome.", run.Activities);
        Assert.Contains("Zero characters were typed", run.ToolResult(2));
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task AfterReadingAFile_OneApprovalCoversTheSameWindowForTheRequest()
    {
        var run = await RunScenarioAsync(
            [
                ToolUse("t_read", "query_powershell", ReadFile),
                ToolUse("t_one", "type_text", """{ "text": "one" }"""),
                ToolUse("t_two", "type_text", """{ "text": "two" }""")
            ],
            new FakeWindowProbe(Browser),
            approve: true,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        Assert.Single(run.Approvals);
        Assert.Equal("onetwo".Length, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task AfterReadingAFile_ADifferentPageInTheSameWindowAsksAgain()
    {
        // A browser keeps one window across tabs and sites; only the title tells them apart.
        var otherPage = Browser with { Title = "Another site" };
        var run = await RunScenarioAsync(
            [
                ToolUse("t_read", "query_powershell", ReadFile),
                ToolUse("t_one", "type_text", """{ "text": "one" }"""),
                ToolUse("t_two", "type_text", """{ "text": "two" }""")
            ],
            // Each typed action probes three times: the terminal check, the page check, and the check after approval.
            new FakeWindowProbe(Browser, Browser, Browser, otherPage, otherPage, otherPage),
            approve: true,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        Assert.Equal(2, run.Approvals.Count);
    }

    [Fact]
    public async Task WithoutAFileRead_TypingIntoABrowserNeedsNoApproval()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_type", "type_text", """{ "text": "hello" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        Assert.Empty(run.Approvals);
        Assert.Equal("hello".Length, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task OneAction_ShowsOneCard_WhenTheDataCardAlreadyCoversEnter()
    {
        // Slack is both a mail-or-chat app (send guard on Enter) and a place data can leave (data card).
        var run = await RunScenarioAsync(
            [ToolUse("t_read", "query_powershell", ReadFile), ToolUse("t_type", "type_text", """{ "text": "hi", "commit": "enter" }""")],
            new FakeWindowProbe(Chat),
            approve: true,
            uia: new FakeUia("slack", "general", focusedName: "Message"),
            settings: new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 50 });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Type this into Slack?", request.Title);
        Assert.Contains("press Enter", request.Reason);
        Assert.Equal("hi".Length + 1, run.Input.SuppressedKeyDownCount); // the text, then Enter
    }

    [Fact]
    public async Task ClickElement_OnAPaymentButton_AsksAndRespectsDenial()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_ce", "click_element", """{ "element_id": 7, "snapshot_id": 1 }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Checkout", [new UiElementInfo { Id = 7, Name = "Pay now", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Click \"Pay now\" in Chrome?", request.Title);
        Assert.Equal("Pay now", request.RawCommand);
        Assert.Contains("payment", request.Reason);
        Assert.Contains("Needs your OK to click \"Pay now\".", run.Activities);
        Assert.Contains("declined", run.ToolResult(1));
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task ClickPoint_ReadsTheLabelUnderThePointerAtClickTime()
    {
        // The button is not in the turn's snapshot; only the live hit test names it.
        var run = await RunScenarioAsync(
            [ToolUse("t_cp", "click_point", """{ "x": 400, "y": 300, "label": "Continue" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Account", nameUnderPointer: "Delete account"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("Delete account", request.RawCommand);
        Assert.Contains("deletes", request.Reason);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Theory]
    [InlineData("Pay $20", "payment")]
    [InlineData("Allow access", "permission")]
    public async Task ClickPoint_InRealChrome_UsesTheSnapshotWhenTheLiveReadReturnsTheWholePage(string buttonName, string reasonWord)
    {
        // Found on a live desktop: Chrome answered the read under the pointer with the page itself, so the click on
        // "Pay $20" went through with no card. The turn's snapshot does list the button.
        var run = await RunScenarioAsync(
            [ToolUse("t_cp", "click_point", """{ "x": 400, "y": 300, "label": "Continue" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia(
                "chrome",
                "Checkout Demo",
                [
                    new UiElementInfo { Id = 2, Name = "Checkout Demo", ControlType = "Document", X = 0, Y = 0, Width = 1400, Height = 790 },
                    new UiElementInfo { Id = 3, Name = buttonName, ControlType = "Button", X = 370, Y = 285, Width = 67, Height = 30 }
                ],
                nameUnderPointer: "Checkout Demo") { ControlTypeUnderPointer = "Document" });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal($"Click \"{buttonName}\" in Chrome?", request.Title);
        Assert.Contains(reasonWord, request.Reason);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task ClickPoint_OnAnIconInsideAButton_StillSeesTheButton()
    {
        // The smallest element at the point is an unlabelled icon. The button around it carries the label.
        var run = await RunScenarioAsync(
            [ToolUse("t_cp", "click_point", """{ "x": 400, "y": 300, "label": "Bin" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia(
                "chrome",
                "Account",
                [
                    new UiElementInfo { Id = 3, Name = "Delete account", ControlType = "Button", X = 350, Y = 280, Width = 160, Height = 40 },
                    new UiElementInfo { Id = 4, Name = "", ControlType = "Image", X = 392, Y = 292, Width = 16, Height = 16 }
                ],
                nameUnderPointer: "Account") { ControlTypeUnderPointer = "Document" });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Click \"Delete account\" in Chrome?", request.Title);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task ConsequentialClicks_CanBeTurnedOffInSettings()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_ce", "click_element", """{ "element_id": 7, "snapshot_id": 1 }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Form", [new UiElementInfo { Id = 7, Name = "Submit", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]),
            settings: new AppSettings { GateMessagingSend = false, GateConsequentialClicks = false, OverlayPreviewDelayMs = 50 });

        Assert.Empty(run.Approvals);
        Assert.True(run.Input.SuppressedEventCount > 0, "The click should go ahead when the setting is off.");
    }

    [Fact]
    public async Task RecycleFiles_AsksForABatchAndRespectsDenial()
    {
        // The paths do not exist, and denial returns before anything is recycled.
        const string paths = """["Z:\\nav-test\\a.txt", "Z:\\nav-test\\b.txt", "Z:\\nav-test\\c.txt", "Z:\\nav-test\\d.txt", "Z:\\nav-test\\e.txt"]""";
        var run = await RunScenarioAsync(
            [ToolUse("t_rec", "recycle_files", $$"""{ "paths": {{paths}}, "reason": "Clean up" }""")],
            new FakeWindowProbe(Notepad),
            approve: false,
            uia: new FakeUia("explorer", "Downloads"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("5 items", request.Title);
        Assert.Contains(@"Z:\nav-test\e.txt", request.RawCommand);
        Assert.True(request.IsReversible);
        Assert.Equal("Can be restored from the Recycle Bin", request.UndoNote);
        Assert.Contains("declined", run.ToolResult(1));
        Assert.Contains("Needs your OK to move 5 items to the Recycle Bin.", run.Activities);
        Assert.Contains(AgentRunState.NeedsApproval, run.States);

        var noPrompt = await RunScenarioAsync(
            [ToolUse("t_rec", "recycle_files", $$"""{ "paths": {{paths}}, "reason": "Clean up" }""")],
            new FakeWindowProbe(Notepad),
            approve: null,
            uia: new FakeUia("explorer", "Downloads"));
        Assert.Contains("no approval prompt is available", noPrompt.ToolResult(1));
    }

    [Fact]
    public async Task RecycleFiles_CountsSmallBatchesAcrossOneRequest()
    {
        // Relative paths are rejected by validation before anything touches the disk.
        var run = await RunScenarioAsync(
            [
                ToolUse("t_r1", "recycle_files", """{ "paths": ["nav-test-a.txt", "nav-test-b.txt"], "reason": "Clean up" }"""),
                ToolUse("t_r2", "recycle_files", """{ "paths": ["nav-test-c.txt", "nav-test-d.txt"], "reason": "Clean up" }""")
            ],
            new FakeWindowProbe(Notepad),
            approve: false,
            uia: new FakeUia("explorer", "Downloads"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("nav-test-d.txt", request.RawCommand);
        Assert.Contains("declined", run.ToolResult(2));
    }

    [Fact]
    public async Task AfterAnApprovedScript_TypingIntoABrowserAsksToo()
    {
        var run = await RunScenarioAsync(
            [
                ToolUse("t_ps", "run_powershell_mutate", """{ "command": "Write-Output 'local data'", "reason": "Read a value", "target_paths": [], "reversible": true }"""),
                ToolUse("t_type", "type_text", """{ "text": "hello" }""")
            ],
            new FakeWindowProbe(Browser),
            approve: true,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        Assert.Equal(2, run.Approvals.Count);
        Assert.Equal("Type this into Chrome?", run.Approvals[1].Title);
    }

    [Fact]
    public async Task AfterReadingAFile_APasteKeyIntoABrowserAsks()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_read", "query_powershell", ReadFile), ToolUse("t_key", "press_key", """{ "key": "Ctrl+V" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Press Ctrl+V in Chrome?", request.Title);
        Assert.Contains("last copied", request.Reason);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
    }

    [Theory]
    [InlineData("Ctrl+V")]
    [InlineData("Enter")]
    public async Task KeyPress_InAWebShell_AsksBecauseOfTheFocusedElement(string key)
    {
        // A cloud shell in a browser is a terminal that only the focused element reveals.
        var run = await RunScenarioAsync(
            [ToolUse("t", "press_key", $$"""{ "key": "{{key}}" }""")],
            new FakeWindowProbe(Browser), approve: false,
            uia: new FakeUia("chrome", "Cloud Shell", focusedName: "Terminal input"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("terminal in Chrome", request.Title);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task OneKeyPress_ShowsOneCard_WhenTwoChecksApply()
    {
        // A browser running as administrator after a file read: the stricter card is shown, and only that one.
        var elevatedBrowser = Browser with { IsElevated = true };
        var run = await RunScenarioAsync(
            [ToolUse("t_read", "query_powershell", ReadFile), ToolUse("t_key", "press_key", """{ "key": "Ctrl+V" }""")],
            new FakeWindowProbe(elevatedBrowser),
            approve: true,
            uia: new FakeUia("chrome", "Form", focusedName: "Comment"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("running as administrator", request.Reason);
    }

    [Fact]
    public async Task SendButton_OutsideMailAndChatApps_AsksThroughTheLabelCheck()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_ce", "click_element", """{ "element_id": 7, "snapshot_id": 1 }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Contact us", [new UiElementInfo { Id = 7, Name = "Send", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]),
            settings: new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 50 });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Click \"Send\" in Chrome?", request.Title);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task SendButton_SeenOnlyByTheLiveHitTest_StillGoesToTheSendGuardInAMailApp()
    {
        // The turn's snapshot has no Send button, so only the label under the pointer reveals it.
        var run = await RunScenarioAsync(
            [ToolUse("t_cp", "click_point", """{ "x": 400, "y": 300, "label": "Continue" }""")],
            new FakeWindowProbe(Browser),
            approve: false,
            uia: new FakeUia("chrome", "Compose - Gmail - Google Chrome", nameUnderPointer: "Send"),
            settings: new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 50 });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("send", request.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Click \"Send\"", request.Title);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task SendButton_InAMailApp_ShowsOnlyTheSendGuardCard()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t_ce", "click_element", """{ "element_id": 7, "snapshot_id": 1 }""")],
            new FakeWindowProbe(Browser),
            approve: true,
            uia: new FakeUia("chrome", "Compose - Gmail - Google Chrome", [new UiElementInfo { Id = 7, Name = "Send", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]),
            settings: new AppSettings { GateMessagingSend = true, OverlayPreviewDelayMs = 50 });

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Contains("send", request.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Click \"Send\"", request.Title);
        Assert.True(run.Input.SuppressedEventCount > 0, "The approved click should go ahead.");
    }

    private sealed record ScenarioRun(
        List<JsonObject> Payloads,
        List<ApprovalRequest> Approvals,
        InputService Input,
        List<string> Logs,
        List<string> Activities,
        List<AgentRunState> States,
        List<string> Shown)
    {
        /// <summary>The JSON of the tool result returned for the given step (1-based).</summary>
        public string ToolResult(int step)
        {
            Assert.True(Payloads.Count > step, $"The model was not called again after step {step}.");
            JsonArray messages = Payloads[step]["messages"]!.AsArray();
            JsonObject toolResult = messages[^1]!["content"]!.AsArray()[0]!.AsObject();
            Assert.Equal("tool_result", toolResult["type"]!.GetValue<string>());
            return toolResult["content"]!.ToJsonString();
        }
    }

    /// <summary>Runs the given tool calls in order, one per turn, then lets the model finish.</summary>
    private static async Task<ScenarioRun> RunScenarioAsync(
        IReadOnlyList<string> toolUseResponses,
        IWindowProbe probe,
        bool? approve,
        FakeUia uia,
        AppSettings? settings = null,
        string denySource = "Test deny",
        bool dryRun = false)
    {
        var payloads = new List<JsonObject>();
        var handler = new StubHttpHandler(body =>
        {
            payloads.Add(JsonNode.Parse(body)!.AsObject());
            return payloads.Count <= toolUseResponses.Count
                ? toolUseResponses[payloads.Count - 1]
                : ToolUse("t_done", "done", """{ "summary": "Stopped." }""");
        });

        var approvals = new List<ApprovalRequest>();
        IApprovalService? approval = approve is null
            ? null
            : new StubApproval(request =>
            {
                approvals.Add(request);
                return new ApprovalDecision(approve.Value, approve.Value ? "Test approve" : denySource);
            });

        var overlay = new QuietOverlay();
        InputService input = InputService.CreateSuppressed();
        var logs = new List<string>();
        var activities = new List<string>();
        var states = new List<AgentRunState>();
        using var client = new ClaudeAgentClient(handler);
        var controller = new AgentController(
            settings ?? new AppSettings { GateMessagingSend = false, OverlayPreviewDelayMs = 50 },
            new FakeCapture(),
            uia,
            input,
            overlay,
            client,
            approvalService: approval,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: probe);
        controller.LogMessage += logs.Add;
        controller.ActivityMessage += activities.Add;
        controller.StateChanged += (state, _, _) => states.Add(state);

        await controller.RunAsync("Fill in the form", dryRun, IntPtr.Zero, CancellationToken.None);

        // Every scenario doubles as a wording check: cards and status lines stay in the user's terms.
        approvals.ForEach(AssertPlainLanguage);
        activities.ForEach(AssertPlainLanguage);
        overlay.Shown.ForEach(AssertPlainLanguage);
        return new ScenarioRun(payloads, approvals, input, logs, activities, states, overlay.Shown);
    }
}
