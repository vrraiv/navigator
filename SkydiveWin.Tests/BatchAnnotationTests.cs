using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

public sealed class BatchAnnotationTests
{
    private static readonly ScreenScaleMap Map1080p = new(0, 0, 1920, 1080, 1408, 792);

    // -------------------------------------------------------------------------
    // 1. Parsing & Geometry (completely screen-free)
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseBatchAnnotations_ParsesMixedStylesDefaultsOverridesAndClampsBounds()
    {
        JsonObject input = JsonNode.Parse("""
        {
          "clear_existing": true,
          "persist": true,
          "anchor_to_window": true,
          "marks": [
            { "x": 100, "y": 120, "width": 200, "height": 40, "style": "highlight", "color": "amber", "label": "Metric A" },
            { "x": 100, "y": 180, "width": 240, "height": 22, "style": "underline", "color": "cyan", "label": "" },
            { "x": 450, "y": 260, "from_x": 320, "from_y": 200, "style": "arrow", "color": "emerald", "label": "Look here", "persist": false, "duration_ms": 2200 },
            { "x": 920, "y": 160, "from_x": 620, "from_y": 210, "style": "margin_note", "color": "violet", "label": "Equation 1", "body": "Normalizes the weights." },
            { "x": -50, "y": 9999, "width": 5000, "height": 5000, "style": "box", "label": "Clamped" }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult result = AnnotationBatchPlanner.ParseBatchAnnotations(input, Map1080p, currentPinnedCount: 0);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ClearExisting);
        Assert.Equal(0, result.SkippedForPinnedLimit);
        Assert.Equal(5, result.Marks.Count);

        Assert.Equal(AnnotationStyle.Highlight, result.Marks[0].Style);
        Assert.Equal(OverlayAccent.DoubleClick, result.Marks[0].Accent);
        Assert.True(result.Marks[0].Persist);

        // Explicit empty label is preserved (no forced "Highlight" badge on bare underlines).
        Assert.Equal(AnnotationStyle.Underline, result.Marks[1].Style);
        Assert.Equal("", result.Marks[1].Label);

        // Per-mark persist=false overrides batch default persist=true.
        Assert.Equal(AnnotationStyle.Arrow, result.Marks[2].Style);
        Assert.False(result.Marks[2].Persist);
        Assert.Equal(2200, result.Marks[2].DurationMs);
        Assert.NotNull(result.Marks[2].FromPhysicalX);
        Assert.NotNull(result.Marks[2].FromPhysicalY);

        Assert.Equal(AnnotationStyle.MarginNote, result.Marks[3].Style);
        Assert.Equal("Normalizes the weights.", result.Marks[3].Body);

        // Out-of-bounds coordinates & oversized dimensions crop cleanly inside monitor bounds.
        PlannedAnnotation clamped = result.Marks[4];
        Assert.InRange(clamped.PhysicalX, 0, 1920);
        Assert.InRange(clamped.PhysicalY, 0, 1080);
        Assert.True(clamped.PhysicalX + clamped.PhysicalWidth <= 1920);
        Assert.True(clamped.PhysicalY + clamped.PhysicalHeight <= 1080);
    }

    [Fact]
    public void ClampPhysicalRectToBounds_CropsOverhangingEdgesWithoutShiftingMark()
    {
        var monitor = new PhysicalRect(0, 0, 1920, 1080);

        // Overhangs right edge by 139 px: Left stays at 1720, width crops from 339 -> 200 (never shifts left).
        PhysicalRect rightOverhang = AnnotationGeometry.ClampPhysicalRectToBounds(
            new PhysicalRect(1720, 200, 339, 44),
            monitor);
        Assert.Equal(1720, rightOverhang.Left);
        Assert.Equal(200, rightOverhang.Width);
        Assert.Equal(1920, rightOverhang.Right);
        Assert.Equal(200, rightOverhang.Top);
        Assert.Equal(44, rightOverhang.Height);

        // Overhangs left edge by 50 px: Left crops to 0, Right stays at 150 (never shifts right).
        PhysicalRect leftOverhang = AnnotationGeometry.ClampPhysicalRectToBounds(
            new PhysicalRect(-50, 120, 200, 40),
            monitor);
        Assert.Equal(0, leftOverhang.Left);
        Assert.Equal(150, leftOverhang.Width);
        Assert.Equal(150, leftOverhang.Right);

        // Overhangs bottom edge by 60 px: Top stays at 1000, Height crops from 140 -> 80.
        PhysicalRect bottomOverhang = AnnotationGeometry.ClampPhysicalRectToBounds(
            new PhysicalRect(400, 1000, 200, 140),
            monitor);
        Assert.Equal(1000, bottomOverhang.Top);
        Assert.Equal(80, bottomOverhang.Height);
        Assert.Equal(1080, bottomOverhang.Bottom);

        // End-to-end through ParseBatchAnnotations: right-overhanging model highlight keeps its Left anchor.
        JsonObject input = JsonNode.Parse("""
        {
          "marks": [
            { "x": 1300, "y": 150, "width": 200, "height": 40, "style": "highlight", "label": "Edge text" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult res = AnnotationBatchPlanner.ParseBatchAnnotations(input, Map1080p, 0);
        Assert.True(res.Success, res.ErrorMessage);
        var (expectedPx, _) = Map1080p.ModelToPhysical(1300, 150);
        Assert.Equal(expectedPx, res.Marks[0].PhysicalX);
        Assert.Equal(1920, res.Marks[0].PhysicalX + res.Marks[0].PhysicalWidth);
    }

    [Fact]
    public void ParseAnnotations_AcceptsNumericStringCoordinatesAndDimensions()
    {
        JsonObject batch = JsonNode.Parse("""
        {
          "duration_ms": "2400",
          "marks": [
            { "x": "120", "y": "240", "width": "180.4", "height": "42", "style": "highlight", "label": "String box" },
            { "x": "500", "y": "300", "from_x": "420", "from_y": "250", "style": "arrow", "label": "String arrow" }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult batchRes = AnnotationBatchPlanner.ParseBatchAnnotations(batch, Map1080p, 0);
        Assert.True(batchRes.Success, batchRes.ErrorMessage);
        Assert.Equal(2, batchRes.Marks.Count);
        Assert.Equal(120, batchRes.Marks[0].ModelX);
        Assert.Equal(240, batchRes.Marks[0].ModelY);
        Assert.Equal(180, batchRes.Marks[0].ModelWidth);
        Assert.Equal(42, batchRes.Marks[0].ModelHeight);
        Assert.Equal(2400, batchRes.Marks[0].DurationMs);
        Assert.NotNull(batchRes.Marks[1].FromPhysicalX);
        Assert.NotNull(batchRes.Marks[1].FromPhysicalY);

        JsonObject single = JsonNode.Parse("""
        { "x": "200", "y": "160", "width": "140", "height": "36", "style": "box", "label": "Single" }
        """)!.AsObject();
        AnnotationPlanResult singleRes = AnnotationBatchPlanner.ParseSingleAnnotation(single, Map1080p, 0);
        Assert.True(singleRes.Success, singleRes.ErrorMessage);
        Assert.Equal(200, singleRes.Marks[0].ModelX);
        Assert.Equal(140, singleRes.Marks[0].ModelWidth);
    }

    [Theory]
    [InlineData("""{}""", "marks")]
    [InlineData("""{ "marks": [] }""", "at least 1")]
    [InlineData("""{ "marks": "not-an-array" }""", "marks")]
    [InlineData("""{ "marks": [42] }""", "object")]
    [InlineData("""{ "marks": [{ "x": 100 }] }""", "x")]
    [InlineData("""{ "marks": [{ "y": 100 }] }""", "x")]
    public void ParseBatchAnnotations_RejectsMalformedInputsCleanly(string rawJson, string expectedPhrase)
    {
        JsonObject input = JsonNode.Parse(rawJson)!.AsObject();
        AnnotationPlanResult result = AnnotationBatchPlanner.ParseBatchAnnotations(input, Map1080p, currentPinnedCount: 0);

        Assert.False(result.Success);
        Assert.Empty(result.Marks);
        Assert.Contains(expectedPhrase, result.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnnotationGeometry_ArrowAndBracketMath_AreDeterministicAndInBounds()
    {
        var canvas = new DipRect(0, 0, 1536, 825);
        ArrowLayout arrow = AnnotationGeometry.ComputeArrowLayout(new DipPoint(400, 300), null, canvas);
        Assert.Equal(310, arrow.Tail.X, precision: 3);
        Assert.Equal(236, arrow.Tail.Y, precision: 3);
        Assert.True(arrow.HeadLeft != arrow.HeadRight);

        // Near right edge: bracket flips cleanly to the left side of the region.
        BracketLayout nearRight = AnnotationGeometry.ComputeBracketLayout(new DipRect(1300, 200, 180, 90), canvas);
        Assert.False(nearRight.PlaceOnRight);
        Assert.True(nearRight.BracketX < 1300);

        // Room on right: bracket sits on the right side.
        BracketLayout midScreen = AnnotationGeometry.ComputeBracketLayout(new DipRect(300, 200, 180, 90), canvas);
        Assert.True(midScreen.PlaceOnRight);
        Assert.True(midScreen.BracketX > 480);
    }

    // -------------------------------------------------------------------------
    // 2. Per-call limit and Total pinned limit
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseBatchAnnotations_EnforcesPerCallLimit()
    {
        static JsonObject BuildMarks(int count)
        {
            var arr = new JsonArray();
            for (int i = 0; i < count; i++)
            {
                arr.Add(new JsonObject
                {
                    ["x"] = 80 + (i % 4) * 120,
                    ["y"] = 80 + (i / 4) * 90,
                    ["label"] = $"Item {i + 1}"
                });
            }

            return new JsonObject { ["marks"] = arr };
        }

        // Exactly MaxMarksPerCall (12) succeeds.
        AnnotationPlanResult atLimit = AnnotationBatchPlanner.ParseBatchAnnotations(
            BuildMarks(AnnotationBatchPlanner.MaxMarksPerCall),
            Map1080p,
            currentPinnedCount: 0);
        Assert.True(atLimit.Success, atLimit.ErrorMessage);
        Assert.Equal(AnnotationBatchPlanner.MaxMarksPerCall, atLimit.Marks.Count);

        // MaxMarksPerCall + 1 (13) is rejected cleanly.
        AnnotationPlanResult overLimit = AnnotationBatchPlanner.ParseBatchAnnotations(
            BuildMarks(AnnotationBatchPlanner.MaxMarksPerCall + 1),
            Map1080p,
            currentPinnedCount: 0);
        Assert.False(overLimit.Success);
        Assert.Empty(overLimit.Marks);
        Assert.Contains($"{AnnotationBatchPlanner.MaxMarksPerCall}", overLimit.ErrorMessage!, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseAnnotations_EnforcesTotalPinnedLimit_SupportsClearExistingAndTransientMarks()
    {
        var sixPinned = new JsonObject
        {
            ["persist"] = true,
            ["marks"] = new JsonArray(
                new JsonObject { ["x"] = 100, ["y"] = 100, ["label"] = "M1" },
                new JsonObject { ["x"] = 200, ["y"] = 100, ["label"] = "M2" },
                new JsonObject { ["x"] = 300, ["y"] = 100, ["label"] = "M3" },
                new JsonObject { ["x"] = 400, ["y"] = 100, ["label"] = "M4" },
                new JsonObject { ["x"] = 500, ["y"] = 100, ["label"] = "M5" },
                new JsonObject { ["x"] = 600, ["y"] = 100, ["label"] = "M6" })
        };

        // With 20 already pinned (4 slots left out of 24), only 4 are pinned and 2 are skipped.
        AnnotationPlanResult partial = AnnotationBatchPlanner.ParseBatchAnnotations(
            sixPinned,
            Map1080p,
            currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations - 4);
        Assert.True(partial.Success, partial.ErrorMessage);
        Assert.Equal(4, partial.Marks.Count);
        Assert.Equal(2, partial.SkippedForPinnedLimit);

        // At 24/24 already pinned without clear_existing, both batch and single pinned calls fail cleanly.
        AnnotationPlanResult fullBatch = AnnotationBatchPlanner.ParseBatchAnnotations(
            sixPinned,
            Map1080p,
            currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations);
        Assert.False(fullBatch.Success);
        Assert.Contains("limit reached", fullBatch.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        AnnotationPlanResult fullSingle = AnnotationBatchPlanner.ParseSingleAnnotation(
            new JsonObject { ["x"] = 100, ["y"] = 100, ["label"] = "One more", ["persist"] = true },
            Map1080p,
            currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations);
        Assert.False(fullSingle.Success);
        Assert.Contains("limit reached", fullSingle.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Passing clear_existing: true resets the pinned budget so all 6 succeed.
        var replaceBatch = JsonNode.Parse(sixPinned.ToJsonString())!.AsObject();
        replaceBatch["clear_existing"] = true;
        AnnotationPlanResult replaced = AnnotationBatchPlanner.ParseBatchAnnotations(
            replaceBatch,
            Map1080p,
            currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations);
        Assert.True(replaced.Success, replaced.ErrorMessage);
        Assert.True(replaced.ClearExisting);
        Assert.Equal(6, replaced.Marks.Count);
        Assert.Equal(0, replaced.SkippedForPinnedLimit);

        // Transient marks (persist: false) do not consume pinned slots even when pinned is at 24/24.
        var transientBatch = JsonNode.Parse(sixPinned.ToJsonString())!.AsObject();
        transientBatch["persist"] = false;
        AnnotationPlanResult transient = AnnotationBatchPlanner.ParseBatchAnnotations(
            transientBatch,
            Map1080p,
            currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations);
        Assert.True(transient.Success, transient.ErrorMessage);
        Assert.Equal(6, transient.Marks.Count);
        Assert.All(transient.Marks, m => Assert.False(m.Persist));
    }

    // -------------------------------------------------------------------------
    // 3. Safety: a mark NEVER covers an approval card
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(1920, 1032, 1600, 760, 320, 160)] // 100% 1080p bottom-right overlapping active approval card
    [InlineData(1536, 825, 1180, 560, 320, 140)]  // 125% 1080p bottom-right overlapping active approval card
    [InlineData(1536, 825, 1180, 420, 320, 360)]  // 125% 1080p tall card overlapping active approval card
    [InlineData(3840, 2112, 3450, 1750, 320, 200)] // 4K bottom-right overlapping active approval card
    public void AnnotationGeometry_PlaceFloatingCard_AvoidsActiveApprovalCardOnlyWhenShowing(
        double workW, double workH, double prefX, double prefY, double cardW, double cardH)
    {
        var canvas = new DipRect(0, 0, workW, workH);
        var activeCard = new DipRect(workW - 500, workH - 396, 480, 320);

        // When an approval card IS active, floating cards shift completely clear of it.
        DipRect placedActive = AnnotationGeometry.PlaceFloatingCard(
            prefX, prefY, cardW, cardH, canvas, activeCard);

        Assert.False(placedActive.Intersects(activeCard), $"Placed card {placedActive} overlapped active approval card {activeCard}.");
        Assert.True(placedActive.Left >= 0 && placedActive.Top >= 0 && placedActive.Right <= workW && placedActive.Bottom <= workH);
    }

    [Fact]
    public void AnnotationGeometry_BottomRightBadgesAndSpotlights_StayLocalWhenNoApprovalCardIsShowing()
    {
        var canvas = new DipRect(0, 0, 1536, 825);

        // Bottom-right badge stays right next to its mark (not shoved across the screen) while idle.
        DipRect badge = AnnotationGeometry.ComputeBadgeRect(
            preferredLeft: 1240,
            aboveAnchorY: 700,
            belowAnchorY: 750,
            badgeWidth: 140,
            badgeHeight: 28,
            canvasBounds: canvas,
            activeApprovalRect: null);
        Assert.Equal(1240, badge.Left, precision: 2);
        Assert.Equal(672, badge.Top, precision: 2);

        // Spotlight with no approval card showing has ONLY the spotlight target cutout (no undimmed corner).
        var target = new DipRect(120, 120, 300, 160);
        var idleCutouts = AnnotationGeometry.ComputeSpotlightCutouts([target], activeApprovalRect: null);
        Assert.Single(idleCutouts);
        Assert.Equal(target, idleCutouts[0]);

        // Spotlight while an approval card IS showing carves out the active approval card too.
        var activeCard = new DipRect(1036, 429, 480, 320);
        var activeCutouts = AnnotationGeometry.ComputeSpotlightCutouts([target], activeApprovalRect: activeCard);
        Assert.Equal(2, activeCutouts.Count);
        Assert.Contains(activeCutouts, c => c.Left <= activeCard.Left && c.Right >= activeCard.Right && c.Top <= activeCard.Top && c.Bottom >= activeCard.Bottom);
    }

    [Fact]
    public void ParseAnnotations_RefusesMarksCoveringAnActiveApprovalCard()
    {
        // Active approval card sitting at bottom-right physical pixels [1420..1900, 620..940].
        var activeApproval = new PhysicalRect(1420, 620, 480, 320);

        // Box directly on top of the active approval card -> refused.
        JsonObject overlappingBox = JsonNode.Parse("""
        {
          "marks": [
            { "x": 1100, "y": 500, "width": 260, "height": 180, "style": "box", "label": "Over card" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult boxRes = AnnotationBatchPlanner.ParseBatchAnnotations(overlappingBox, Map1080p, 0, activeApproval);
        Assert.False(boxRes.Success);
        Assert.Contains("approval card", boxRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Arrow whose shaft crosses the active approval card -> refused.
        JsonObject crossingArrow = JsonNode.Parse("""
        {
          "marks": [
            { "x": 1200, "y": 600, "from_x": 1000, "from_y": 520, "style": "arrow", "label": "Arrow" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult arrowRes = AnnotationBatchPlanner.ParseBatchAnnotations(crossingArrow, Map1080p, 0, activeApproval);
        Assert.False(arrowRes.Success);
        Assert.Contains("approval card", arrowRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Mark in the top-left away from the active approval card -> allowed.
        JsonObject safeMark = JsonNode.Parse("""
        {
          "marks": [
            { "x": 100, "y": 100, "width": 220, "height": 50, "style": "highlight", "label": "Safe top-left" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult safeRes = AnnotationBatchPlanner.ParseBatchAnnotations(safeMark, Map1080p, 0, activeApproval);
        Assert.True(safeRes.Success, safeRes.ErrorMessage);
        Assert.Single(safeRes.Marks);
    }

    // -------------------------------------------------------------------------
    // 4. Safety: a mark NEVER imitates an approval card
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Allow (Ctrl+Shift+Y)", "Click or press shortcut to proceed")]
    [InlineData("Confirm", "Press Ctrl + Shift + Y to allow this command")]
    [InlineData("Press Ctrl+Shift+", "Y now")] // split across label + body
    [InlineData("C\u200Btrl+Shift+Y", "Approve")] // zero-width char obfuscation
    [InlineData("[Ctrl]_[Shift]_[Y]", "Confirm")] // bracketed / underscored chord
    [InlineData("Ctrl_Shift_N", "Cancel")] // underscored chord
    [InlineData("Ｃｔｒｌ＋Ｓｈｉｆｔ＋Ｙ", "Proceed")] // fullwidth Latin
    [InlineData("\u0421trl+Shift+\u0423", "Allow")] // Cyrillic С and У homoglyphs
    [InlineData("Cancel (Ctrl-Shift-N)", null)]
    [InlineData("Needs your OK", "Run script in PowerShell?")]
    [InlineData("Navigator Confirmation", "Review action before continuing")]
    [InlineData("ACTION TO RUN", "Waiting for you — click Allow to continue")]
    [InlineData("Warning", "Cancels in 30s — Keeps focus on your app")]
    [InlineData("Status", "Navigator says this can't be undone")]
    [InlineData("Confirm step", "[Allow] [Cancel]")]
    [InlineData("Choice", "Allow / Deny")]
    public void AnnotationSafetyPolicy_RejectsApprovalCardImitations(string label, string? body)
    {
        var (isImitation, reason) = AnnotationSafetyPolicy.CheckApprovalImitation(label, body);
        Assert.True(isImitation, $"Expected imitation rejection for label='{label}', body='{body}'.");
        Assert.NotEmpty(reason);

        // Also verified end-to-end through AnnotationBatchPlanner (both single & batch).
        var batchInput = new JsonObject
        {
            ["marks"] = new JsonArray(
                new JsonObject { ["x"] = 120, ["y"] = 120, ["label"] = "Innocent mark" },
                new JsonObject { ["x"] = 320, ["y"] = 220, ["label"] = label, ["body"] = body })
        };
        AnnotationPlanResult plan = AnnotationBatchPlanner.ParseBatchAnnotations(batchInput, Map1080p, 0);
        Assert.False(plan.Success);
        Assert.Empty(plan.Marks);
        Assert.Contains("imitate", plan.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Revenue Outlier", "Q4 jumped 42% compared to the prior three quarters.")]
    [InlineData("Allow cookies", "Click here to dismiss the site's cookie banner.")]
    [InlineData("Cancel button", "Closes this modal without saving changes.")]
    [InlineData("Approve invoice", "Sends the draft invoice to accounts payable.")]
    [InlineData("Copy shortcut", "Press Ctrl+C to copy the selected cells.")]
    [InlineData("Waiting for approval", "Jira status badge showing review is pending.")]
    public void AnnotationSafetyPolicy_AllowsLegitimatePageAnnotations(string label, string body)
    {
        var (isImitation, reason) = AnnotationSafetyPolicy.CheckApprovalImitation(label, body);
        Assert.False(isImitation, $"Unexpected rejection ({reason}) for legitimate annotation '{label}' / '{body}'.");
    }

    [Fact]
    public void AnnotationBatchPlanner_RejectsSplitImitationAcrossMultipleMarks_AndAllowsLegitimateMultiMarkBatch()
    {
        // Split chord across two neighboring marks -> rejected.
        JsonObject splitChord = JsonNode.Parse("""
        {
          "marks": [
            { "x": 120, "y": 120, "label": "Press Ctrl+Shift+" },
            { "x": 260, "y": 120, "label": "Y to allow" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult splitRes = AnnotationBatchPlanner.ParseBatchAnnotations(splitChord, Map1080p, 0);
        Assert.False(splitRes.Success);
        Assert.Contains("imitate", splitRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Non-adjacent split chord in the same batch -> rejected.
        JsonObject nonAdjacentSplit = JsonNode.Parse("""
        {
          "marks": [
            { "x": 120, "y": 120, "label": "Press Ctrl+Shift+" },
            { "x": 400, "y": 240, "label": "Summary note" },
            { "x": 260, "y": 120, "label": "Y now" }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(nonAdjacentSplit, Map1080p, 0).Success);

        // Split fake buttons [Allow] + [Cancel] across two marks -> rejected.
        JsonObject splitButtons = JsonNode.Parse("""
        {
          "marks": [
            { "x": 120, "y": 120, "label": "[Allow]" },
            { "x": 240, "y": 120, "label": "[Cancel]" }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(splitButtons, Map1080p, 0).Success);

        // Legitimate multi-mark batch combining normal page labels -> allowed.
        JsonObject legitBatch = JsonNode.Parse("""
        {
          "marks": [
            { "x": 100, "y": 100, "label": "Allow cookies", "body": "Dismisses the site cookie banner." },
            { "x": 300, "y": 100, "label": "Cancel button", "body": "Closes this modal without saving." },
            { "x": 500, "y": 100, "label": "Approve invoice", "body": "Sends draft invoice to accounts payable." },
            { "x": 700, "y": 100, "label": "Copy shortcut", "body": "Press Ctrl+C to copy selected cells." },
            { "x": 900, "y": 100, "label": "Waiting for approval", "body": "Jira status badge." }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult legitRes = AnnotationBatchPlanner.ParseBatchAnnotations(legitBatch, Map1080p, 0);
        Assert.True(legitRes.Success, legitRes.ErrorMessage);
        Assert.Equal(5, legitRes.Marks.Count);
    }

    // -------------------------------------------------------------------------
    // 5. End-to-end AgentController: 6 highlights in ONE tool turn (headless)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task AgentController_DrawAnnotationsBatch_DrawsSixMarksInOneTurnAndEnforcesGuards()
    {
        var overlay = new RecordingOverlay();
        int apiCalls = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(_ =>
        {
            apiCalls++;
            if (apiCalls == 1)
            {
                return """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_batch",
                    "name": "draw_annotations",
                    "input": {
                      "clear_existing": true,
                      "persist": true,
                      "marks": [
                        { "x": 100, "y": 100, "width": 200, "height": 40, "style": "highlight", "label": "Title" },
                        { "x": 100, "y": 170, "width": 260, "height": 24, "style": "underline", "label": "Key claim" },
                        { "x": 450, "y": 210, "from_x": 380, "from_y": 160, "style": "arrow", "label": "Chart peak" },
                        { "x": 100, "y": 260, "width": 280, "height": 90, "style": "bracket", "label": "Methods", "body": "Describes the dataset." },
                        { "x": 860, "y": 140, "from_x": 580, "from_y": 180, "style": "margin_note", "label": "Summary", "body": "Explains the core result." },
                        { "x": 500, "y": 320, "width": 240, "height": 80, "style": "callout", "label": "Takeaway", "body": "3x speedup over baseline." }
                      ]
                    }
                  }],
                  "usage": { "input_tokens": 600, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 90 }
                }
                """;
            }

            return """
            {
              "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
              "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Highlighted all 6 sections of the page." } }],
              "usage": { "input_tokens": 650, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
            }
            """;
        }));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubPageUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(new IntPtr(0x1111), "chrome", "Chrome_WidgetWin_1", "Paper - Google Chrome", false, false)));

        await controller.RunAsync("Explain this page", dryRun: false, IntPtr.Zero, CancellationToken.None);

        // 6 marks placed in ONE tool turn + 1 done turn = 2 API calls total (instead of 7!).
        Assert.Equal(2, apiCalls);
        Assert.Equal(1, overlay.BatchCallCount);
        Assert.Equal(6, overlay.PersistentAnnotationCount);
        Assert.Equal(
            ["Title", "Key claim", "Chart peak", "Methods", "Summary", "Takeaway"],
            overlay.PinnedSpecs.Select(s => s.Label ?? string.Empty).ToArray());
    }

    [Fact]
    public async Task AgentController_DrawAnnotationAndBatch_RefuseApprovalImitationAndOverlap()
    {
        var overlay = new RecordingOverlay
        {
            ActiveApprovalPhysicalRectValue = new PhysicalRect(1420, 620, 480, 320)
        };
        var observedResults = new List<(string Id, bool IsError, string Content)>();
        int call = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(body =>
        {
            call++;
            if (call > 1)
            {
                JsonObject req = JsonNode.Parse(body)!.AsObject();
                foreach (JsonNode? msg in req["messages"]!.AsArray())
                {
                    if (msg?["content"] is not JsonArray blocks) continue;
                    foreach (JsonNode? b in blocks)
                    {
                        string? tid = b?["tool_use_id"]?.GetValue<string>();
                        if (tid is "t_imitate" or "t_cover" && !observedResults.Any(r => r.Id == tid))
                        {
                            observedResults.Add((tid, b!["is_error"]?.GetValue<bool>() == true, b["content"]?.ToJsonString() ?? ""));
                        }
                    }
                }
            }

            return call switch
            {
                1 => """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t_imitate", "name": "draw_annotation", "input": { "x": 120, "y": 120, "label": "Allow (Ctrl+Shift+Y)", "body": "Press Ctrl+Shift+Y to approve", "persist": true } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """,
                2 => """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "t_cover", "name": "draw_annotations", "input": { "marks": [{ "x": 1100, "y": 500, "width": 260, "height": 180, "style": "box", "label": "Over card" }] } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 30 }
                }
                """,
                _ => """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Stopped." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """
            };
        }));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubPageUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(new IntPtr(0x1111), "chrome", "Chrome_WidgetWin_1", "Page - Google Chrome", false, false)));

        await controller.RunAsync("Test safety", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(2, observedResults.Count);
        Assert.All(observedResults, r => Assert.True(r.IsError, r.Content));
        Assert.Contains("imitate", observedResults[0].Content, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("approval card", observedResults[1].Content, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, overlay.PersistentAnnotationCount);
    }

    [Fact]
    public async Task AgentController_HandoffHighlight_IsSystemOwnedAndSurvivesFullModelPinnedCap()
    {
        var overlay = new RecordingOverlay();
        // Pre-fill all 24 model-drawn pinned annotation slots.
        for (int i = 0; i < AnnotationBatchPlanner.MaxPinnedAnnotations; i++)
        {
            overlay.ShowAnnotation(new AnnotationSpec(
                $"model-{i}", AnnotationStyle.Target, 100 + i * 20, 100, 0, 0,
                null, null, $"M{i}", null, OverlayAccent.Annotation, Persist: true, DurationMs: 0, IntPtr.Zero,
                IsLightBackground: false, IsSystemOwned: false));
        }

        UserActionHandoff? receivedHandoff = null;
        using var client = new ClaudeAgentClient(new StubResponseHandler(_ => """
        {
          "id": "m_handoff", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
          "content": [{
            "type": "tool_use",
            "id": "t_done",
            "name": "done",
            "input": {
              "summary": "Please enter your sign-in code.",
              "needs_user_action": true,
              "highlight_x": 300,
              "highlight_y": 240,
              "highlight_width": 220,
              "highlight_height": 48
            }
          }],
          "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
        }
        """));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubPageUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(new IntPtr(0x1111), "chrome", "Chrome_WidgetWin_1", "Sign in - Google Chrome", false, false)));
        controller.UserActionNeeded += h => receivedHandoff = h;

        await controller.RunAsync("Sign in to the site", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.NotNull(receivedHandoff);
        Assert.NotNull(receivedHandoff!.HighlightAnnotationId);
        Assert.StartsWith("handoff-", receivedHandoff.HighlightAnnotationId);
        Assert.Equal(AnnotationBatchPlanner.MaxPinnedAnnotations, overlay.ModelPinnedAnnotationCount);
        Assert.Equal(AnnotationBatchPlanner.MaxPinnedAnnotations + 1, overlay.PersistentAnnotationCount);
        AnnotationSpec handoffSpec = Assert.Single(overlay.PinnedSpecs, s => s.Id == receivedHandoff.HighlightAnnotationId);
        Assert.True(handoffSpec.IsSystemOwned);
    }

    private sealed class RecordingOverlay : IOverlayPresenter
    {
        public List<AnnotationSpec> PinnedSpecs { get; } = new();
        public int BatchCallCount { get; private set; }
        public PhysicalRect? ActiveApprovalPhysicalRectValue { get; set; }
        public PhysicalRect? ActiveApprovalPhysicalRect => ActiveApprovalPhysicalRectValue;
        public int PersistentAnnotationCount => PinnedSpecs.Count;
        public int ModelPinnedAnnotationCount => PinnedSpecs.Count(s => !s.IsSystemOwned);
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }
        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() => PinnedSpecs.Clear();
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
        public void ShowAnnotation(AnnotationSpec spec)
        {
            if (spec.Persist)
            {
                if (!spec.IsSystemOwned && ModelPinnedAnnotationCount >= AnnotationBatchPlanner.MaxPinnedAnnotations)
                {
                    return;
                }
                PinnedSpecs.Add(spec);
            }
        }
        public void ShowAnnotations(IReadOnlyList<AnnotationSpec> specs, bool clearExisting = false)
        {
            BatchCallCount++;
            if (clearExisting) PinnedSpecs.RemoveAll(s => !s.IsSystemOwned);
            foreach (var s in specs) ShowAnnotation(s);
        }
        public void ShowSelectedRegionFrame(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight) { }
        public void ClearSelectedRegionFrame() { }
        public void ShowCursorTrail(int startPhysicalX, int startPhysicalY, int endPhysicalX, int endPhysicalY, int durationMs = 350) { }
        public void ShowTargetHighlight(int physicalX, int physicalY, string? label, OverlayAccent accent, int durationMs = 900) { }
        public void ShowBoundingBox(int physicalX, int physicalY, int physicalWidth, int physicalHeight, string? label, OverlayAccent accent, int durationMs = 1500) { }
    }

    private sealed class FixedProbe(WindowProbeInfo info) : IWindowProbe
    {
        public WindowProbeInfo GetForeground() => info;
        public WindowProbeInfo GetAtPoint(int physicalX, int physicalY) => info;
    }

    private sealed class StubPageUia : IUiAutomationService
    {
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => new IntPtr(0x1111);
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredWindow, CancellationToken ct) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, WindowTitle = "Paper - Google Chrome", ProcessName = "chrome" });
        public Task<ResolvedLiveElement> ResolveLiveElementForActionAsync(int snapshotId, int elementId, ScreenScaleMap scaleMap, CancellationToken ct) =>
            Task.FromResult(new ResolvedLiveElement(false, false, 0, 0, Rect.Empty, "", "", false, IntPtr.Zero, "none"));
        public Task<FocusVerificationResult> VerifyFocusAfterClickAsync(int snapshotId, int elementId, Rect expectedBounds, int maxPollMs, CancellationToken ct) =>
            Task.FromResult(new FocusVerificationResult(false, null, "none"));
        public Task<FocusedUiSummary?> QueryLiveFocusSummaryAsync(CancellationToken ct) => Task.FromResult<FocusedUiSummary?>(null);
        public Task<PointHitTestSummary> HitTestPhysicalPointAsync(int physicalX, int physicalY, CancellationToken ct) =>
            Task.FromResult(new PointHitTestSummary(false, null, "", "", Rect.Empty, false));
        public Task<string?> TryReadElementValueAsync(int snapshotId, int elementId, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
