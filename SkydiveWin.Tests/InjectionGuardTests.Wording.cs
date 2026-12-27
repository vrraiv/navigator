using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

/// <summary>
/// Wording the user reads on older surfaces: the send card, the script card and the labels drawn on screen. Each
/// send-card test pins the whole card for one of the eight places that can raise it.
/// </summary>
public sealed partial class InjectionGuardTests
{
    private static readonly AppSettings SendGuardOn = new() { GateMessagingSend = true, OverlayPreviewDelayMs = 50 };
    private static readonly WindowProbeInfo Discord = new(new IntPtr(203), "discord", "Chrome_WidgetWin_1", "#general - Discord", false, false);
    private const string GmailTitle = "Compose - Gmail - Google Chrome";
    private const string CantShowMessage = " Navigator can't show the message here, so check it in the window first.";
    private const string LineBreaksSend = " Line breaks in the text send it in most chat apps.";
    private const string WillPressEnter = " Navigator will press Enter to send it.";

    [Theory]
    [InlineData("ctrl+l", "Ctrl+L")]
    [InlineData("Enter", "Enter")]
    [InlineData("escape", "Esc")]
    [InlineData("shift+tab", "Shift+Tab")]
    [InlineData("control+shift+v", "Ctrl+Shift+V")]
    [InlineData("pgdn", "Page Down")]
    [InlineData("a", "A")]
    [InlineData("Ctrl++", "Ctrl++")]
    [InlineData("", "a key")]
    [InlineData("+ +", "a key")]
    public void Keys_AreShownAsAKeyboardLabelsThem(string key, string expected)
    {
        Assert.Equal(expected, UserFacingFormatter.FormatKeyForDisplay(key));
    }

    [Theory]
    [InlineData("left", null, "Save", "Clicking Save")]
    [InlineData("double", null, "report.pdf", "Double-clicking report.pdf")]
    [InlineData("right", null, "Desktop", "Right-clicking Desktop")]
    [InlineData("left", "Ctrl", "Row 3", "Ctrl+clicking Row 3")]
    [InlineData("left", null, "", "Clicking")]
    public void Clicks_AreDescribedInPlainWords(string button, string? modifier, string label, string expected)
    {
        Assert.Equal(expected, UserFacingFormatter.DescribeClick(button, modifier is null ? null : [modifier], label));
    }

    [Theory]
    [InlineData("slack", "general", true, "Slack", null)]
    [InlineData("OUTLOOK.EXE", "Inbox", true, "Outlook", null)]
    [InlineData("chrome", GmailTitle, true, "Chrome", "Gmail")]
    [InlineData("msedge", "Inbox - someone", true, "Edge", "a mail inbox")]
    [InlineData("chrome", "News", false, "this app", null)]
    public void MessagingPlaces_AreNamedInTheUsersTerms(string process, string title, bool matched, string appName, string? siteName)
    {
        Assert.Equal(matched, SendGuardPolicy.TryDescribeMessagingContext(process, title, out MessagingPlace place));
        Assert.Equal(appName, place.AppName);
        Assert.Equal(siteName, place.SiteName);
        Assert.Equal(matched && siteName is not null ? title : null, place.PageTitle);
    }

    [Theory]
    [InlineData("slack", "general")]
    [InlineData("OUTLOOK.EXE", "Inbox")]
    [InlineData("discord", "")]
    [InlineData("chrome", GmailTitle)]
    [InlineData("msedge", "Inbox - someone")]
    [InlineData("firefox", "Slack | general")]
    [InlineData("chrome", "Messages for web")]
    [InlineData("chrome", "News")]
    [InlineData("chrome", "")]
    [InlineData("notepad", "Gmail notes.txt")]
    [InlineData("", "Gmail")]
    public void MessagingPlaces_AgreeWithTheSendGuardsOwnTest(string process, string title)
    {
        // Two methods run the same match. If they ever disagreed, a card could read "Send this in this app?".
        Assert.Equal(
            SendGuardPolicy.IsMessagingContext(process, title, out _),
            SendGuardPolicy.TryDescribeMessagingContext(process, title, out _));
    }

