using System.Text.Json.Nodes;
using System.Windows;
using SkydiveWin.Models;
using SkydiveWin.Services;
using Xunit;

namespace SkydiveWin.Tests;

/// <summary>
/// Headless geometry, parsing, safety, and controller tests for Phase 5a annotation shapes:
/// freehand paths & polylines, numbered step badges, mark-to-mark connectors, and multi-cutout spotlights.
/// </summary>
public sealed class Phase5ShapesTests
{
    private static readonly ScreenScaleMap Map1080p = new(0, 0, 1920, 1080, 1408, 792);

    // -------------------------------------------------------------------------
    // 1. Freehand paths & polylines (geometry + parsing + safety)
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputePolylineLayout_PolylineAndSmoothFreehand_ProduceExactVerticesBezierSegmentsBoundsAndArrowhead()
    {
        var canvas = new DipRect(0, 0, 1536, 825);
        DipPoint[] pts =
        [
            new(100, 300),
            new(100.1, 300.1), // duplicate within 0.5 DIP -> collapsed
            new(240, 220),
            new(380, 260),
            new(520, 160)
        ];

        // Open crisp polyline with arrowhead
        PolylineLayout poly = AnnotationGeometry.ComputePolylineLayout(pts, canvas, closed: false, smooth: false, arrowEnd: true);
        Assert.True(poly.IsValid);
        Assert.Equal(4, poly.Vertices.Count);
        Assert.Empty(poly.SmoothSegments);
        Assert.False(poly.Closed);
        Assert.Equal(100, poly.Bounds.Left, precision: 2);
        Assert.Equal(160, poly.Bounds.Top, precision: 2);
        Assert.Equal(420, poly.Bounds.Width, precision: 2);
        Assert.Equal(140, poly.Bounds.Height, precision: 2);
        Assert.NotNull(poly.EndArrowHead);
        Assert.Equal(new DipPoint(520, 160), poly.EndArrowHead!.Value.Tip);
        Assert.NotEqual(poly.EndArrowHead.Value.HeadLeft, poly.EndArrowHead.Value.HeadRight);

        // Closed smooth freehand loop (Catmull-Rom cubic Beziers, N segments for N vertices, all controls in bounds)
        DipPoint[] loopPts =
        [
            new(400, 200),
            new(520, 180),
            new(560, 280),
            new(440, 320),
            new(400, 200) // repeated start -> deduplicated cleanly
        ];
        PolylineLayout freehand = AnnotationGeometry.ComputePolylineLayout(loopPts, canvas, closed: true, smooth: true, arrowEnd: true);
        Assert.True(freehand.IsValid);
        Assert.True(freehand.Closed);
        Assert.Equal(4, freehand.Vertices.Count);
        Assert.Equal(4, freehand.SmoothSegments.Count);
        Assert.Null(freehand.EndArrowHead); // closed loops suppress open end arrowheads
        Assert.Equal(freehand.Vertices[0], freehand.SmoothSegments[^1].EndPoint);
        Assert.All(freehand.SmoothSegments, seg =>
        {
            Assert.InRange(seg.Control1.X, 0, canvas.Width);
            Assert.InRange(seg.Control1.Y, 0, canvas.Height);
            Assert.InRange(seg.Control2.X, 0, canvas.Width);
            Assert.InRange(seg.Control2.Y, 0, canvas.Height);
        });

        // Degenerate single point -> invalid
        PolylineLayout invalid = AnnotationGeometry.ComputePolylineLayout([new DipPoint(50, 50), new DipPoint(50.1, 50.0)], canvas);
        Assert.False(invalid.IsValid);
    }

    [Fact]
    public void ParseAnnotations_PolylineAndFreehand_SupportObjectAndPairPointsEnforceLimitsAndExactApprovalCrossing()
    {
        // Both {x, y} objects (with numeric strings) and [x, y] pairs work without requiring top-level x/y.
        JsonObject batch = JsonNode.Parse("""
        {
          "marks": [
            {
              "style": "polyline",
              "arrow_end": true,
              "dashed": true,
              "points": [{ "x": "100", "y": "200" }, { "x": 240, "y": 180 }, { "x": 380, "y": 240 }]
            },
            {
              "style": "freehand",
              "closed": true,
              "points": [[500, 140], [620, 120], [640, 220], [520, 240]]
            }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult res = AnnotationBatchPlanner.ParseBatchAnnotations(batch, Map1080p, 0);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(2, res.Marks.Count);
        Assert.Equal(AnnotationStyle.Polyline, res.Marks[0].Style);
        Assert.Equal("", res.Marks[0].Label); // unlabeled path doesn't get a stray "Highlight" badge
        Assert.True(res.Marks[0].ArrowEnd);
        Assert.True(res.Marks[0].Dashed);
        Assert.Equal(3, res.Marks[0].PhysicalPoints!.Count);

        Assert.Equal(AnnotationStyle.Freehand, res.Marks[1].Style);
        Assert.True(res.Marks[1].Closed);
        Assert.Equal(4, res.Marks[1].PhysicalPoints!.Count);

        // Fewer than 2 distinct points -> rejected.
        JsonObject tooFew = JsonNode.Parse("""
        { "marks": [{ "style": "polyline", "points": [{ "x": 100, "y": 100 }] }] }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(tooFew, Map1080p, 0).Success);

        // More than MaxPointsPerPath (64) -> rejected.
        var tooManyPts = new JsonArray();
        for (int i = 0; i <= AnnotationBatchPlanner.MaxPointsPerPath; i++)
        {
            tooManyPts.Add(new JsonObject { ["x"] = 40 + i * 10, ["y"] = 100 + (i % 5) * 20 });
        }
        var tooMany = new JsonObject
        {
            ["marks"] = new JsonArray(new JsonObject { ["style"] = "freehand", ["points"] = tooManyPts })
        };
        AnnotationPlanResult overRes = AnnotationBatchPlanner.ParseBatchAnnotations(tooMany, Map1080p, 0);
        Assert.False(overRes.Success);
        Assert.Contains($"{AnnotationBatchPlanner.MaxPointsPerPath}", overRes.ErrorMessage!);

        // Approval card at bottom-right [1420..1900, 620..940]:
        // L-shaped path wrapping around top and left does NOT cross the card -> allowed.
        var activeApproval = new PhysicalRect(1420, 620, 480, 320);
        JsonObject wrapAround = JsonNode.Parse("""
        {
          "marks": [{
            "style": "polyline",
            "points": [{ "x": 1200, "y": 100 }, { "x": 100, "y": 100 }, { "x": 100, "y": 700 }]
          }]
        }
        """)!.AsObject();
        Assert.True(AnnotationBatchPlanner.ParseBatchAnnotations(wrapAround, Map1080p, 0, activeApproval).Success);

        // Segment crossing straight through the active approval card -> refused.
        JsonObject crossesCard = JsonNode.Parse("""
        {
          "marks": [{
            "style": "freehand",
            "points": [{ "x": 900, "y": 500 }, { "x": 1300, "y": 600 }]
          }]
        }
        """)!.AsObject();
        AnnotationPlanResult crossRes = AnnotationBatchPlanner.ParseBatchAnnotations(crossesCard, Map1080p, 0, activeApproval);
        Assert.False(crossRes.Success);
        Assert.Contains("approval card", crossRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 2. Numbered step badges (geometry + parsing)
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputeStepBadgeLayout_StandaloneAndHostCorner_StayInBoundsAndAvoidActiveApprovalCard()
    {
        var canvas = new DipRect(0, 0, 1536, 825);

        // Standalone centered directly at (300, 220), label placed cleanly to the right without overlap.
        StepBadgeLayout standalone = AnnotationGeometry.ComputeStepBadgeLayout(
            new DipPoint(300, 220), hostRegion: null, canvas, activeApprovalRect: null, diameter: 28.0);
        Assert.Equal(300, standalone.Center.X, precision: 2);
        Assert.Equal(220, standalone.Center.Y, precision: 2);
        Assert.True(standalone.PreferredLabelTopLeft.X > standalone.BadgeRect.Right);

        // Host-region corner placement straddles top-left corner cleanly.
        var hostBox = new DipRect(400, 260, 220, 80);
        StepBadgeLayout corner = AnnotationGeometry.ComputeStepBadgeLayout(
            new DipPoint(400, 260), hostRegion: hostBox, canvas, activeApprovalRect: null, diameter: 24.0);
        Assert.True(corner.BadgeRect.Left < hostBox.Left);
        Assert.True(corner.BadgeRect.Top < hostBox.Top);
        Assert.True(corner.BadgeRect.Right > hostBox.Left);

        // Bottom-right step stays local when no approval card is showing.
        StepBadgeLayout bottomRightIdle = AnnotationGeometry.ComputeStepBadgeLayout(
            new DipPoint(1320, 680), hostRegion: null, canvas, activeApprovalRect: null, diameter: 28.0);
        Assert.Equal(1320, bottomRightIdle.Center.X, precision: 2);
        Assert.Equal(680, bottomRightIdle.Center.Y, precision: 2);

        // When an approval card IS active at bottom-right, the badge shifts completely clear of it.
        var activeCard = new DipRect(1036, 429, 480, 320);
        StepBadgeLayout bottomRightActive = AnnotationGeometry.ComputeStepBadgeLayout(
            new DipPoint(1320, 680), hostRegion: null, canvas, activeApprovalRect: activeCard, diameter: 28.0);
        Assert.False(bottomRightActive.BadgeRect.Intersects(activeCard));
    }

    [Fact]
    public void ParseAnnotations_StepBadges_AutoNumberStampOnBoxesAndValidateRange()
    {
        JsonObject batch = JsonNode.Parse("""
        {
          "marks": [
            { "style": "step", "x": 120, "y": 140, "label": "Click File" },
            { "style": "step", "x": 120, "y": 220, "label": "Choose Export" },
            { "style": "box", "step": "3", "x": 300, "y": 220, "width": 180, "height": 50, "label": "Select PDF" },
            { "x": 540, "y": 220, "step": 4, "label": "Save" }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult res = AnnotationBatchPlanner.ParseBatchAnnotations(batch, Map1080p, 0);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(4, res.Marks.Count);
        Assert.Equal(AnnotationStyle.Step, res.Marks[0].Style);
        Assert.Equal(1, res.Marks[0].StepNumber);
        Assert.Equal(AnnotationStyle.Step, res.Marks[1].Style);
        Assert.Equal(2, res.Marks[1].StepNumber);
        Assert.Equal(AnnotationStyle.Box, res.Marks[2].Style);
        Assert.Equal(3, res.Marks[2].StepNumber);
        // Omitting style with step and no size/body infers AnnotationStyle.Step.
        Assert.Equal(AnnotationStyle.Step, res.Marks[3].Style);
        Assert.Equal(4, res.Marks[3].StepNumber);

        // Out-of-range step numbers (0 and 100) are rejected cleanly.
        Assert.False(AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""{ "style": "step", "step": 0, "x": 100, "y": 100 }""")!.AsObject(), Map1080p, 0).Success);
        Assert.False(AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""{ "style": "step", "step": 100, "x": 100, "y": 100 }""")!.AsObject(), Map1080p, 0).Success);
    }

    [Fact]
    public void ParseAnnotations_AutoStepContinuation_ContinuesAcrossCallsAndResetsOnClearExisting()
    {
        // Three separate single calls without explicit 'step' advance 1 -> 2 -> 3.
        int highest = 0;
        var numbers = new List<int>();
        for (int i = 0; i < 3; i++)
        {
            JsonObject single = JsonNode.Parse($$"""
            { "style": "step", "x": {{120 + i * 100}}, "y": 140, "persist": true, "label": "Step" }
            """)!.AsObject();
            AnnotationPlanResult r = AnnotationBatchPlanner.ParseSingleAnnotation(
                single, Map1080p, currentPinnedCount: i, highestPinnedStepNumber: highest);
            Assert.True(r.Success, r.ErrorMessage);
            int assigned = r.Marks[0].StepNumber!.Value;
            numbers.Add(assigned);
            highest = Math.Max(highest, assigned);
        }
        Assert.Equal([1, 2, 3], numbers);

        // Non-clearing batch continues from highest pinned step (3 -> 4, 5).
        JsonObject appendBatch = JsonNode.Parse("""
        {
          "clear_existing": false,
          "marks": [
            { "style": "step", "x": 420, "y": 140 },
            { "style": "step", "x": 520, "y": 140 }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult appended = AnnotationBatchPlanner.ParseBatchAnnotations(
            appendBatch, Map1080p, currentPinnedCount: 3, highestPinnedStepNumber: highest);
        Assert.True(appended.Success, appended.ErrorMessage);
        Assert.Equal([4, 5], appended.Marks.Select(m => m.StepNumber!.Value).ToArray());

        // Clearing batch restarts auto-step cleanly at 1, 2.
        appendBatch["clear_existing"] = true;
        AnnotationPlanResult reset = AnnotationBatchPlanner.ParseBatchAnnotations(
            appendBatch, Map1080p, currentPinnedCount: 5, highestPinnedStepNumber: 5);
        Assert.True(reset.Success, reset.ErrorMessage);
        Assert.Equal([1, 2], reset.Marks.Select(m => m.StepNumber!.Value).ToArray());

        // At step 99 already pinned, an unnumbered step is cleanly refused rather than duplicating 99.
        AnnotationPlanResult overflow = AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""{ "style": "step", "x": 200, "y": 200, "persist": true }""")!.AsObject(),
            Map1080p, currentPinnedCount: 1, highestPinnedStepNumber: AnnotationBatchPlanner.MaxStepNumber);
        Assert.False(overflow.Success);
        Assert.Contains("99", overflow.ErrorMessage!);
    }

    [Fact]
    public void PlannedAnnotation_AnchorProbePoint_TargetsMarkSubjectNotMidpointOrUnionCenter()
    {
        // Arrow from far left (tail at x=100) pointing to tip inside right window (x=1000): probes tip, NOT midpoint (550).
        AnnotationPlanResult arrowRes = AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""{ "style": "arrow", "from_x": 100, "from_y": 100, "x": 1000, "y": 300, "label": "Tip" }""")!.AsObject(),
            Map1080p, 0);
        Assert.True(arrowRes.Success);
        PlannedAnnotation arrow = arrowRes.Marks[0];
        Assert.Equal(new PhysicalPoint(arrow.PhysicalX, arrow.PhysicalY), arrow.AnchorProbePoint);

        // Polyline/freehand: probes first path point, NOT bounding-box center.
        AnnotationPlanResult pathRes = AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""{ "style": "freehand", "points": [{ "x": 120, "y": 140 }, { "x": 900, "y": 140 }, { "x": 900, "y": 600 }] }""")!.AsObject(),
            Map1080p, 0);
        Assert.True(pathRes.Success);
        PlannedAnnotation path = pathRes.Marks[0];
        Assert.Equal(path.PhysicalPoints![0], path.AnchorProbePoint);

        // Connector from left mark to right mark: probes destination mark center, NOT midpoint.
        AnnotationPlanResult connRes = AnnotationBatchPlanner.ParseBatchAnnotations(
            JsonNode.Parse("""
            {
              "marks": [
                { "id": "left", "style": "box", "x": 80, "y": 120, "width": 140, "height": 50 },
                { "id": "right", "style": "box", "x": 980, "y": 400, "width": 160, "height": 60 },
                { "style": "connector", "from_mark": "left", "to_mark": "right" }
              ]
            }
            """)!.AsObject(),
            Map1080p, 0);
        Assert.True(connRes.Success);
        PlannedAnnotation rightBox = connRes.Marks[1];
        PlannedAnnotation conn = connRes.Marks[2];
        var expectedDestCenter = new PhysicalPoint(
            rightBox.PhysicalBounds.Left + rightBox.PhysicalBounds.Width / 2,
            rightBox.PhysicalBounds.Top + rightBox.PhysicalBounds.Height / 2);
        Assert.Equal(expectedDestCenter, conn.AnchorProbePoint);
        Assert.Equal("left", conn.FromMarkClientId);
        Assert.Equal("right", conn.ToMarkClientId);

        // Multi-cutout spotlight: probes first cutout center, NOT union bounding-box center.
        AnnotationPlanResult spotRes = AnnotationBatchPlanner.ParseSingleAnnotation(
            JsonNode.Parse("""
            {
              "style": "spotlight",
              "cutouts": [
                { "x": 100, "y": 100, "width": 160, "height": 80 },
                { "x": 980, "y": 520, "width": 160, "height": 80 }
              ]
            }
            """)!.AsObject(),
            Map1080p, 0);
        Assert.True(spotRes.Success);
        PhysicalRect firstCutout = spotRes.Marks[0].SpotlightCutouts![0];
        Assert.Equal(
            new PhysicalPoint(firstCutout.Left + firstCutout.Width / 2, firstCutout.Top + firstCutout.Height / 2),
            spotRes.Marks[0].AnchorProbePoint);
    }

    [Fact]
    public void AnnotationGeometry_ResolveLiveConnectorState_TracksCrossWindowMoveHideRestoreAndRemove()
    {
        var origFrom = new PhysicalRect(100, 120, 160, 50);
        var origTo = new PhysicalRect(620, 220, 160, 50);

        // Window A dragged (+140, +50) while Window B stayed still -> connector updates From only and stays Visible.
        var movedFrom = new PhysicalRect(240, 170, 160, 50);
        LiveConnectorState moved = AnnotationGeometry.ResolveLiveConnectorState(
            fromLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, movedFrom),
            toLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, origTo),
            staticFromBounds: origFrom,
            staticToBounds: origTo,
            isApprovalCardActive: false);
        Assert.Equal(LiveConnectorVisibility.Visible, moved.Visibility);
        Assert.Equal(movedFrom, moved.FromBounds);
        Assert.Equal(origTo, moved.ToBounds);

        // Window A minimized/hidden -> connector hides.
        LiveConnectorState hidden = AnnotationGeometry.ResolveLiveConnectorState(
            fromLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: true, movedFrom),
            toLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, origTo),
            staticFromBounds: origFrom,
            staticToBounds: origTo,
            isApprovalCardActive: false);
        Assert.Equal(LiveConnectorVisibility.Hidden, hidden.Visibility);

        // Approval card active -> connector hides even when both marks are visible.
        LiveConnectorState hiddenByApproval = AnnotationGeometry.ResolveLiveConnectorState(
            fromLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, movedFrom),
            toLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, origTo),
            staticFromBounds: origFrom,
            staticToBounds: origTo,
            isApprovalCardActive: true);
        Assert.Equal(LiveConnectorVisibility.Hidden, hiddenByApproval.Visibility);

        // Window B closed / mark removed -> connector transitions to Removed (never dangles).
        LiveConnectorState removed = AnnotationGeometry.ResolveLiveConnectorState(
            fromLinked: new LiveConnectorEndpoint(Exists: true, IsHidden: false, movedFrom),
            toLinked: new LiveConnectorEndpoint(Exists: false, IsHidden: true, PhysicalRect.Empty),
            staticFromBounds: origFrom,
            staticToBounds: origTo,
            isApprovalCardActive: false);
        Assert.Equal(LiveConnectorVisibility.Removed, removed.Visibility);
    }

    [Fact]
    public void PlannedAnnotation_IntersectsPhysicalRect_CatchesClosedPolygonEnclosureAndCurveBow()
    {
        var activeApproval = new PhysicalRect(1420, 620, 480, 320);

        // Closed polygon completely enclosing the approval card without touching its edges -> refused!
        JsonObject enclosingLoop = JsonNode.Parse("""
        {
          "marks": [{
            "style": "polyline",
            "closed": true,
            "points": [
              { "x": 960, "y": 400 },
              { "x": 1408, "y": 400 },
              { "x": 1408, "y": 792 },
              { "x": 960, "y": 792 }
            ]
          }]
        }
        """)!.AsObject();
        AnnotationPlanResult encRes = AnnotationBatchPlanner.ParseBatchAnnotations(enclosingLoop, Map1080p, 0, activeApproval);
        Assert.False(encRes.Success);
        Assert.Contains("approval card", encRes.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Curved connector whose straight chord stays just below an approval rect but bows upward into it -> refused!
        var midCard = new PhysicalRect(440, 340, 120, 60); // centered at (500, 370)
        // Horizontal connector from x=300..700 at y=412: straight chord is below y=400, but upward arch bows ~56px up to ~y=384!
        Assert.True(AnnotationGeometry.ConnectorIntersectsPhysicalRect(
            new PhysicalRect(280, 408, 20, 10),
            new PhysicalRect(700, 408, 20, 10),
            curved: true,
            target: midCard));
        Assert.False(AnnotationGeometry.ConnectorIntersectsPhysicalRect(
            new PhysicalRect(280, 408, 20, 10),
            new PhysicalRect(700, 408, 20, 10),
            curved: false,
            target: midCard));
    }

    // -------------------------------------------------------------------------
    // 3. Connectors between two marks (geometry + parsing + safety)
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputeConnectorLayout_ExitsAndEntersMarkEdges_WithCurvedStraightAndOverlapFallback()
    {
        var canvas = new DipRect(0, 0, 1536, 825);
        var fromBox = new DipRect(100, 200, 160, 60); // center (180, 230), inflated right = 264
        var toBox = new DipRect(500, 200, 160, 60);   // center (580, 230), inflated left = 496

        // Curved horizontal connector: exits right edge of fromBox, enters left edge of toBox, bends smoothly off chord.
        ConnectorLayout curved = AnnotationGeometry.ComputeConnectorLayout(fromBox, toBox, canvas, curved: true, arrowEnd: true);
        Assert.True(curved.IsValid);
        Assert.True(curved.Curved);
        Assert.Equal(264, curved.Start.X, precision: 1);
        Assert.Equal(230, curved.Start.Y, precision: 1);
        Assert.Equal(496, curved.End.X, precision: 1);
        Assert.Equal(230, curved.End.Y, precision: 1);
        Assert.True(Math.Abs(curved.Midpoint.Y - 230.0) >= 6.0); // curve arches off the horizontal chord
        Assert.NotNull(curved.EndArrowHead);
        Assert.Equal(curved.End, curved.EndArrowHead!.Value.Tip);

        // Straight connector: midpoint sits right on chord, no arrowhead when arrowEnd=false.
        ConnectorLayout straight = AnnotationGeometry.ComputeConnectorLayout(fromBox, toBox, canvas, curved: false, arrowEnd: false);
        Assert.True(straight.IsValid);
        Assert.False(straight.Curved);
        Assert.Equal(380, straight.Midpoint.X, precision: 1);
        Assert.Equal(230, straight.Midpoint.Y, precision: 1);
        Assert.Null(straight.EndArrowHead);

        // Overlapping boxes: falls back cleanly to centers without reversing direction.
        var overlapA = new DipRect(200, 200, 160, 80);
        var overlapB = new DipRect(240, 210, 160, 80);
        ConnectorLayout overlap = AnnotationGeometry.ComputeConnectorLayout(overlapA, overlapB, canvas);
        Assert.True(overlap.IsValid);
        Assert.True(overlap.End.X > overlap.Start.X);
    }

    [Fact]
    public void ParseBatchAnnotations_Connectors_ResolveForwardIdsExistingPinnedMarksAndRejectInvalid()
    {
        // Forward reference: connector appears FIRST in marks array before 'src' and 'dst'.
        JsonObject forwardBatch = JsonNode.Parse("""
        {
          "clear_existing": true,
          "marks": [
            { "style": "connector", "from_mark": "src", "to_mark": "dst", "label": "feeds" },
            { "id": "src", "x": 100, "y": 140, "width": 160, "height": 50, "style": "box", "label": "Input" },
            { "id": "dst", "x": 460, "y": 240, "width": 180, "height": 50, "style": "box", "label": "Output" }
          ]
        }
        """)!.AsObject();

        AnnotationPlanResult forwardRes = AnnotationBatchPlanner.ParseBatchAnnotations(forwardBatch, Map1080p, 0);
        Assert.True(forwardRes.Success, forwardRes.ErrorMessage);
        Assert.Equal(3, forwardRes.Marks.Count);
        PlannedAnnotation conn = forwardRes.Marks[0];
        Assert.Equal(AnnotationStyle.Connector, conn.Style);
        Assert.True(conn.ArrowEnd); // connector defaults to arrow_end=true
        Assert.NotNull(conn.ConnectorFromBounds);
        Assert.NotNull(conn.ConnectorToBounds);
        Assert.Equal(forwardRes.Marks[1].PhysicalBounds, conn.ConnectorFromBounds);
        Assert.Equal(forwardRes.Marks[2].PhysicalBounds, conn.ConnectorToBounds);

        // Connecting to an already-pinned mark works when clear_existing=false...
        var existingPinned = new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase)
        {
            ["pinned-chart"] = new PhysicalRect(160, 180, 260, 120)
        };
        JsonObject linkExisting = JsonNode.Parse("""
        {
          "clear_existing": false,
          "marks": [
            { "id": "note", "x": 600, "y": 200, "width": 180, "height": 60, "style": "box", "label": "Summary" },
            { "from_mark": "pinned-chart", "to_mark": "note" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult linkRes = AnnotationBatchPlanner.ParseBatchAnnotations(
            linkExisting, Map1080p, currentPinnedCount: 1, existingPinnedMarkBounds: existingPinned);
        Assert.True(linkRes.Success, linkRes.ErrorMessage);
        Assert.Equal(AnnotationStyle.Connector, linkRes.Marks[1].Style);
        Assert.Equal(existingPinned["pinned-chart"], linkRes.Marks[1].ConnectorFromBounds);

        // ...and is cleanly refused when clear_existing=true (since pinned-chart is about to be cleared!).
        linkExisting["clear_existing"] = true;
        AnnotationPlanResult clearedRefRes = AnnotationBatchPlanner.ParseBatchAnnotations(
            linkExisting, Map1080p, currentPinnedCount: 1, existingPinnedMarkBounds: existingPinned);
        Assert.False(clearedRefRes.Success);
        Assert.Contains("pinned-chart", clearedRefRes.ErrorMessage!);

        // Self-loop connector -> rejected.
        JsonObject selfLoop = JsonNode.Parse("""
        {
          "marks": [
            { "id": "a", "x": 100, "y": 100, "width": 100, "height": 40, "style": "box", "label": "A" },
            { "style": "connector", "from_mark": "a", "to_mark": "a" }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(selfLoop, Map1080p, 0).Success);

        // Duplicate mark id in the same batch -> rejected.
        JsonObject dupId = JsonNode.Parse("""
        {
          "marks": [
            { "id": "dup", "x": 100, "y": 100, "style": "target", "label": "One" },
            { "id": "dup", "x": 300, "y": 100, "style": "target", "label": "Two" }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(dupId, Map1080p, 0).Success);

        // Connector crossing an active approval card -> rejected.
        var activeApproval = new PhysicalRect(1420, 620, 480, 320);
        JsonObject crossingConn = JsonNode.Parse("""
        {
          "marks": [
            { "style": "connector", "from_x": 960, "from_y": 500, "x": 1300, "y": 600 }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(crossingConn, Map1080p, 0, activeApproval).Success);

        // Partial pinned cap: with 23/24 pinned (1 slot left), [box a, box b, connector a->b] keeps box a and
        // cleanly skips b + connector without spuriously failing validation on the skipped connector.
        JsonObject capSkippedTail = JsonNode.Parse("""
        {
          "marks": [
            { "id": "a", "x": 100, "y": 140, "width": 120, "height": 40, "style": "box", "label": "A" },
            { "id": "b", "x": 380, "y": 140, "width": 120, "height": 40, "style": "box", "label": "B" },
            { "style": "connector", "from_mark": "a", "to_mark": "b" }
          ]
        }
        """)!.AsObject();
        AnnotationPlanResult partialCapRes = AnnotationBatchPlanner.ParseBatchAnnotations(
            capSkippedTail, Map1080p, currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations - 1);
        Assert.True(partialCapRes.Success, partialCapRes.ErrorMessage);
        Assert.Single(partialCapRes.Marks);
        Assert.Equal("a", partialCapRes.Marks[0].ClientId);
        Assert.Equal(2, partialCapRes.SkippedForPinnedLimit);

        // Conversely, a kept connector (slot 1) pointing to a cap-skipped target (slot 3 with only 2 slots) is refused
        // so we never draw a dangling connector.
        JsonObject danglingKeptConn = JsonNode.Parse("""
        {
          "marks": [
            { "style": "connector", "from_mark": "a", "to_mark": "b" },
            { "id": "a", "x": 100, "y": 140, "width": 120, "height": 40, "style": "box", "label": "A" },
            { "id": "b", "x": 380, "y": 140, "width": 120, "height": 40, "style": "box", "label": "B" }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(
            danglingKeptConn, Map1080p, currentPinnedCount: AnnotationBatchPlanner.MaxPinnedAnnotations - 2).Success);
    }

    // -------------------------------------------------------------------------
    // 4. Multiple spotlight cutouts (geometry + parsing + safety)
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputeSpotlightCutouts_MultipleCutouts_LeaveEveryCutoutUndimmedAndDimOutside()
    {
        var canvas = new DipRect(0, 0, 1536, 825);
        DipRect c1 = new(100, 120, 260, 100);
        DipRect c2 = new(500, 120, 260, 100);
        DipRect c3 = new(100, 420, 260, 100);

        var cutouts = AnnotationGeometry.ComputeSpotlightCutouts([c1, c2, c3, c1], activeApprovalRect: null, canvasBounds: canvas);
        Assert.Equal(3, cutouts.Count); // duplicate c1 deduplicated

        // Points inside each of the 3 cutouts are undimmed.
        Assert.False(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(200, 160), canvas, cutouts));
        Assert.False(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(620, 160), canvas, cutouts));
        Assert.False(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(200, 470), canvas, cutouts));

        // Points in the space between cutouts AND in the idle bottom-right corner ARE dimmed.
        Assert.True(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(420, 160), canvas, cutouts));
        Assert.True(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(1300, 680), canvas, cutouts));

        // When an approval card IS active at bottom-right, the card area becomes undimmed too.
        var activeCard = new DipRect(1036, 429, 480, 320);
        var withCard = AnnotationGeometry.ComputeSpotlightCutouts([c1, c2, c3], activeApprovalRect: activeCard, canvasBounds: canvas);
        Assert.Equal(4, withCard.Count);
        Assert.False(AnnotationGeometry.IsPointDimmedBySpotlight(new DipPoint(1300, 680), canvas, withCard));
    }

    [Fact]
    public void ParseAnnotations_SpotlightMultipleCutouts_SupportsCutoutsArrayEnforcesCapAndPerCutoutApprovalCheck()
    {
        JsonObject multiSpotlight = JsonNode.Parse("""
        {
          "marks": [
            {
              "style": "spotlight",
              "label": "Compare two columns",
              "cutouts": [
                { "x": 100, "y": 120, "width": 200, "height": 80 },
                { "x": 100, "y": 540, "width": 200, "height": 80 },
                { "x": 1050, "y": 100, "width": 220, "height": 80 }
              ]
            }
          ]
        }
        """)!.AsObject();

        // Active approval card sits in bottom-right [1420..1900, 620..940].
        // None of the 3 individual cutouts touch it (even though their bounding-box union spans bottom-right!), so it succeeds.
        var activeApproval = new PhysicalRect(1420, 620, 480, 320);
        AnnotationPlanResult safeRes = AnnotationBatchPlanner.ParseBatchAnnotations(multiSpotlight, Map1080p, 0, activeApproval);
        Assert.True(safeRes.Success, safeRes.ErrorMessage);
        Assert.Equal(3, safeRes.Marks[0].SpotlightCutouts!.Count);

        // If any individual cutout touches the active approval card -> refused.
        JsonObject overlappingSpotlight = JsonNode.Parse("""
        {
          "marks": [
            {
              "style": "spotlight",
              "cutouts": [
                { "x": 100, "y": 120, "width": 200, "height": 80 },
                { "x": 1100, "y": 500, "width": 240, "height": 140 }
              ]
            }
          ]
        }
        """)!.AsObject();
        Assert.False(AnnotationBatchPlanner.ParseBatchAnnotations(overlappingSpotlight, Map1080p, 0, activeApproval).Success);

        // Exceeding MaxSpotlightCutoutsPerMark (8) -> rejected cleanly.
        var nineCutouts = new JsonArray();
        for (int i = 0; i <= AnnotationBatchPlanner.MaxSpotlightCutoutsPerMark; i++)
        {
            nineCutouts.Add(new JsonObject { ["x"] = 60 + i * 100, ["y"] = 100, ["width"] = 80, ["height"] = 60 });
        }
        var tooMany = new JsonObject
        {
            ["marks"] = new JsonArray(new JsonObject { ["style"] = "spotlight", ["cutouts"] = nineCutouts })
        };
        AnnotationPlanResult capRes = AnnotationBatchPlanner.ParseBatchAnnotations(tooMany, Map1080p, 0);
        Assert.False(capRes.Success);
        Assert.Contains($"{AnnotationBatchPlanner.MaxSpotlightCutoutsPerMark}", capRes.ErrorMessage!);
    }

    // -------------------------------------------------------------------------
    // 5. End-to-end headless AgentController + Claude tool schema verification
    // -------------------------------------------------------------------------

    [Fact]
    public void ClaudeAgentClient_AdvertisesPhase5ShapeStylesAndProperties()
    {
        var tools = ClaudeAgentClient.BuildCachedToolsArray(1408, 792, includeInteractiveArtifactTools: false);
        JsonObject batchTool = tools.Select(t => t!.AsObject()).Single(t => t["name"]!.GetValue<string>() == "draw_annotations");
        JsonObject markProps = batchTool["input_schema"]!["properties"]!["marks"]!["items"]!["properties"]!.AsObject();

        var styles = markProps["style"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToHashSet();
        Assert.Contains("polyline", styles);
        Assert.Contains("freehand", styles);
        Assert.Contains("step", styles);
        Assert.Contains("connector", styles);

        Assert.NotNull(markProps["id"]);
        Assert.NotNull(markProps["step"]);
        Assert.NotNull(markProps["points"]);
        Assert.NotNull(markProps["cutouts"]);
        Assert.NotNull(markProps["from_mark"]);
        Assert.NotNull(markProps["to_mark"]);
        Assert.NotNull(markProps["closed"]);
        Assert.NotNull(markProps["arrow_end"]);
        Assert.NotNull(markProps["dashed"]);
        Assert.NotNull(markProps["curved"]);
    }

    [Fact]
    public async Task AgentController_DrawsAllPhase5ShapesInOneTurnAndConnectsToPinnedMarkOnFollowUp()
    {
        var overlay = new Phase5RecordingOverlay();
        int apiCalls = 0;

        using var client = new ClaudeAgentClient(new StubResponseHandler(_ =>
        {
            apiCalls++;
            return apiCalls switch
            {
                1 => """
                {
                  "id": "m1", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_shapes",
                    "name": "draw_annotations",
                    "input": {
                      "clear_existing": true,
                      "marks": [
                        { "id": "s1", "style": "step", "step": 1, "x": 140, "y": 140, "label": "Start" },
                        { "id": "s2", "style": "box", "step": 2, "x": 420, "y": 120, "width": 200, "height": 60, "label": "Target" },
                        { "style": "connector", "from_mark": "s1", "to_mark": "s2", "label": "leads to" },
                        { "style": "freehand", "closed": true, "points": [{ "x": 120, "y": 320 }, { "x": 260, "y": 300 }, { "x": 280, "y": 390 }, { "x": 140, "y": 400 }] },
                        { "style": "spotlight", "cutouts": [{ "x": 120, "y": 500, "width": 200, "height": 80 }, { "x": 420, "y": 500, "width": 200, "height": 80 }] }
                      ]
                    }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 110 }
                }
                """,
                2 => """
                {
                  "id": "m2", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_conn",
                    "name": "draw_annotation",
                    "input": { "style": "connector", "from_mark": "s2", "x": 820, "y": 160, "persist": true, "label": "Result" }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 50 }
                }
                """,
                3 => """
                {
                  "id": "m3", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{
                    "type": "tool_use",
                    "id": "t_step3",
                    "name": "draw_annotation",
                    "input": { "style": "step", "x": 820, "y": 240, "persist": true, "label": "Next step" }
                  }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 40 }
                }
                """,
                _ => """
                {
                  "id": "m4", "type": "message", "role": "assistant", "model": "claude-haiku-5-5", "stop_reason": "tool_use",
                  "content": [{ "type": "tool_use", "id": "td", "name": "done", "input": { "summary": "Walkthrough drawn." } }],
                  "usage": { "input_tokens": 500, "cache_creation_input_tokens": 0, "cache_read_input_tokens": 0, "output_tokens": 20 }
                }
                """
            };
        }));

        var controller = new AgentController(
            new AppSettings { OverlayPreviewDelayMs = 50 },
            new FixedFrameCapture(),
            new StubUia(),
            InputService.CreateSuppressed(),
            overlay,
            client,
            apiKeyProvider: () => "sk-ant-test",
            windowProbe: new FixedProbe(new WindowProbeInfo(new IntPtr(0x1111), "chrome", "Chrome_WidgetWin_1", "Guide - Google Chrome", false, false)));

        await controller.RunAsync("Walk me through this diagram", dryRun: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(4, apiCalls);
        Assert.Equal(7, overlay.PinnedSpecs.Count);
        Assert.Equal(AnnotationStyle.Step, overlay.PinnedSpecs[0].Style);
        Assert.Equal(1, overlay.PinnedSpecs[0].StepNumber);
        Assert.Equal(AnnotationStyle.Box, overlay.PinnedSpecs[1].Style);
        Assert.Equal(2, overlay.PinnedSpecs[1].StepNumber);
        Assert.Equal(AnnotationStyle.Connector, overlay.PinnedSpecs[2].Style);
        Assert.Equal("s1", overlay.PinnedSpecs[2].FromMarkClientId);
        Assert.Equal("s2", overlay.PinnedSpecs[2].ToMarkClientId);
        Assert.NotNull(overlay.PinnedSpecs[2].ConnectorFromBounds);
        Assert.NotNull(overlay.PinnedSpecs[2].ConnectorToBounds);
        Assert.Equal(AnnotationStyle.Freehand, overlay.PinnedSpecs[3].Style);
        Assert.Equal(4, overlay.PinnedSpecs[3].PhysicalPoints!.Count);
        Assert.Equal(AnnotationStyle.Spotlight, overlay.PinnedSpecs[4].Style);
        Assert.Equal(2, overlay.PinnedSpecs[4].SpotlightCutouts!.Count);
        // Follow-up draw_annotation resolved s2 from overlay.GetPinnedMarkBoundsByClientId()!
        Assert.Equal(AnnotationStyle.Connector, overlay.PinnedSpecs[5].Style);
        Assert.Equal("s2", overlay.PinnedSpecs[5].FromMarkClientId);
        Assert.NotNull(overlay.PinnedSpecs[5].ConnectorFromBounds);
        // Follow-up unnumbered step automatically continued at step 3 (not restarting at 1)!
        Assert.Equal(AnnotationStyle.Step, overlay.PinnedSpecs[6].Style);
        Assert.Equal(3, overlay.PinnedSpecs[6].StepNumber);
    }

    private sealed class Phase5RecordingOverlay : IOverlayPresenter
    {
        public List<AnnotationSpec> PinnedSpecs { get; } = new();
        public int PersistentAnnotationCount => PinnedSpecs.Count;
        public int ModelPinnedAnnotationCount => PinnedSpecs.Count(s => !s.IsSystemOwned);
        public int HighestPinnedStepNumber => PinnedSpecs
            .Where(s => !s.IsSystemOwned && s.StepNumber.HasValue)
            .Select(s => s.StepNumber!.Value)
            .DefaultIfEmpty(0)
            .Max();
        public event Action<int>? PersistentAnnotationCountChanged { add { } remove { } }

        public IReadOnlyDictionary<string, PhysicalRect> GetPinnedMarkBoundsByClientId()
        {
            var dict = new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in PinnedSpecs)
            {
                if (!s.IsSystemOwned && !string.IsNullOrWhiteSpace(s.ClientId))
                {
                    var rect = s.PhysicalWidth > 0 && s.PhysicalHeight > 0
                        ? new PhysicalRect(s.PhysicalX, s.PhysicalY, s.PhysicalWidth, s.PhysicalHeight)
                        : new PhysicalRect(s.PhysicalX - 20, s.PhysicalY - 20, 40, 40);
                    dict[s.ClientId!] = rect;
                }
            }

            return dict;
        }

        public void UpdateStatus(AgentRunState state, double sessionCostUsd, bool isDryRun = false) { }
        public void UpdateListeningLevel(double level) { }
        public void ClearAnnotations() { }
        public void ClearPersistentAnnotations() => PinnedSpecs.Clear();
        public void ShowActionHud(string actionText, OverlayAccent accent = OverlayAccent.Annotation) { }
        public void HideActionHud() { }
        public void ShowToast(string title, string message, OverlayAccent accent = OverlayAccent.Annotation, int durationMs = 4500) { }
        public void ShowAnnotation(AnnotationSpec spec)
        {
            if (spec.Persist) PinnedSpecs.Add(spec);
        }
        public void ShowAnnotations(IReadOnlyList<AnnotationSpec> specs, bool clearExisting = false)
        {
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

    private sealed class StubUia : IUiAutomationService
    {
        public IntPtr ResolveTargetWindow(IntPtr preferredFallbackWindow) => new IntPtr(0x1111);
        public Task<ForegroundUiContext> ExtractForegroundContextAsync(ScreenScaleMap scaleMap, IntPtr preferredWindow, CancellationToken ct) =>
            Task.FromResult(new ForegroundUiContext { SnapshotId = 1, WindowTitle = "Guide - Google Chrome", ProcessName = "chrome" });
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