    [Fact]
    public void ApprovalCard_ComposesItsOwnLinesInPlainWords()
    {
        var typed = new ApprovalRequest("Type this into Chrome?", "hello", "Why", ["Chrome"], false, 0, "TEXT TO TYPE", "Can't be unsent", "Where");
        Assert.Equal("TEXT TO TYPE", ApprovalCardText.ContentHeader(typed));
        Assert.Equal("Where: Chrome", ApprovalCardText.TargetLine(typed));
        Assert.Equal("Can't be unsent", ApprovalCardText.UndoNote(typed));

        // A trailing line break is not a second line.
        var message = typed with { RawCommand = "Hello team\n", ContentLabel = "MESSAGE" };
        Assert.Equal("MESSAGE", ApprovalCardText.ContentHeader(message));
        Assert.Equal("MESSAGE · 2 lines", ApprovalCardText.ContentHeader(message with { RawCommand = "Hi\nthere" }));

        // A script card keeps the hedge: the paths and the undo claim are the assistant's own.
        var script = new ApprovalRequest("Run this script?", "a\nb\nc", "Why", [@"C:\a", @"C:\b"], true, 0, "SCRIPT");
        Assert.Equal("SCRIPT · 3 lines", ApprovalCardText.ContentHeader(script));
        Assert.Equal(@"Expected to affect: C:\a, C:\b", ApprovalCardText.TargetLine(script));
        Assert.Equal("Navigator says this can be undone", ApprovalCardText.UndoNote(script));
        Assert.Equal("Navigator says this can't be undone", ApprovalCardText.UndoNote(script with { IsReversible = false }));

        Assert.Null(ApprovalCardText.TargetLine(script with { TargetPaths = [] }));
    }

    private static void AssertSendCard(ApprovalRequest request, string app, string label, string content, string reason, string affects)
    {
        Assert.Equal("Where", request.TargetLabel);
        Assert.Equal($"Send this in {app}?", request.Title);
        Assert.Equal(label, request.ContentLabel);
        Assert.Equal(content, request.RawCommand);
        Assert.Equal(reason, request.Reason);
        Assert.Equal([affects], request.TargetPaths);
        Assert.Equal("Can't be unsent", request.UndoNote);
    }

    [Theory]
    [InlineData("enter", "Enter", "discord", "#general - Discord", "Discord",
        "This would send a message or email in Discord.", "Discord")]
    [InlineData("Ctrl+Enter", "Ctrl+Enter", "chrome", GmailTitle, "Chrome",
        "This page looks like Gmail, so this would send a message or email.", "Chrome, on the page titled \"" + GmailTitle + "\"")]
    public async Task SendCard_ForASendKey(string key, string shownKey, string process, string title, string app, string why, string where)
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "press_key", $$"""{ "key": "{{key}}" }""")],
            new FakeWindowProbe(process == "chrome" ? Browser : Discord), approve: false, uia: new FakeUia(process, title), settings: SendGuardOn);

        ApprovalRequest request = Assert.Single(run.Approvals);
        AssertSendCard(request, app, "KEY TO PRESS", shownKey, why + CantShowMessage, where);
        Assert.False(request.IsReversible);
        Assert.Contains($"Needs your OK to send in {app}.", run.Activities);
        Assert.Contains("Okay \u2014 it wasn't sent.", run.Activities);
        Assert.Contains(AgentRunState.NeedsApproval, run.States);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);

        // The refusal goes back to the model as an error, in the same words as before.
        Assert.True(run.ToolResultIsError(1));
        Assert.Contains("User denied", run.ToolResult(1));
        Assert.Contains("to send inside", run.ToolResult(1));

        // The run then ends normally: the label is cleared and the closing toast is shown.
        Assert.True(run.HudHiddenCount >= 1);
        Assert.Contains("Done", run.Shown);
    }

    [Fact]
    public async Task SendCard_ForTypedTextWithALineBreak()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "type_text", """{ "text": "Hello team\n" }""")],
            new FakeWindowProbe(Chat), approve: false, uia: new FakeUia("slack", "general"), settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Slack", "MESSAGE", "Hello team\n",
            "This would send a message or email in Slack." + LineBreaksSend, "Slack");
        Assert.Contains("Okay \u2014 nothing was typed.", run.Activities);
        Assert.Equal(0, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task SendCard_ForTypedTextThenEnter()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "type_text", """{ "text": "hi", "commit": "enter" }""")],
            new FakeWindowProbe(Chat), approve: false, uia: new FakeUia("slack", "general"), settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Slack", "MESSAGE", "hi",
            "This would send a message or email in Slack." + WillPressEnter, "Slack");
        Assert.Contains("Okay \u2014 it wasn't sent.", run.Activities);
        Assert.Equal("hi".Length, run.Input.SuppressedKeyDownCount); // typed, not sent
    }

    [Fact]
    public async Task SendCard_ForTextIntoAFieldWithALineBreak()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "type_into_element", """{ "element_id": 4, "snapshot_id": 1, "text": "On my way\n" }""")],
            new FakeWindowProbe(Chat), approve: false,
            uia: new FakeUia("slack", "general", [new UiElementInfo { Id = 4, Name = "Message", ControlType = "Edit", X = 100, Y = 700, Width = 600, Height = 40 }]),
            settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Slack", "MESSAGE", "On my way\n",
            "This would send a message or email in Slack." + LineBreaksSend, "Slack");
        Assert.Contains("Okay \u2014 nothing was typed.", run.Activities);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task SendCard_ForTextIntoAFieldThenEnter()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "type_into_element", """{ "element_id": 4, "snapshot_id": 1, "text": "ok", "commit": "enter" }""")],
            new FakeWindowProbe(Chat), approve: false,
            uia: new FakeUia("slack", "general", [new UiElementInfo { Id = 4, Name = "Message", ControlType = "Edit", X = 100, Y = 700, Width = 600, Height = 40 }]),
            settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Slack", "MESSAGE", "ok",
            "This would send a message or email in Slack." + WillPressEnter, "Slack");
        Assert.Equal("ok".Length, run.Input.SuppressedKeyDownCount);
    }

    [Fact]
    public async Task SendCard_ForASendButtonInWebmail_SaysWhatThePageLooksLikeAndQuotesItsTitle()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "click_element", """{ "element_id": 7, "snapshot_id": 1 }""")],
            new FakeWindowProbe(Browser), approve: false,
            uia: new FakeUia("chrome", GmailTitle, [new UiElementInfo { Id = 7, Name = "Send", ControlType = "Button", X = 900, Y = 700, Width = 80, Height = 32 }]),
            settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Chrome", "BUTTON", "Send",
            "This page looks like Gmail, so this would send a message or email.",
            $"Chrome, on the page titled \"{GmailTitle}\"");
        Assert.Contains("Needs your OK to send in Chrome.", run.Activities);
    }

    [Fact]
    public async Task SendCard_ForASendButtonClickedByPosition()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "click", """{ "x": 1220, "y": 815, "label": "Send" }""")],
            new FakeWindowProbe(Discord), approve: false,
            uia: new FakeUia("discord", "#general - Discord", [new UiElementInfo { Id = 1, Name = "Send", ControlType = "Button", X = 1200, Y = 800, Width = 60, Height = 30 }]),
            settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Discord", "BUTTON", "Send",
            "This would send a message or email in Discord.", "Discord");
    }

    [Fact]
    public async Task SendCard_ForASendButtonSeenOnlyUnderThePointer()
    {
        var run = await RunScenarioAsync(
            [ToolUse("t", "click_point", """{ "x": 400, "y": 300, "label": "Continue" }""")],
            new FakeWindowProbe(Browser), approve: false,
            uia: new FakeUia("chrome", GmailTitle, nameUnderPointer: "Send"), settings: SendGuardOn);

        AssertSendCard(Assert.Single(run.Approvals), "Chrome", "BUTTON", "Send",
            "This page looks like Gmail, so this would send a message or email.",
            $"Chrome, on the page titled \"{GmailTitle}\"");
        Assert.DoesNotContain("Click \"Send\"", run.Approvals[0].Title); // the send card, not the button-label card
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task SendCard_SaysWhenThereWasNoAnswer_AndWhenItContinues()
    {
        var noAnswer = await RunScenarioAsync(
            [ToolUse("t", "press_key", """{ "key": "Enter" }""")],
            new FakeWindowProbe(Discord), approve: false, uia: new FakeUia("discord", "#general - Discord"),
            settings: SendGuardOn, denySource: "Timed out (default deny)");
        Assert.Contains("No answer, so it wasn't sent.", noAnswer.Activities);

        var approved = await RunScenarioAsync(
            [ToolUse("t", "press_key", """{ "key": "Enter" }""")],
            new FakeWindowProbe(Discord), approve: true, uia: new FakeUia("discord", "#general - Discord"), settings: SendGuardOn);
        Assert.Contains("Thanks \u2014 continuing.", approved.Activities);
        Assert.Equal(1, approved.Input.SuppressedKeyDownCount);

        var cannotAsk = await RunScenarioAsync(
            [ToolUse("t", "press_key", """{ "key": "Enter" }""")],
            new FakeWindowProbe(Discord), approve: null, uia: new FakeUia("discord", "#general - Discord"), settings: SendGuardOn);
        Assert.Contains("Couldn't ask for your OK, so it wasn't sent.", cannotAsk.Activities);
    }

    [Fact]
    public async Task ScriptCard_AsksAQuestionAndSaysWhatHappened()
    {
        const string script = """{ "command": "Write-Output 'x'", "reason": "Rename the report", "target_paths": [], "reversible": true }""";
        var run = await RunScenarioAsync(
            [ToolUse("t", "run_powershell_mutate", script)],
            new FakeWindowProbe(Notepad), approve: false, uia: new FakeUia("explorer", "Documents"));

        ApprovalRequest request = Assert.Single(run.Approvals);
        Assert.Equal("Run this script?", request.Title);
        Assert.Equal("SCRIPT", request.ContentLabel);
        Assert.Equal("Write-Output 'x'", request.RawCommand); // the script itself stays visible
        Assert.Contains("Waiting for your OK", run.Shown);
        Assert.Contains("Needs your OK: Rename the report", run.Activities);
        Assert.Contains("Okay \u2014 nothing was run.", run.Activities);

        // What goes back to the model is unchanged.
        Assert.Contains("User denied the mutating PowerShell command", run.ToolResult(1));
    }

    [Fact]
    public async Task ClickWithNoLabel_ShowsNoToolNameOrPosition()
    {
        // The model may leave the label out. The log keeps the tool name and position; the screen does not.
        var run = await RunScenarioAsync(
            [
                ToolUse("a", "click_point", """{ "x": 400, "y": 300 }"""),
                ToolUse("b", "drag", """{ "start_x": 100, "start_y": 100, "end_x": 300, "end_y": 300 }""")
            ],
            new FakeWindowProbe(Notepad), approve: true, uia: new FakeUia("notepad", "Untitled"));

        Assert.DoesNotContain(run.Shown, line => line.Contains("click_point") || line.Contains("400") || line.Contains("->"));

        // A modifier with no label must not leave a half-finished badge such as "Ctrl+".
        var held = await RunScenarioAsync(
            [ToolUse("c", "click_point", """{ "x": 400, "y": 300, "modifiers": ["Ctrl"] }""")],
            new FakeWindowProbe(Notepad), approve: true, uia: new FakeUia("notepad", "Untitled"));
        Assert.DoesNotContain(held.Shown, line => line.TrimEnd().EndsWith('+'));
        Assert.Contains("Ctrl+clicking", held.Shown);
        Assert.DoesNotContain(run.Activities, line => line.Contains("click_point") || line.Contains("400"));
        Assert.Contains("Dragging", run.Shown);
    }

    [Fact]
    public async Task DryRun_PreviewsUsePlainWords()
    {
        var elements = new List<UiElementInfo>
        {
            new() { Id = 3, Name = "Save", ControlType = "Button", X = 300, Y = 200, Width = 80, Height = 30 },
            new() { Id = 4, Name = "Subject", ControlType = "Edit", X = 300, Y = 260, Width = 300, Height = 30 }
        };
        const string script = """{ "command": "Write-Output 'x'", "reason": "Rename the report", "target_paths": [], "reversible": true }""";
        var run = await RunScenarioAsync(
            [
                ToolUse("a", "click_element", """{ "element_id": 3, "snapshot_id": 1 }"""),
                ToolUse("b", "click_point", """{ "x": 400, "y": 300, "label": "Menu" }"""),
                ToolUse("c", "click_point", """{ "x": 400, "y": 300 }"""),
                ToolUse("d", "type_into_element", """{ "element_id": 4, "snapshot_id": 1, "text": "Hello" }"""),
                ToolUse("e", "press_key", """{ "key": "ctrl+s" }"""),
                ToolUse("f", "scroll", """{ "x": 400, "y": 300, "direction": "down", "amount": 3 }"""),
                ToolUse("g", "drag", """{ "start_x": 100, "start_y": 100, "end_x": 300, "end_y": 300, "label": "Slider" }"""),
                ToolUse("h", "run_powershell_mutate", script)
            ],
            new FakeWindowProbe(Notepad), approve: true, uia: new FakeUia("notepad", "Untitled", elements), dryRun: true);

        // Every label shown in a Dry Run has already passed the plain-language check in the helper.
        Assert.Contains("Preview: Save", run.Shown);
        Assert.Contains("Preview: Menu", run.Shown);
        Assert.Contains("Preview", run.Shown);
        Assert.Contains("Preview: Type into Subject", run.Shown);
        Assert.Contains("Pressing Ctrl+S", run.Shown);
        Assert.Contains("Preview: Scrolling down", run.Shown);
        Assert.Contains("Preview: Slider", run.Shown);
        Assert.Contains("Preview: Rename the report", run.Shown);
        Assert.Empty(run.Approvals);
        Assert.Equal(0, run.Input.SuppressedEventCount);
    }

    [Fact]
    public async Task OnScreenLabels_UsePlainWords()
    {
        var elements = new List<UiElementInfo>
        {
            new() { Id = 3, Name = "Save", ControlType = "Button", X = 300, Y = 200, Width = 80, Height = 30 },
            new() { Id = 4, Name = "Subject", ControlType = "Edit", X = 300, Y = 260, Width = 300, Height = 30 }
        };
        var run = await RunScenarioAsync(
            [
                ToolUse("a", "click_element", """{ "element_id": 3, "snapshot_id": 1 }"""),
                ToolUse("b", "press_key", """{ "key": "ctrl+l" }"""),
                ToolUse("c", "scroll", """{ "x": 400, "y": 300, "direction": "down", "amount": 3 }"""),
                ToolUse("d", "type_into_element", """{ "element_id": 4, "snapshot_id": 1, "text": "Hello" }""")
            ],
            new FakeWindowProbe(Notepad), approve: true, uia: new FakeUia("notepad", "Untitled", elements));

        Assert.Contains("Clicking Save", run.Shown);
        Assert.Contains("Save", run.Shown);                 // the highlight on the button, with no element number
        Assert.Contains("Pressing Ctrl+L", run.Shown);
        Assert.Contains("Scrolling down", run.Shown);
        Assert.Contains("Typing into Subject", run.Shown);
        Assert.Contains("Type into Subject", run.Shown);    // the highlight on the field
    }
}
