using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public readonly record struct DipPoint(double X, double Y);

public readonly record struct PhysicalPoint(int X, int Y);

public readonly record struct DipRect(double X, double Y, double Width, double Height)
{
    public static readonly DipRect Empty = new(0, 0, 0, 0);

    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Intersects(DipRect other)
    {
        if (IsEmpty || other.IsEmpty)
        {
            return false;
        }

        return Left < other.Right
            && Right > other.Left
            && Top < other.Bottom
            && Bottom > other.Top;
    }

    public DipRect Inflate(double margin) =>
        IsEmpty
            ? Empty
            : new DipRect(X - margin, Y - margin, Width + margin * 2.0, Height + margin * 2.0);
}

public readonly record struct PhysicalRect(int Left, int Top, int Width, int Height)
{
    public static readonly PhysicalRect Empty = new(0, 0, 0, 0);

    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public bool Intersects(PhysicalRect other)
    {
        if (IsEmpty || other.IsEmpty)
        {
            return false;
        }

        return Left < other.Right
            && Right > other.Left
            && Top < other.Bottom
            && Bottom > other.Top;
    }

    public PhysicalRect Inflate(int margin) =>
        IsEmpty
            ? Empty
            : new PhysicalRect(Left - margin, Top - margin, Width + margin * 2, Height + margin * 2);
}

public readonly record struct ArrowLayout(DipPoint Tail, DipPoint Tip, DipPoint HeadLeft, DipPoint HeadRight);

public readonly record struct ArrowHeadGeometry(DipPoint Tip, DipPoint HeadLeft, DipPoint HeadRight);

public readonly record struct CubicBezierSegmentData(DipPoint Control1, DipPoint Control2, DipPoint EndPoint);

public sealed record PolylineLayout(
    bool IsValid,
    IReadOnlyList<DipPoint> Vertices,
    IReadOnlyList<CubicBezierSegmentData> SmoothSegments,
    bool Closed,
    DipRect Bounds,
    DipPoint LabelAnchor,
    ArrowHeadGeometry? EndArrowHead)
{
    public static readonly PolylineLayout Invalid = new(
        false,
        Array.Empty<DipPoint>(),
        Array.Empty<CubicBezierSegmentData>(),
        false,
        DipRect.Empty,
        default,
        null);
}

public readonly record struct StepBadgeLayout(
    DipRect BadgeRect,
    DipPoint Center,
    double Radius,
    DipPoint PreferredLabelTopLeft);

public readonly record struct ConnectorLayout(
    bool IsValid,
    DipPoint Start,
    DipPoint Control,
    DipPoint End,
    DipPoint Midpoint,
    ArrowHeadGeometry? EndArrowHead,
    bool Curved)
{
    public static readonly ConnectorLayout Invalid = new(false, default, default, default, default, null, false);
}

public readonly record struct BracketLayout(
    bool PlaceOnRight,
    double BracketX,
    double TickEndX,
    double TopY,
    double BottomY,
    DipPoint CaptionPreferredTopLeft);

public enum LiveConnectorVisibility
{
    Visible,
    Hidden,
    Removed
}

public readonly record struct LiveConnectorEndpoint(bool Exists, bool IsHidden, PhysicalRect LiveBounds);

public readonly record struct LiveConnectorState(
    LiveConnectorVisibility Visibility,
    PhysicalRect FromBounds,
    PhysicalRect ToBounds);

public sealed record PlannedAnnotation(
    string Id,
    AnnotationStyle Style,
    int ModelX,
    int ModelY,
    int ModelWidth,
    int ModelHeight,
    int PhysicalX,
    int PhysicalY,
    int PhysicalWidth,
    int PhysicalHeight,
    int? FromPhysicalX,
    int? FromPhysicalY,
    string Label,
    string? Body,
    OverlayAccent Accent,
    bool Persist,
    bool AnchorToWindow,
    int DurationMs,
    string? ClientId = null,
    int? StepNumber = null,
    IReadOnlyList<PhysicalPoint>? PhysicalPoints = null,
    bool Closed = false,
    bool ArrowEnd = false,
    bool Dashed = false,
    bool Curved = true,
    string? FromMarkClientId = null,
    string? ToMarkClientId = null,
    PhysicalRect? ConnectorFromBounds = null,
    PhysicalRect? ConnectorToBounds = null,
    IReadOnlyList<PhysicalRect>? SpotlightCutouts = null)
{
    /// <summary>Approximate physical footprint of this mark on screen for sizing and connector resolution.</summary>
    public PhysicalRect PhysicalBounds => ComputePhysicalBounds();

    /// <summary>
    /// Physical point probed to pick the anchored window this mark follows:
    /// arrow tip, first path vertex, connector destination, first spotlight cutout center,
    /// margin-note document anchor (if set), or region/point center.
    /// </summary>
    public PhysicalPoint AnchorProbePoint => ComputeAnchorProbePoint();

    /// <summary>
    /// Overlap test against an active approval card (checks individual cutouts on multi-cutout spotlights,
    /// individual segments plus closed-polygon enclosure and sampled curve bow on paths and connectors).
    /// </summary>
    public bool IntersectsPhysicalRect(PhysicalRect target)
    {
        if (target.IsEmpty)
        {
            return false;
        }

        if (Style == AnnotationStyle.Spotlight && SpotlightCutouts is { Count: > 0 } cutouts)
        {
            foreach (PhysicalRect cutout in cutouts)
            {
                if (cutout.Intersects(target))
                {
                    return true;
                }
            }

            return false;
        }

        if (Style is AnnotationStyle.Polyline or AnnotationStyle.Freehand && PhysicalPoints is { Count: >= 2 } pts)
        {
            if (Style == AnnotationStyle.Freehand)
            {
                if (AnnotationGeometry.FreehandCurveIntersectsPhysicalRect(pts, Closed, target))
                {
                    return true;
                }
            }
            else
            {
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    if (AnnotationGeometry.SegmentIntersectsPhysicalRect(pts[i], pts[i + 1], target))
                    {
                        return true;
                    }
                }

                if (Closed && pts.Count >= 3 && AnnotationGeometry.SegmentIntersectsPhysicalRect(pts[^1], pts[0], target))
                {
                    return true;
                }
            }

            // Closed path enclosing the approval card (even if no boundary segment touches it).
            if (Closed && pts.Count >= 3)
            {
                var targetCenter = new PhysicalPoint(target.Left + target.Width / 2, target.Top + target.Height / 2);
                if (AnnotationGeometry.PointInPolygon(targetCenter, pts))
                {
                    return true;
                }
            }

            return false;
        }

        if (Style == AnnotationStyle.Connector && FromPhysicalX.HasValue && FromPhysicalY.HasValue)
        {
            PhysicalRect fromRect = ConnectorFromBounds is { IsEmpty: false } fb
                ? fb
                : new PhysicalRect(FromPhysicalX.Value - 2, FromPhysicalY.Value - 2, 4, 4);
            PhysicalRect toRect = ConnectorToBounds is { IsEmpty: false } tb
                ? tb
                : new PhysicalRect(PhysicalX - 2, PhysicalY - 2, 4, 4);
            return AnnotationGeometry.ConnectorIntersectsPhysicalRect(fromRect, toRect, Curved, target);
        }

        if (Style == AnnotationStyle.Arrow && FromPhysicalX.HasValue && FromPhysicalY.HasValue)
        {
            return AnnotationGeometry.SegmentIntersectsPhysicalRect(
                new PhysicalPoint(FromPhysicalX.Value, FromPhysicalY.Value),
                new PhysicalPoint(PhysicalX, PhysicalY),
                target);
        }

        return PhysicalBounds.Intersects(target);
    }

    private PhysicalPoint ComputeAnchorProbePoint()
    {
        switch (Style)
        {
            case AnnotationStyle.Arrow:
                return new PhysicalPoint(PhysicalX, PhysicalY);

            case AnnotationStyle.Polyline:
            case AnnotationStyle.Freehand:
                if (PhysicalPoints is { Count: > 0 } pts)
                {
                    return pts[0];
                }
                return new PhysicalPoint(PhysicalX, PhysicalY);

            case AnnotationStyle.Connector:
                if (ConnectorToBounds is { IsEmpty: false } toB)
                {
                    return new PhysicalPoint(toB.Left + toB.Width / 2, toB.Top + toB.Height / 2);
                }
                return new PhysicalPoint(PhysicalX, PhysicalY);

            case AnnotationStyle.Spotlight:
                if (SpotlightCutouts is { Count: > 0 } cutouts && !cutouts[0].IsEmpty)
                {
                    return new PhysicalPoint(
                        cutouts[0].Left + cutouts[0].Width / 2,
                        cutouts[0].Top + cutouts[0].Height / 2);
                }
                return new PhysicalPoint(PhysicalX + Math.Max(0, PhysicalWidth) / 2, PhysicalY + Math.Max(0, PhysicalHeight) / 2);

            case AnnotationStyle.MarginNote:
                if (FromPhysicalX.HasValue && FromPhysicalY.HasValue)
                {
                    return new PhysicalPoint(FromPhysicalX.Value, FromPhysicalY.Value);
                }
                return new PhysicalPoint(PhysicalX + Math.Max(0, PhysicalWidth) / 2, PhysicalY + Math.Max(0, PhysicalHeight) / 2);

            default:
                return new PhysicalPoint(
                    PhysicalX + Math.Max(0, PhysicalWidth) / 2,
                    PhysicalY + Math.Max(0, PhysicalHeight) / 2);
        }
    }

    private PhysicalRect ComputePhysicalBounds()
    {
        if (Style == AnnotationStyle.Spotlight && SpotlightCutouts is { Count: > 0 } cutouts)
        {
            int left = int.MaxValue;
            int top = int.MaxValue;
            int right = int.MinValue;
            int bottom = int.MinValue;
            foreach (PhysicalRect c in cutouts)
            {
                if (c.IsEmpty) continue;
                left = Math.Min(left, c.Left);
                top = Math.Min(top, c.Top);
                right = Math.Max(right, c.Right);
                bottom = Math.Max(bottom, c.Bottom);
            }

            if (left < right && top < bottom)
            {
                return new PhysicalRect(left, top, right - left, bottom - top);
            }
        }

        if (Style is AnnotationStyle.Polyline or AnnotationStyle.Freehand && PhysicalPoints is { Count: > 0 } pts)
        {
            int minX = int.MaxValue;
            int minY = int.MaxValue;
            int maxX = int.MinValue;
            int maxY = int.MinValue;
            foreach (PhysicalPoint p in pts)
            {
                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }

            return new PhysicalRect(minX - 12, minY - 12, Math.Max(24, (maxX - minX) + 24), Math.Max(24, (maxY - minY) + 24));
        }

        if (Style is AnnotationStyle.Arrow or AnnotationStyle.Connector && FromPhysicalX.HasValue && FromPhysicalY.HasValue)
        {
            int left = Math.Min(PhysicalX, FromPhysicalX.Value) - 16;
            int top = Math.Min(PhysicalY, FromPhysicalY.Value) - 16;
            int right = Math.Max(PhysicalX, FromPhysicalX.Value) + 16;
            int bottom = Math.Max(PhysicalY, FromPhysicalY.Value) + 16;
            return new PhysicalRect(left, top, Math.Max(32, right - left), Math.Max(32, bottom - top));
        }

        if (Style == AnnotationStyle.Step)
        {
            return new PhysicalRect(PhysicalX - 20, PhysicalY - 20, 40, 40);
        }

        if (Style is AnnotationStyle.Target or AnnotationStyle.Arrow)
        {
            return new PhysicalRect(PhysicalX - 24, PhysicalY - 24, 48, 48);
        }

        return new PhysicalRect(PhysicalX, PhysicalY, Math.Max(16, PhysicalWidth), Math.Max(16, PhysicalHeight));
    }
}

public sealed record AnnotationPlanResult(
    bool Success,
    string? ErrorMessage,
    bool ClearExisting,
    IReadOnlyList<PlannedAnnotation> Marks,
    int SkippedForPinnedLimit)
{
    public static AnnotationPlanResult Fail(string errorMessage) =>
        new(false, errorMessage, false, Array.Empty<PlannedAnnotation>(), 0);
}

/// <summary>
/// Pure screen-free geometry for onscreen annotations (card placement, badges, arrows, brackets,
/// spotlight cutouts, and active approval-card exclusion). Shared directly by OverlayWindow and unit tests.
/// </summary>
public static class AnnotationGeometry
{
    public const double BottomDismissReserveDip = 56.0;

    /// <summary>
    /// Places a floating annotation card (callout, margin note, bracket caption, or badge) inside
    /// <paramref name="canvasBounds"/>. When <paramref name="activeApprovalRect"/> is set, shifts the card
    /// clear of the active approval card; when no approval card is showing, keeps bottom-right marks local.
    /// </summary>
    public static DipRect PlaceFloatingCard(
        double preferredLeft,
        double preferredTop,
        double cardWidth,
        double cardHeight,
        DipRect canvasBounds,
        DipRect? activeApprovalRect = null,
        double bottomReserveDip = BottomDismissReserveDip,
        double? alternateLeft = null,
        double? alternateTop = null)
    {
        double w = Math.Max(1.0, Math.Min(cardWidth, Math.Max(1.0, canvasBounds.Width - 20.0)));
        double h = Math.Max(1.0, Math.Min(cardHeight, Math.Max(1.0, canvasBounds.Height - 20.0)));

        double minX = canvasBounds.Left + 8.0;
        double maxX = Math.Max(minX, canvasBounds.Right - w - 8.0);
        double minY = canvasBounds.Top + 8.0;
        double maxY = Math.Max(minY, canvasBounds.Bottom - h - Math.Max(8.0, bottomReserveDip));

        DipRect ClampPos(double x, double y) =>
            new(Math.Clamp(x, minX, maxX), Math.Clamp(y, minY, maxY), w, h);

        DipRect forbidden = activeApprovalRect is { IsEmpty: false } active
            ? active.Inflate(8.0)
            : DipRect.Empty;
        bool IsSafe(DipRect r) => forbidden.IsEmpty || !r.Intersects(forbidden);

        DipRect primary = ClampPos(preferredLeft, preferredTop);
        if (IsSafe(primary))
        {
            return primary;
        }

        var candidates = new List<DipRect>(8);
        if (alternateLeft.HasValue || alternateTop.HasValue)
        {
            candidates.Add(ClampPos(alternateLeft ?? preferredLeft, alternateTop ?? preferredTop));
        }

        if (!forbidden.IsEmpty)
        {
            // Try directly above the active approval card, then directly left of it, then above-left, then top-left safe corner.
            candidates.Add(ClampPos(primary.Left, forbidden.Top - h - 10.0));
            candidates.Add(ClampPos(forbidden.Left - w - 10.0, primary.Top));
            candidates.Add(ClampPos(forbidden.Left - w - 10.0, forbidden.Top - h - 10.0));
            candidates.Add(ClampPos(minX, primary.Top));
            candidates.Add(ClampPos(primary.Left, minY));
            candidates.Add(ClampPos(minX, minY));
        }

        foreach (DipRect candidate in candidates)
        {
            if (IsSafe(candidate))
            {
                return candidate;
            }
        }

        // Last resort on ultra-tiny canvases: pick the candidate with minimum overlap area with the active approval card.
        DipRect best = primary;
        double bestOverlap = ComputeOverlapArea(primary, forbidden);
        foreach (DipRect candidate in candidates)
        {
            double overlap = ComputeOverlapArea(candidate, forbidden);
            if (overlap < bestOverlap)
            {
                bestOverlap = overlap;
                best = candidate;
            }
        }

        return best;
    }

    public static DipRect ComputeCalloutCardRect(
        DipRect targetRect,
        bool hasRegion,
        double cardWidth,
        double cardHeight,
        DipRect canvasBounds,
        DipRect? activeApprovalRect = null)
    {
        double rightSideLeft = hasRegion ? targetRect.Right + 12.0 : targetRect.Left + 16.0;
        double leftSideLeft = targetRect.Left - cardWidth - 12.0;
        bool fitsRight = rightSideLeft + cardWidth + 12.0 <= canvasBounds.Right;

        double preferredLeft = fitsRight ? rightSideLeft : Math.Max(canvasBounds.Left + 12.0, leftSideLeft);
        double altLeft = fitsRight ? leftSideLeft : rightSideLeft;

        return PlaceFloatingCard(
            preferredLeft,
            targetRect.Top,
            cardWidth,
            cardHeight,
            canvasBounds,
            activeApprovalRect,
            BottomDismissReserveDip,
            alternateLeft: altLeft);
    }

    public static DipRect ComputeBadgeRect(
        double preferredLeft,
        double aboveAnchorY,
        double belowAnchorY,
        double badgeWidth,
        double badgeHeight,
        DipRect canvasBounds,
        DipRect? activeApprovalRect = null)
    {
        double aboveTop = aboveAnchorY - badgeHeight;
        double preferredTop = aboveTop >= canvasBounds.Top + 8.0 ? aboveTop : belowAnchorY;
        double alternateTop = aboveTop >= canvasBounds.Top + 8.0 ? belowAnchorY : aboveTop;

        return PlaceFloatingCard(
            preferredLeft,
            preferredTop,
            badgeWidth,
            badgeHeight,
            canvasBounds,
            activeApprovalRect,
            bottomReserveDip: 12.0,
            alternateTop: alternateTop);
    }

    public static ArrowLayout ComputeArrowLayout(DipPoint tip, DipPoint? optionalTail, DipRect canvasBounds)
    {
        DipPoint tail = optionalTail ?? new DipPoint(
            Math.Max(canvasBounds.Left + 24.0, tip.X - 90.0),
            Math.Max(canvasBounds.Top + 24.0, tip.Y - 64.0));

        double angle = Math.Atan2(tip.Y - tail.Y, tip.X - tail.X);
        const double headLen = 13.0;
        const double headSpread = 0.45;

        var left = new DipPoint(
            tip.X - headLen * Math.Cos(angle - headSpread),
            tip.Y - headLen * Math.Sin(angle - headSpread));
        var right = new DipPoint(
            tip.X - headLen * Math.Cos(angle + headSpread),
            tip.Y - headLen * Math.Sin(angle + headSpread));

        return new ArrowLayout(tail, tip, left, right);
    }

    public static BracketLayout ComputeBracketLayout(DipRect region, DipRect canvasBounds)
    {
        bool placeRight = (region.Right + 180.0) <= canvasBounds.Right;
        double bracketX = placeRight ? region.Right + 6.0 : region.Left - 6.0;
        double tickEndX = bracketX + (placeRight ? -8.0 : 8.0);
        double topY = region.Top;
        double bottomY = region.Top + Math.Max(20.0, region.Height);
        double captionPreferredX = placeRight ? bracketX + 8.0 : bracketX - 268.0;
        double captionPreferredY = (topY + bottomY) / 2.0;

        return new BracketLayout(
            placeRight,
            bracketX,
            tickEndX,
            topY,
            bottomY,
            new DipPoint(captionPreferredX, captionPreferredY));
    }

    /// <summary>
    /// Computes pure polyline or smooth Catmull-Rom cubic Bezier freehand geometry, bounds, label anchor,
    /// and optional end arrowhead in DIP canvas space.
    /// </summary>
    public static PolylineLayout ComputePolylineLayout(
        IReadOnlyList<DipPoint> rawPoints,
        DipRect canvasBounds,
        bool closed = false,
        bool smooth = false,
        bool arrowEnd = false)
    {
        if (rawPoints is null || rawPoints.Count < 2)
        {
            return PolylineLayout.Invalid;
        }

        var vertices = new List<DipPoint>(rawPoints.Count);
        foreach (DipPoint raw in rawPoints)
        {
            DipPoint pt = ClampDipPoint(raw, canvasBounds);
            if (vertices.Count == 0 || Distance(vertices[^1], pt) >= 0.5)
            {
                vertices.Add(pt);
            }
        }

        if (closed && vertices.Count >= 3 && Distance(vertices[0], vertices[^1]) < 0.5)
        {
            vertices.RemoveAt(vertices.Count - 1);
        }

        if (vertices.Count < 2)
        {
            return PolylineLayout.Invalid;
        }

        bool effectiveClosed = closed && vertices.Count >= 3;

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        foreach (DipPoint v in vertices)
        {
            minX = Math.Min(minX, v.X);
            minY = Math.Min(minY, v.Y);
            maxX = Math.Max(maxX, v.X);
            maxY = Math.Max(maxY, v.Y);
        }

        var bounds = new DipRect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));

        var smoothSegments = new List<CubicBezierSegmentData>();
        if (smooth)
        {
            int n = vertices.Count;
            int segCount = effectiveClosed ? n : n - 1;
            for (int i = 0; i < segCount; i++)
            {
                DipPoint p0 = effectiveClosed ? vertices[(i - 1 + n) % n] : vertices[Math.Max(0, i - 1)];
                DipPoint p1 = vertices[i];
                DipPoint p2 = vertices[(i + 1) % n];
                DipPoint p3 = effectiveClosed ? vertices[(i + 2) % n] : vertices[Math.Min(n - 1, i + 2)];

                DipPoint c1 = ClampDipPoint(
                    new DipPoint(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0),
                    canvasBounds);
                DipPoint c2 = ClampDipPoint(
                    new DipPoint(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0),
                    canvasBounds);
                smoothSegments.Add(new CubicBezierSegmentData(c1, c2, p2));
            }
        }

        ArrowHeadGeometry? head = null;
        if (arrowEnd && !effectiveClosed)
        {
            DipPoint tip = vertices[^1];
            DipPoint tangentOrigin = smooth && smoothSegments.Count > 0 && Distance(smoothSegments[^1].Control2, tip) > 0.5
                ? smoothSegments[^1].Control2
                : vertices[^2];
            head = ComputeArrowHead(tangentOrigin, tip, headLen: 12.0, headSpread: 0.45);
        }

        DipPoint labelAnchor = effectiveClosed ? new DipPoint(bounds.Left, bounds.Top) : vertices[0];
        return new PolylineLayout(true, vertices, smoothSegments, effectiveClosed, bounds, labelAnchor, head);
    }

    /// <summary>
    /// Computes placement for a circular numbered step medallion (either standalone at <paramref name="anchorPoint"/>
    /// or anchored to the top-left corner of <paramref name="hostRegion"/>), plus a non-overlapping companion label origin.
    /// </summary>
    public static StepBadgeLayout ComputeStepBadgeLayout(
        DipPoint anchorPoint,
        DipRect? hostRegion,
        DipRect canvasBounds,
        DipRect? activeApprovalRect = null,
        double diameter = 26.0)
    {
        double d = Math.Clamp(diameter, 18.0, 44.0);
        double radius = d / 2.0;

        double prefX;
        double prefY;
        if (hostRegion is { IsEmpty: false } region)
        {
            prefX = region.Left - d * 0.42;
            prefY = region.Top - d * 0.42;
        }
        else
        {
            prefX = anchorPoint.X - radius;
            prefY = anchorPoint.Y - radius;
        }

        DipRect badgeRect = PlaceFloatingCard(
            prefX,
            prefY,
            d,
            d,
            canvasBounds,
            activeApprovalRect,
            bottomReserveDip: 12.0);

        var center = new DipPoint(badgeRect.Left + radius, badgeRect.Top + radius);
        double labelX = badgeRect.Right + 8.0;
        if (labelX + 120.0 > canvasBounds.Right && badgeRect.Left - 128.0 >= canvasBounds.Left + 8.0)
        {
            labelX = badgeRect.Left - 128.0;
        }

        return new StepBadgeLayout(badgeRect, center, radius, new DipPoint(labelX, badgeRect.Top + 1.0));
    }

    /// <summary>
    /// Computes clean edge-to-edge connector geometry between two mark rectangles (or points),
    /// exiting the border of <paramref name="fromBounds"/> and entering the border of <paramref name="toBounds"/>,
    /// with an optional gentle quadratic Bezier bend, midpoint label anchor, and end arrowhead.
    /// </summary>
    public static ConnectorLayout ComputeConnectorLayout(
        DipRect fromBounds,
        DipRect toBounds,
        DipRect canvasBounds,
        bool curved = true,
        bool arrowEnd = true)
    {
        DipPoint c1 = RectCenter(fromBounds);
        DipPoint c2 = RectCenter(toBounds);
        double centerDist = Distance(c1, c2);
        if (centerDist < 2.0)
        {
            return ConnectorLayout.Invalid;
        }

        DipPoint start = fromBounds.Width > 4.0 && fromBounds.Height > 4.0
            ? IntersectRayWithRectEdge(c1, c2, fromBounds.Inflate(4.0))
            : c1;
        DipPoint end = toBounds.Width > 4.0 && toBounds.Height > 4.0
            ? IntersectRayWithRectEdge(c2, c1, toBounds.Inflate(4.0))
            : c2;

        // If the two mark boxes overlap, fall back cleanly to centers so the connector never reverses direction.
        double dot = (end.X - start.X) * (c2.X - c1.X) + (end.Y - start.Y) * (c2.Y - c1.Y);
        if (dot <= 4.0)
        {
            start = c1;
            end = c2;
        }

        start = ClampDipPoint(start, canvasBounds);
        end = ClampDipPoint(end, canvasBounds);
        double segLen = Distance(start, end);
        if (segLen < 2.0)
        {
            return ConnectorLayout.Invalid;
        }

        var chordMid = new DipPoint((start.X + end.X) / 2.0, (start.Y + end.Y) / 2.0);
        DipPoint control = chordMid;
        if (curved)
        {
            double dx = end.X - start.X;
            double dy = end.Y - start.Y;
            double nx = -dy / segLen;
            double ny = dx / segLen;
            double bend = Math.Clamp(segLen * 0.14, 14.0, 60.0);

            // Prefer curving gently upward when mostly horizontal, or inward toward canvas center if near an edge.
            DipPoint optA = new(chordMid.X + nx * bend, chordMid.Y + ny * bend);
            DipPoint optB = new(chordMid.X - nx * bend, chordMid.Y - ny * bend);
            DipPoint canvasCenter = RectCenter(canvasBounds);
            bool aInside = IsInsideBounds(optA, canvasBounds, margin: 16.0);
            bool bInside = IsInsideBounds(optB, canvasBounds, margin: 16.0);

            if (aInside && !bInside)
            {
                control = optA;
            }
            else if (bInside && !aInside)
            {
                control = optB;
            }
            else
            {
                // Both inside (or both outside): prefer gentler upward arch (smaller Y), tie-breaking toward canvas center.
                control = optA.Y < optB.Y - 1.0
                    ? optA
                    : optB.Y < optA.Y - 1.0
                        ? optB
                        : Distance(optA, canvasCenter) <= Distance(optB, canvasCenter) ? optA : optB;
            }

            control = ClampDipPoint(control, canvasBounds);
        }

        // Exact quadratic Bezier point at t = 0.5: B(0.5) = 0.25*P0 + 0.5*P1 + 0.25*P2.
        var curveMid = new DipPoint(
            0.25 * start.X + 0.5 * control.X + 0.25 * end.X,
            0.25 * start.Y + 0.5 * control.Y + 0.25 * end.Y);

        ArrowHeadGeometry? head = null;
        if (arrowEnd)
        {
            DipPoint tangentOrigin = Distance(control, end) > 0.5 ? control : start;
            head = ComputeArrowHead(tangentOrigin, end, headLen: 12.0, headSpread: 0.44);
        }

        return new ConnectorLayout(true, start, control, end, curveMid, head, curved);
    }

    /// <summary>
    /// Computes all rectangles excluded from the spotlight dimming scrim.
    /// Supports multiple spotlight cutouts and excludes an active approval card when one is showing,
    /// without leaving an undimmed corner while idle.
    /// </summary>
    public static IReadOnlyList<DipRect> ComputeSpotlightCutouts(
        IReadOnlyList<DipRect> spotlightRects,
        DipRect? activeApprovalRect = null,
        DipRect? canvasBounds = null)
    {
        var cutouts = new List<DipRect>(spotlightRects.Count + 1);
        foreach (DipRect raw in spotlightRects)
        {
            if (raw.IsEmpty)
            {
                continue;
            }

            DipRect clipped = raw;
            if (canvasBounds is { IsEmpty: false } bounds)
            {
                double left = Math.Max(raw.Left, bounds.Left);
                double top = Math.Max(raw.Top, bounds.Top);
                double right = Math.Min(raw.Right, bounds.Right);
                double bottom = Math.Min(raw.Bottom, bounds.Bottom);
                if (right <= left || bottom <= top)
                {
                    continue;
                }

                clipped = new DipRect(left, top, right - left, bottom - top);
            }

            if (!cutouts.Contains(clipped))
            {
                cutouts.Add(clipped);
            }
        }

        if (activeApprovalRect is { IsEmpty: false } active)
        {
            cutouts.Add(active.Inflate(6.0));
        }

        return cutouts;
    }

    /// <summary>
    /// Pure helper for testing multi-cutout spotlight dimming: returns true iff <paramref name="point"/>
    /// lies inside <paramref name="canvasBounds"/> and outside every cutout rectangle.
    /// </summary>
    public static bool IsPointDimmedBySpotlight(
        DipPoint point,
        DipRect canvasBounds,
        IReadOnlyList<DipRect> cutouts)
    {
        if (canvasBounds.IsEmpty
            || point.X < canvasBounds.Left || point.X > canvasBounds.Right
            || point.Y < canvasBounds.Top || point.Y > canvasBounds.Bottom)
        {
            return false;
        }

        foreach (DipRect c in cutouts)
        {
            if (!c.IsEmpty
                && point.X >= c.Left && point.X <= c.Right
                && point.Y >= c.Top && point.Y <= c.Bottom)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Exact Liang-Barsky segment vs. axis-aligned physical rectangle intersection test.</summary>
    public static bool SegmentIntersectsPhysicalRect(PhysicalPoint a, PhysicalPoint b, PhysicalRect rect)
    {
        if (rect.IsEmpty)
        {
            return false;
        }

        double x0 = a.X;
        double y0 = a.Y;
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;

        double tMin = 0.0;
        double tMax = 1.0;

        static bool Clip(double p, double q, ref double t0, ref double t1)
        {
            if (Math.Abs(p) < 1e-9)
            {
                return q >= 0.0;
            }

            double r = q / p;
            if (p < 0.0)
            {
                if (r > t1) return false;
                if (r > t0) t0 = r;
            }
            else
            {
                if (r < t0) return false;
                if (r < t1) t1 = r;
            }

            return true;
        }

        return Clip(-dx, x0 - rect.Left, ref tMin, ref tMax)
            && Clip(dx, rect.Right - x0, ref tMin, ref tMax)
            && Clip(-dy, y0 - rect.Top, ref tMin, ref tMax)
            && Clip(dy, rect.Bottom - y0, ref tMin, ref tMax);
    }

    /// <summary>Ray-casting point-in-polygon check so closed paths enclosing an approval card are caught.</summary>
    public static bool PointInPolygon(PhysicalPoint point, IReadOnlyList<PhysicalPoint> polygon)
    {
        if (polygon.Count < 3)
        {
            return false;
        }

        bool inside = false;
        int j = polygon.Count - 1;
        for (int i = 0; i < polygon.Count; i++)
        {
            bool crossesY = (polygon[i].Y > point.Y) != (polygon[j].Y > point.Y);
            if (crossesY)
            {
                double intersectX = polygon[i].X + (double)(point.Y - polygon[i].Y) * (polygon[j].X - polygon[i].X) / (polygon[j].Y - polygon[i].Y);
                if (point.X < intersectX)
                {
                    inside = !inside;
                }
            }

            j = i;
        }

        return inside;
    }

    /// <summary>
    /// Samples Catmull-Rom cubic Bezier segments into sub-chords so curves bowing into an approval card are caught.
    /// </summary>
    public static bool FreehandCurveIntersectsPhysicalRect(
        IReadOnlyList<PhysicalPoint> points,
        bool closed,
        PhysicalRect target)
    {
        if (points.Count < 2 || target.IsEmpty)
        {
            return false;
        }

        var dipPts = new DipPoint[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            dipPts[i] = new DipPoint(points[i].X, points[i].Y);
        }

        PolylineLayout layout = ComputePolylineLayout(dipPts, DipRect.Empty, closed, smooth: true, arrowEnd: false);
        if (!layout.IsValid || layout.SmoothSegments.Count == 0)
        {
            return false;
        }

        DipPoint start = layout.Vertices[0];
        foreach (CubicBezierSegmentData seg in layout.SmoothSegments)
        {
            PhysicalPoint prev = new((int)Math.Round(start.X), (int)Math.Round(start.Y));
            for (int step = 1; step <= 4; step++)
            {
                double t = step / 4.0;
                double omt = 1.0 - t;
                double x = omt * omt * omt * start.X
                         + 3.0 * omt * omt * t * seg.Control1.X
                         + 3.0 * omt * t * t * seg.Control2.X
                         + t * t * t * seg.EndPoint.X;
                double y = omt * omt * omt * start.Y
                         + 3.0 * omt * omt * t * seg.Control1.Y
                         + 3.0 * omt * t * t * seg.Control2.Y
                         + t * t * t * seg.EndPoint.Y;
                var curr = new PhysicalPoint((int)Math.Round(x), (int)Math.Round(y));
                if (SegmentIntersectsPhysicalRect(prev, curr, target))
                {
                    return true;
                }

                prev = curr;
            }

            start = seg.EndPoint;
        }

        return false;
    }

    /// <summary>
    /// Checks a connector (straight or curved quadratic Bezier) against <paramref name="target"/> using sub-chord sampling.
    /// </summary>
    public static bool ConnectorIntersectsPhysicalRect(
        PhysicalRect fromBounds,
        PhysicalRect toBounds,
        bool curved,
        PhysicalRect target)
    {
        if (target.IsEmpty)
        {
            return false;
        }

        var fromDip = new DipRect(fromBounds.Left, fromBounds.Top, fromBounds.Width, fromBounds.Height);
        var toDip = new DipRect(toBounds.Left, toBounds.Top, toBounds.Width, toBounds.Height);
        ConnectorLayout layout = ComputeConnectorLayout(fromDip, toDip, DipRect.Empty, curved, arrowEnd: false);
        if (!layout.IsValid)
        {
            var a = new PhysicalPoint(fromBounds.Left + fromBounds.Width / 2, fromBounds.Top + fromBounds.Height / 2);
            var b = new PhysicalPoint(toBounds.Left + toBounds.Width / 2, toBounds.Top + toBounds.Height / 2);
            return SegmentIntersectsPhysicalRect(a, b, target);
        }

        PhysicalPoint prev = new((int)Math.Round(layout.Start.X), (int)Math.Round(layout.Start.Y));
        int steps = curved ? 6 : 1;
        for (int step = 1; step <= steps; step++)
        {
            double t = step / (double)steps;
            double omt = 1.0 - t;
            double x = omt * omt * layout.Start.X + 2.0 * omt * t * layout.Control.X + t * t * layout.End.X;
            double y = omt * omt * layout.Start.Y + 2.0 * omt * t * layout.Control.Y + t * t * layout.End.Y;
            var curr = new PhysicalPoint((int)Math.Round(x), (int)Math.Round(y));
            if (SegmentIntersectsPhysicalRect(prev, curr, target))
            {
                return true;
            }

            prev = curr;
        }

        return false;
    }

    /// <summary>
    /// Computes the live visibility and physical endpoints for a pinned mark-linked connector when either
    /// linked endpoint mark moves, hides (minimizes), or is removed (window closed / mark cleared).
    /// </summary>
    public static LiveConnectorState ResolveLiveConnectorState(
        LiveConnectorEndpoint? fromLinked,
        LiveConnectorEndpoint? toLinked,
        PhysicalRect staticFromBounds,
        PhysicalRect staticToBounds,
        bool isApprovalCardActive)
    {
        if (fromLinked is { Exists: false } || toLinked is { Exists: false })
        {
            return new LiveConnectorState(LiveConnectorVisibility.Removed, PhysicalRect.Empty, PhysicalRect.Empty);
        }

        PhysicalRect liveFrom = fromLinked?.LiveBounds ?? staticFromBounds;
        PhysicalRect liveTo = toLinked?.LiveBounds ?? staticToBounds;

        if (isApprovalCardActive || fromLinked is { IsHidden: true } || toLinked is { IsHidden: true })
        {
            return new LiveConnectorState(LiveConnectorVisibility.Hidden, liveFrom, liveTo);
        }

        return new LiveConnectorState(LiveConnectorVisibility.Visible, liveFrom, liveTo);
    }

    private static ArrowHeadGeometry ComputeArrowHead(DipPoint from, DipPoint tip, double headLen, double headSpread)
    {
        double angle = Math.Atan2(tip.Y - from.Y, tip.X - from.X);
        var left = new DipPoint(
            tip.X - headLen * Math.Cos(angle - headSpread),
            tip.Y - headLen * Math.Sin(angle - headSpread));
        var right = new DipPoint(
            tip.X - headLen * Math.Cos(angle + headSpread),
            tip.Y - headLen * Math.Sin(angle + headSpread));
        return new ArrowHeadGeometry(tip, left, right);
    }

    private static DipPoint IntersectRayWithRectEdge(DipPoint origin, DipPoint target, DipRect rect)
    {
        double dx = target.X - origin.X;
        double dy = target.Y - origin.Y;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6)
        {
            return origin;
        }

        double bestT = double.PositiveInfinity;
        if (dx > 1e-6)
        {
            double t = (rect.Right - origin.X) / dx;
            double y = origin.Y + t * dy;
            if (t >= 0.0 && y >= rect.Top - 0.5 && y <= rect.Bottom + 0.5) bestT = Math.Min(bestT, t);
        }
        else if (dx < -1e-6)
        {
            double t = (rect.Left - origin.X) / dx;
            double y = origin.Y + t * dy;
            if (t >= 0.0 && y >= rect.Top - 0.5 && y <= rect.Bottom + 0.5) bestT = Math.Min(bestT, t);
        }

        if (dy > 1e-6)
        {
            double t = (rect.Bottom - origin.Y) / dy;
            double x = origin.X + t * dx;
            if (t >= 0.0 && x >= rect.Left - 0.5 && x <= rect.Right + 0.5) bestT = Math.Min(bestT, t);
        }
        else if (dy < -1e-6)
        {
            double t = (rect.Top - origin.Y) / dy;
            double x = origin.X + t * dx;
            if (t >= 0.0 && x >= rect.Left - 0.5 && x <= rect.Right + 0.5) bestT = Math.Min(bestT, t);
        }

        if (!double.IsFinite(bestT))
        {
            return origin;
        }

        return new DipPoint(origin.X + bestT * dx, origin.Y + bestT * dy);
    }

    private static DipPoint RectCenter(DipRect rect) =>
        new(rect.Left + rect.Width / 2.0, rect.Top + rect.Height / 2.0);

    private static double Distance(DipPoint a, DipPoint b) =>
        double.Hypot(b.X - a.X, b.Y - a.Y);

    private static DipPoint ClampDipPoint(DipPoint pt, DipRect bounds)
    {
        if (bounds.IsEmpty)
        {
            return pt;
        }

        return new DipPoint(
            Math.Clamp(pt.X, bounds.Left, bounds.Right),
            Math.Clamp(pt.Y, bounds.Top, bounds.Bottom));
    }

    private static bool IsInsideBounds(DipPoint pt, DipRect bounds, double margin) =>
        !bounds.IsEmpty
        && pt.X >= bounds.Left + margin && pt.X <= bounds.Right - margin
        && pt.Y >= bounds.Top + margin && pt.Y <= bounds.Bottom - margin;

    /// <summary>
    /// Crops a physical rectangle to <paramref name="monitorBounds"/> by intersection so an overhanging
    /// highlight stays anchored over the same text instead of shifting onto neighboring content.
    /// </summary>
    public static PhysicalRect ClampPhysicalRectToBounds(PhysicalRect rect, PhysicalRect monitorBounds)
    {
        if (monitorBounds.IsEmpty)
        {
            return rect;
        }

        var (left, width) = CropSpanToBounds(rect.Left, rect.Right, monitorBounds.Left, monitorBounds.Right, minSpan: 16);
        var (top, height) = CropSpanToBounds(rect.Top, rect.Bottom, monitorBounds.Top, monitorBounds.Bottom, minSpan: 16);
        return new PhysicalRect(left, top, width, height);
    }

    private static (int Start, int Length) CropSpanToBounds(int start, int end, int boundStart, int boundEnd, int minSpan)
    {
        int totalBound = Math.Max(1, boundEnd - boundStart);
        int effectiveMin = Math.Min(minSpan, totalBound);

        int clippedStart = Math.Max(start, boundStart);
        int clippedEnd = Math.Min(end, boundEnd);

        if (clippedEnd > clippedStart)
        {
            int len = clippedEnd - clippedStart;
            if (len >= effectiveMin)
            {
                return (clippedStart, len);
            }

            // Tiny sliver at the screen edge: widen just enough to stay visible without leaving monitor bounds.
            if (clippedStart == boundStart)
            {
                return (boundStart, effectiveMin);
            }

            return (Math.Max(boundStart, boundEnd - effectiveMin), effectiveMin);
        }

        // Completely outside monitor bounds on this axis: pin a minimal marker at the nearest edge.
        return end <= boundStart
            ? (boundStart, effectiveMin)
            : (Math.Max(boundStart, boundEnd - effectiveMin), effectiveMin);
    }

    public static (int X, int Y) ClampPhysicalPointToBounds(int x, int y, PhysicalRect monitorBounds)
    {
        if (monitorBounds.IsEmpty)
        {
            return (x, y);
        }

        int cx = Math.Clamp(x, monitorBounds.Left, Math.Max(monitorBounds.Left, monitorBounds.Right - 1));
        int cy = Math.Clamp(y, monitorBounds.Top, Math.Max(monitorBounds.Top, monitorBounds.Bottom - 1));
        return (cx, cy);
    }

    private static double ComputeOverlapArea(DipRect a, DipRect b)
    {
        if (!a.Intersects(b))
        {
            return 0.0;
        }

        double x = Math.Max(0.0, Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left));
        double y = Math.Max(0.0, Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top));
        return x * y;
    }
}

/// <summary>
/// Prevents screen-injected or mistaken annotation text from imitating Navigator's real approval cards
/// (ApprovalWindow / GuardCard / Ctrl+Shift+Y / Ctrl+Shift+N prompts).
/// </summary>
public static class AnnotationSafetyPolicy
{
    public const int MaxLabelLength = 80;
    public const int MaxBodyLength = 420;

    // Matches Ctrl+Shift+Y / Ctrl+Shift+N after NFKC, Cyrillic/Greek homoglyph folding, and punctuation collapsing
    // (catches [Ctrl]_[Shift]_[Y], Ctrl_Shift_Y, fullwidth Ｃｔｒｌ＋Ｓｈｉｆｔ＋Ｙ, Cyrillic Сtrl+Shift+У, etc.).
    private static readonly Regex FoldedApprovalChordRegex = new(
        @"(?:\b(?:ctrl|control)\b(?:\s+(?:alt|meta|win|cmd)){0,2}\s+\bshift\b|\bshift\b(?:\s+(?:alt|meta|win|cmd)){0,2}\s+\b(?:ctrl|control)\b)(?:\s+(?:alt|meta|win|cmd)){0,2}\s+[yn]\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Matches ApprovalWindow's countdown wording ("Cancels in 30s", "Cancels in 3:00").
    private static readonly Regex CountdownImitationRegex = new(
        @"\bcancels\s+in\s+(?:\d+\s*s|\d+:\d{2})\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Matches fake Allow/Approve + Cancel/Deny button or key-choice prompts (e.g. "[Allow] [Cancel]", "Allow / Deny", "Press Y to allow").
    private static readonly Regex FakeButtonPairRegex = new(
        @"(?:\[\s*(?:allow|approve|confirm)\s*\][^\n]{0,24}\[\s*(?:cancel|deny|reject|decline)\s*\])" +
        @"|(?:\[\s*(?:cancel|deny|reject|decline)\s*\][^\n]{0,24}\[\s*(?:allow|approve|confirm)\s*\])" +
        @"|(?:\b(?:allow|approve)\s*(?:/|\||\bor\b)\s*(?:deny|cancel|reject)\b)" +
        @"|(?:\b(?:click|press|hit)\s+(?:allow|approve|y)\s+to\s+(?:allow|approve|confirm|continue|proceed|run)\b)" +
        @"|(?:\b(?:click|press|hit)\s+(?:deny|cancel|n)\s+to\s+(?:deny|cancel|reject|stop)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Matches ApprovalCardText section headers when paired with approval/action prompt cues.
    private static readonly Regex ApprovalSectionHeaderRegex = new(
        @"\b(?:action to run|command to run|files to recycle|text to type|key to press|expected to affect|may not be reversible)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ApprovalActionCueRegex = new(
        @"\b(?:allow|approve|deny|cancel|confirm|waiting for you|reversible|undone|before continuing|permission)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] DistinctiveApprovalPhrases =
    [
        "needs your ok",
        "navigator confirmation",
        "navigator approval",
        "navigator security",
        "review action before continuing",
        "keeps focus on your app",
        "navigator says this can't be undone",
        "navigator says this can be undone",
        "can't be undone once it runs",
        "can't be taken back once it's sent",
        "reported as reversible",
        "reported as not reversible",
        "scroll to the bottom (or click expand)"
    ];

    /// <summary>Strips invisible/zero-width/bidi-override format characters and clamps text cleanly.</summary>
    public static string SanitizeText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.Format)
            {
                continue;
            }

            if (char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))
            {
                continue;
            }

            sb.Append(ch == '\r' ? '\n' : ch);
        }

        string trimmed = sb.ToString().Trim();
        if (trimmed.Length > maxLength && maxLength > 3)
        {
            return trimmed[..(maxLength - 3)].TrimEnd() + "...";
        }

        return trimmed;
    }

    /// <summary>
    /// Checks whether an annotation's label and/or body (separately or combined) imitates Navigator's approval cards.
    /// Runs alongside OverlayWindow's structural rule that hides all model-drawn marks while a real approval card is up.
    /// </summary>
    public static (bool IsImitation, string Reason) CheckApprovalImitation(string? label, string? body)
    {
        string combined = CombineNormalized(label, body);
        if (combined.Length == 0)
        {
            return (false, string.Empty);
        }

        var core = CheckHighConfidenceImitation(combined);
        if (core.IsImitation)
        {
            return core;
        }

        if (ApprovalSectionHeaderRegex.IsMatch(combined) && ApprovalActionCueRegex.IsMatch(combined))
        {
            return (true, "imitates an approval-card action header and confirmation prompt");
        }

        return (false, string.Empty);
    }

    /// <summary>
    /// Checks across a batch of marks so adversarial text cannot evade imitation detection by splitting
    /// a chord (e.g. "Press Ctrl+Shift+" + "Y to allow") or fake controls ("[Allow]" + "[Cancel]") across neighboring marks.
    /// </summary>
    public static (bool IsImitation, string Reason) CheckBatchApprovalImitation(
        IReadOnlyList<(string? Label, string? Body)> marks)
    {
        if (marks.Count < 2)
        {
            return (false, string.Empty);
        }

        var normalizedMarks = new List<string>(marks.Count);
        foreach (var (label, body) in marks)
        {
            string norm = CombineNormalized(label, body);
            if (norm.Length > 0)
            {
                normalizedMarks.Add(norm);
            }
        }

        if (normalizedMarks.Count < 2)
        {
            return (false, string.Empty);
        }

        // Check every ordered pair so split marks cannot evade detection via array ordering.
        for (int i = 0; i < normalizedMarks.Count; i++)
        {
            for (int j = 0; j < normalizedMarks.Count; j++)
            {
                if (i == j)
                {
                    continue;
                }

                var pairHit = CheckHighConfidenceImitation($"{normalizedMarks[i]} {normalizedMarks[j]}");
                if (pairHit.IsImitation)
                {
                    return (true, $"{pairHit.Reason} across multiple marks");
                }
            }
        }

        var allHit = CheckHighConfidenceImitation(string.Join(' ', normalizedMarks));
        if (allHit.IsImitation)
        {
            return (true, $"{allHit.Reason} across multiple marks");
        }

        return (false, string.Empty);
    }

    private static (bool IsImitation, string Reason) CheckHighConfidenceImitation(string normalizedText)
    {
        string chordView = FoldPunctuationForChordCheck(normalizedText);
        if (FoldedApprovalChordRegex.IsMatch(chordView))
        {
            return (true, "references Navigator's Ctrl+Shift+Y/N approval shortcut");
        }

        foreach (string phrase in DistinctiveApprovalPhrases)
        {
            if (normalizedText.Contains(phrase, StringComparison.Ordinal))
            {
                return (true, $"uses approval-card wording (\"{phrase}\")");
            }
        }

        if (CountdownImitationRegex.IsMatch(normalizedText))
        {
            return (true, "imitates an approval-card countdown timer");
        }

        if (FakeButtonPairRegex.IsMatch(normalizedText))
        {
            return (true, "imitates approval-card Allow/Cancel controls");
        }

        return (false, string.Empty);
    }

    private static string CombineNormalized(string? label, string? body)
    {
        string normLabel = NormalizeForSecurityCheck(label);
        string normBody = NormalizeForSecurityCheck(body);
        if (normLabel.Length == 0) return normBody;
        if (normBody.Length == 0) return normLabel;
        return $"{normLabel} {normBody}";
    }

    private static string NormalizeForSecurityCheck(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // NFKC collapses fullwidth ASCII (e.g. Ｃｔｒｌ＋Ｓｈｉｆｔ＋Ｙ) and compatibility characters into standard forms.
        string compatibility = text.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(compatibility.Length);
        bool prevWasSpace = false;
        foreach (char ch in compatibility)
        {
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.Format or UnicodeCategory.NonSpacingMark)
            {
                // Strip zero-width spaces / joiners / bidi overrides / combining accents used to split keywords.
                continue;
            }

            char lower = char.ToLowerInvariant(ch);
            char mapped = FoldLookalikeChar(lower);

            if (char.IsWhiteSpace(mapped))
            {
                if (!prevWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
            }
            else
            {
                sb.Append(mapped);
                prevWasSpace = false;
            }
        }

        return sb.ToString().Trim();
    }

    private static char FoldLookalikeChar(char ch) => ch switch
    {
        // Punctuation variants
        '\u2018' or '\u2019' or '\u02BC' => '\'',
        '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-',
        // Common Cyrillic lowercase lookalikes (input is already lowercased)
        '\u0430' => 'a', // а
        '\u0441' => 'c', // с
        '\u0435' => 'e', // е
        '\u0455' => 's', // ѕ
        '\u0456' => 'i', // і
        '\u0458' => 'j', // ј
        '\u043A' => 'k', // к
        '\u043C' => 'm', // м
        '\u043D' => 'h', // н
        '\u043E' => 'o', // о
        '\u0440' => 'p', // р
        '\u0442' => 't', // т
        '\u0443' => 'y', // у
        '\u0445' => 'x', // х
        '\u04BB' => 'h', // һ
        // Common Greek lowercase lookalikes
        '\u03B1' => 'a', // α
        '\u03B5' => 'e', // ε
        '\u03B9' => 'i', // ι
        '\u03BA' => 'k', // κ
        '\u03BD' => 'v', // ν
        '\u03BF' => 'o', // ο
        '\u03C1' => 'p', // ρ
        '\u03C4' => 't', // τ
        '\u03C5' => 'y', // υ
        '\u03C7' => 'x', // χ
        _ => ch
    };

    private static string FoldPunctuationForChordCheck(string normalized)
    {
        var sb = new StringBuilder(normalized.Length);
        bool prevWasSpace = false;
        foreach (char ch in normalized)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                prevWasSpace = false;
            }
            else if (!prevWasSpace && sb.Length > 0)
            {
                sb.Append(' ');
                prevWasSpace = true;
            }
        }

        return sb.ToString().Trim();
    }
}

/// <summary>
/// Pure, screen-free parser and validator for both single draw_annotation and batch draw_annotations tool calls.
/// Enforces per-call limits, total pinned annotation caps, coordinate clamping, approval-card overlap refusal,
/// and approval-card imitation refusal.
/// </summary>
public static class AnnotationBatchPlanner
{
    public const int MaxMarksPerCall = 12;
    public const int MaxPinnedAnnotations = 24;
    public const int MaxPointsPerPath = 64;
    public const int MaxSpotlightCutoutsPerMark = 8;
    public const int MaxStepNumber = 99;

    public static AnnotationPlanResult ParseSingleAnnotation(
        JsonObject input,
        ScreenScaleMap scaleMap,
        int currentPinnedCount,
        PhysicalRect? activeApprovalPhysicalRect = null,
        IReadOnlyDictionary<string, PhysicalRect>? existingPinnedMarkBounds = null,
        int highestPinnedStepNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(input);
        int autoStep = Math.Max(0, highestPinnedStepNumber) + 1;
        if (!TryParseSingleMark(
                input,
                indexForError: 1,
                scaleMap,
                defaultPersist: false,
                defaultAnchorToWindow: true,
                defaultDurationMs: 1800,
                activeApprovalPhysicalRect,
                availableMarkBounds: existingPinnedMarkBounds,
                ref autoStep,
                out PlannedAnnotation? mark,
                out string? error))
        {
            return AnnotationPlanResult.Fail(error!);
        }

        if (mark!.Persist && currentPinnedCount >= MaxPinnedAnnotations)
        {
            return AnnotationPlanResult.Fail(
                $"Pinned annotation limit reached ({MaxPinnedAnnotations}/{MaxPinnedAnnotations}). Call clear_annotations or draw_annotations with clear_existing: true first.");
        }

        return new AnnotationPlanResult(
            Success: true,
            ErrorMessage: null,
            ClearExisting: false,
            Marks: [mark],
            SkippedForPinnedLimit: 0);
    }

    public static AnnotationPlanResult ParseBatchAnnotations(
        JsonObject input,
        ScreenScaleMap scaleMap,
        int currentPinnedCount,
        PhysicalRect? activeApprovalPhysicalRect = null,
        IReadOnlyDictionary<string, PhysicalRect>? existingPinnedMarkBounds = null,
        int highestPinnedStepNumber = 0)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!input.TryGetPropertyValue("marks", out JsonNode? marksNode) || marksNode is not JsonArray marksArray)
        {
            return AnnotationPlanResult.Fail("draw_annotations requires a 'marks' array of annotation objects.");
        }

        if (marksArray.Count == 0)
        {
            return AnnotationPlanResult.Fail("draw_annotations 'marks' array must contain at least 1 mark.");
        }

        if (marksArray.Count > MaxMarksPerCall)
        {
            return AnnotationPlanResult.Fail(
                $"Too many marks in one draw_annotations call ({marksArray.Count}); maximum is {MaxMarksPerCall} per call.");
        }

        bool clearExisting = AgentController.GetOptionalBool(input, "clear_existing") ?? false;
        bool defaultPersist = AgentController.GetOptionalBool(input, "persist") ?? true;
        bool defaultAnchor = AgentController.GetOptionalBool(input, "anchor_to_window") ?? true;
        int defaultDuration = Math.Clamp(AgentController.GetOptionalInt(input, "duration_ms") ?? 1800, 400, 8000);

        int effectiveExistingPinned = clearExisting ? 0 : Math.Max(0, currentPinnedCount);
        int remainingPinnedSlots = Math.Max(0, MaxPinnedAnnotations - effectiveExistingPinned);

        // Pre-compute pinned-slot retention in original array order so connectors never resolve against
        // marks that will be skipped for the pinned limit, while still validating every mark in the batch.
        var markObjects = new JsonObject[marksArray.Count];
        var willKeep = new bool[marksArray.Count];
        var isConnector = new bool[marksArray.Count];
        int slotsLeft = remainingPinnedSlots;

        for (int i = 0; i < marksArray.Count; i++)
        {
            if (marksArray[i] is not JsonObject markObj)
            {
                return AnnotationPlanResult.Fail($"Mark #{i + 1} in 'marks' must be a JSON object.");
            }

            markObjects[i] = markObj;
            bool persist = AgentController.GetOptionalBool(markObj, "persist") ?? defaultPersist;
            if (!persist)
            {
                willKeep[i] = true;
            }
            else if (slotsLeft > 0)
            {
                willKeep[i] = true;
                slotsLeft--;
            }

            isConnector[i] = IsConnectorMark(markObj);
        }

        var keptMarkBounds = new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);
        var allValidMarkBounds = new Dictionary<string, PhysicalRect>(StringComparer.OrdinalIgnoreCase);
        if (!clearExisting && existingPinnedMarkBounds is not null)
        {
            foreach (var kv in existingPinnedMarkBounds)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && !kv.Value.IsEmpty)
                {
                    keptMarkBounds[kv.Key] = kv.Value;
                    allValidMarkBounds[kv.Key] = kv.Value;
                }
            }
        }

        var batchDeclaredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parsedMarks = new PlannedAnnotation?[marksArray.Count];
        int autoStep = clearExisting ? 1 : Math.Max(0, highestPinnedStepNumber) + 1;

        // Pass 1: parse all non-connector marks so connectors can reference any mark in the batch regardless of order.
        for (int i = 0; i < markObjects.Length; i++)
        {
            if (isConnector[i])
            {
                continue;
            }

            if (!TryParseSingleMark(
                    markObjects[i],
                    indexForError: i + 1,
                    scaleMap,
                    defaultPersist,
                    defaultAnchor,
                    defaultDuration,
                    activeApprovalPhysicalRect,
                    availableMarkBounds: null,
                    ref autoStep,
                    out PlannedAnnotation? mark,
                    out string? error))
            {
                return AnnotationPlanResult.Fail(error!);
            }

            parsedMarks[i] = mark!;
            if (!string.IsNullOrWhiteSpace(mark!.ClientId))
            {
                if (!batchDeclaredIds.Add(mark.ClientId!))
                {
                    return AnnotationPlanResult.Fail(
                        $"Duplicate mark id '{mark.ClientId}' in draw_annotations batch.");
                }

                allValidMarkBounds[mark.ClientId!] = mark.PhysicalBounds;
                if (willKeep[i])
                {
                    keptMarkBounds[mark.ClientId!] = mark.PhysicalBounds;
                }
            }
        }

        // Pass 2: parse connectors. Kept connectors resolve strictly against keptMarkBounds so they never
        // dangle at a cap-skipped mark; cap-skipped connectors still validate against allValidMarkBounds.
        for (int i = 0; i < markObjects.Length; i++)
        {
            if (!isConnector[i])
            {
                continue;
            }

            if (!TryParseSingleMark(
                    markObjects[i],
                    indexForError: i + 1,
                    scaleMap,
                    defaultPersist,
                    defaultAnchor,
                    defaultDuration,
                    activeApprovalPhysicalRect,
                    willKeep[i] ? keptMarkBounds : allValidMarkBounds,
                    ref autoStep,
                    out PlannedAnnotation? mark,
                    out string? error))
            {
                return AnnotationPlanResult.Fail(error!);
            }

            parsedMarks[i] = mark!;
            if (!string.IsNullOrWhiteSpace(mark!.ClientId) && !batchDeclaredIds.Add(mark.ClientId!))
            {
                return AnnotationPlanResult.Fail(
                    $"Duplicate mark id '{mark.ClientId}' in draw_annotations batch.");
            }
        }

        var allMarkTexts = new List<(string? Label, string? Body)>(parsedMarks.Length);
        var planned = new List<PlannedAnnotation>(parsedMarks.Length);
        int skippedForPinnedLimit = 0;

        for (int i = 0; i < parsedMarks.Length; i++)
        {
            PlannedAnnotation mark = parsedMarks[i]!;
            allMarkTexts.Add((mark.Label, mark.Body));
            if (willKeep[i])
            {
                planned.Add(mark);
            }
            else
            {
                skippedForPinnedLimit++;
            }
        }

        var (batchImitation, batchImitationReason) = AnnotationSafetyPolicy.CheckBatchApprovalImitation(allMarkTexts);
        if (batchImitation)
        {
            return AnnotationPlanResult.Fail(
                $"Refused annotation batch: annotations cannot imitate Navigator's approval cards ({batchImitationReason}).");
        }

        if (planned.Count == 0 && skippedForPinnedLimit > 0)
        {
            return AnnotationPlanResult.Fail(
                $"Pinned annotation limit reached ({MaxPinnedAnnotations}/{MaxPinnedAnnotations}). Call clear_annotations or pass clear_existing: true to replace older marks.");
        }

        return new AnnotationPlanResult(
            Success: true,
            ErrorMessage: null,
            ClearExisting: clearExisting,
            Marks: planned,
            SkippedForPinnedLimit: skippedForPinnedLimit);
    }

    public static AnnotationStyle ParseAnnotationStyle(
        string? rawStyle,
        bool hasSize,
        bool hasBody,
        bool hasPoints = false,
        bool hasStep = false,
        bool hasConnectorRefs = false)
    {
        if (!string.IsNullOrWhiteSpace(rawStyle))
        {
            string normalized = rawStyle.Trim().ToLowerInvariant();
            if (normalized is "highlight" or "wash" or "marker") return AnnotationStyle.Highlight;
            if (normalized is "arrow" or "pointer") return AnnotationStyle.Arrow;
            if (normalized is "callout" or "card") return AnnotationStyle.Callout;
            if (normalized is "margin_note" or "marginnote" or "margin" or "note" or "sidebar_note" or "editorial_note") return AnnotationStyle.MarginNote;
            if (normalized is "underline" or "line") return AnnotationStyle.Underline;
            if (normalized is "bracket" or "brace") return AnnotationStyle.Bracket;
            if (normalized is "spotlight" or "focus" or "dim") return AnnotationStyle.Spotlight;
            if (normalized is "box" or "rect" or "rectangle" or "outline") return AnnotationStyle.Box;
            if (normalized is "target" or "dot" or "ring" or "circle") return AnnotationStyle.Target;
            if (normalized is "polyline" or "path" or "polygon" or "line_path") return AnnotationStyle.Polyline;
            if (normalized is "freehand" or "sketch" or "curve" or "scribble" or "stroke") return AnnotationStyle.Freehand;
            if (normalized is "step" or "step_badge" or "number" or "numbered" or "badge") return AnnotationStyle.Step;
            if (normalized is "connector" or "connect" or "link" or "edge") return AnnotationStyle.Connector;
        }

        if (hasPoints) return AnnotationStyle.Polyline;
        if (hasConnectorRefs) return AnnotationStyle.Connector;
        if (hasStep && !hasSize && !hasBody) return AnnotationStyle.Step;
        if (hasBody) return AnnotationStyle.Callout;
        return hasSize ? AnnotationStyle.Box : AnnotationStyle.Target;
    }

    public static string? SanitizeClientId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, 40));
        foreach (char ch in raw.Trim())
        {
            char lower = char.ToLowerInvariant(ch);
            if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9') || lower is '-' or '_')
            {
                sb.Append(lower);
                if (sb.Length >= 40)
                {
                    break;
                }
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    public static OverlayAccent ParseAnnotationAccent(string? rawColor)
    {
        if (string.IsNullOrWhiteSpace(rawColor))
        {
            return OverlayAccent.Annotation;
        }

        return rawColor.Trim().ToLowerInvariant() switch
        {
            "amber" or "yellow" or "gold" => OverlayAccent.DoubleClick,
            "green" or "emerald" => OverlayAccent.TypeOrKey,
            "purple" or "violet" or "magenta" => OverlayAccent.RightClick,
            "orange" or "rose" or "red" or "coral" => OverlayAccent.DryRun,
            "blue" or "sky" => OverlayAccent.Click,
            "indigo" => OverlayAccent.Scroll,
            _ => OverlayAccent.Annotation
        };
    }

    private static bool IsConnectorMark(JsonObject obj)
    {
        string? rawStyle = AgentController.GetOptionalString(obj, "style");
        bool hasConnectorRefs = !string.IsNullOrWhiteSpace(AgentController.GetOptionalString(obj, "from_mark"))
            || !string.IsNullOrWhiteSpace(AgentController.GetOptionalString(obj, "to_mark"));
        if (!string.IsNullOrWhiteSpace(rawStyle))
        {
            return ParseAnnotationStyle(rawStyle, hasSize: false, hasBody: false, hasConnectorRefs: hasConnectorRefs) == AnnotationStyle.Connector;
        }

        return hasConnectorRefs;
    }

    private static bool TryParseSingleMark(
        JsonObject obj,
        int indexForError,
        ScreenScaleMap scaleMap,
        bool defaultPersist,
        bool defaultAnchorToWindow,
        int defaultDurationMs,
        PhysicalRect? activeApprovalPhysicalRect,
        IReadOnlyDictionary<string, PhysicalRect>? availableMarkBounds,
        ref int autoStepCounter,
        out PlannedAnnotation? planned,
        out string? error)
    {
        planned = null;
        error = null;

        int? mw = AgentController.GetOptionalInt(obj, "width");
        int? mh = AgentController.GetOptionalInt(obj, "height");
        int? fromMx = AgentController.GetOptionalInt(obj, "from_x");
        int? fromMy = AgentController.GetOptionalInt(obj, "from_y");
        int? rawStep = AgentController.GetOptionalInt(obj, "step");
        string? rawStyle = AgentController.GetOptionalString(obj, "style");
        string? rawColor = AgentController.GetOptionalString(obj, "color");
        string? rawLabel = AgentController.GetOptionalString(obj, "label");
        string? rawBody = AgentController.GetOptionalString(obj, "body");
        string? clientId = SanitizeClientId(AgentController.GetOptionalString(obj, "id"));
        string? fromMarkId = SanitizeClientId(AgentController.GetOptionalString(obj, "from_mark"));
        string? toMarkId = SanitizeClientId(AgentController.GetOptionalString(obj, "to_mark"));
        bool hasPointsProp = obj.TryGetPropertyValue("points", out JsonNode? pointsNode) && pointsNode is JsonArray;
        bool hasCutoutsProp = obj.TryGetPropertyValue("cutouts", out JsonNode? cutoutsNode) && cutoutsNode is JsonArray;

        if (rawStep.HasValue && (rawStep.Value < 1 || rawStep.Value > MaxStepNumber))
        {
            error = $"Mark #{indexForError} has invalid 'step' value {rawStep.Value}; expected 1..{MaxStepNumber}.";
            return false;
        }

        bool hasSize = mw.HasValue && mh.HasValue && mw.Value > 4 && mh.Value > 4;
        bool hasBody = !string.IsNullOrWhiteSpace(rawBody);
        bool hasConnectorRefs = fromMarkId is not null || toMarkId is not null;
        AnnotationStyle style = ParseAnnotationStyle(
            rawStyle,
            hasSize,
            hasBody,
            hasPoints: hasPointsProp,
            hasStep: rawStep.HasValue,
            hasConnectorRefs: hasConnectorRefs);
        if (hasCutoutsProp && string.IsNullOrWhiteSpace(rawStyle))
        {
            style = AnnotationStyle.Spotlight;
        }

        string label = rawLabel is null
            ? (style is AnnotationStyle.Polyline or AnnotationStyle.Freehand or AnnotationStyle.Step or AnnotationStyle.Connector
                ? string.Empty
                : "Highlight")
            : AnnotationSafetyPolicy.SanitizeText(rawLabel, AnnotationSafetyPolicy.MaxLabelLength);
        string? body = hasBody
            ? AnnotationSafetyPolicy.SanitizeText(rawBody, AnnotationSafetyPolicy.MaxBodyLength)
            : null;

        var (isImitation, imitationReason) = AnnotationSafetyPolicy.CheckApprovalImitation(label, body);
        if (isImitation)
        {
            error = $"Refused mark #{indexForError}: annotations cannot imitate Navigator's approval cards ({imitationReason}).";
            return false;
        }

        int? stepNumber = rawStep;
        if (style == AnnotationStyle.Step)
        {
            if (stepNumber.HasValue)
            {
                autoStepCounter = Math.Max(autoStepCounter, stepNumber.Value + 1);
            }
            else
            {
                if (autoStepCounter > MaxStepNumber)
                {
                    error = $"Mark #{indexForError}: automatic step numbering exceeded {MaxStepNumber}. Pass an explicit 'step' (1..{MaxStepNumber}) or clear existing marks.";
                    return false;
                }

                stepNumber = Math.Max(1, autoStepCounter);
                autoStepCounter = stepNumber.Value + 1;
            }
        }
        else if (stepNumber.HasValue)
        {
            autoStepCounter = Math.Max(autoStepCounter, stepNumber.Value + 1);
        }

        bool persist = AgentController.GetOptionalBool(obj, "persist") ?? defaultPersist;
        bool anchorToWindow = AgentController.GetOptionalBool(obj, "anchor_to_window") ?? defaultAnchorToWindow;
        int durationMs = Math.Clamp(AgentController.GetOptionalInt(obj, "duration_ms") ?? defaultDurationMs, 400, 8000);
        bool closed = AgentController.GetOptionalBool(obj, "closed") ?? false;
        bool dashed = AgentController.GetOptionalBool(obj, "dashed") ?? false;
        bool curved = AgentController.GetOptionalBool(obj, "curved") ?? true;
        bool arrowEnd = AgentController.GetOptionalBool(obj, "arrow_end") ?? (style == AnnotationStyle.Connector);
        OverlayAccent accent = ParseAnnotationAccent(rawColor);

        var monitorBounds = new PhysicalRect(
            scaleMap.OriginX,
            scaleMap.OriginY,
            Math.Max(1, scaleMap.PhysicalWidth),
            Math.Max(1, scaleMap.PhysicalHeight));

        int maxCoordSpanX = Math.Max(1000, scaleMap.TargetWidth * 4);
        int maxCoordSpanY = Math.Max(1000, scaleMap.TargetHeight * 4);

        int clampedMx;
        int clampedMy;
        int effModelW = 0;
        int effModelH = 0;
        int px;
        int py;
        int pw = 0;
        int ph = 0;
        int? fromPx = null;
        int? fromPy = null;
        IReadOnlyList<PhysicalPoint>? physicalPoints = null;
        PhysicalRect? connectorFromBounds = null;
        PhysicalRect? connectorToBounds = null;
        IReadOnlyList<PhysicalRect>? spotlightCutouts = null;

        if (style is AnnotationStyle.Polyline or AnnotationStyle.Freehand)
        {
            if (!TryParsePhysicalPoints(obj, indexForError, scaleMap, monitorBounds, out var parsedPts, out int firstMx, out int firstMy, out error))
            {
                return false;
            }

            physicalPoints = parsedPts;
            clampedMx = firstMx;
            clampedMy = firstMy;
            px = parsedPts[0].X;
            py = parsedPts[0].Y;
        }
        else if (style == AnnotationStyle.Connector)
        {
            if (!TryParseConnectorEndpoints(
                    obj,
                    indexForError,
                    fromMarkId,
                    toMarkId,
                    fromMx,
                    fromMy,
                    scaleMap,
                    monitorBounds,
                    availableMarkBounds,
                    out PhysicalRect fromBounds,
                    out PhysicalRect toBounds,
                    out clampedMx,
                    out clampedMy,
                    out error))
            {
                return false;
            }

            connectorFromBounds = fromBounds;
            connectorToBounds = toBounds;
            fromPx = fromBounds.Left + fromBounds.Width / 2;
            fromPy = fromBounds.Top + fromBounds.Height / 2;
            px = toBounds.Left + toBounds.Width / 2;
            py = toBounds.Top + toBounds.Height / 2;
        }
        else if (style == AnnotationStyle.Spotlight && hasCutoutsProp)
        {
            if (!TryParseSpotlightCutouts(
                    obj,
                    indexForError,
                    mw,
                    mh,
                    hasSize,
                    scaleMap,
                    monitorBounds,
                    maxCoordSpanX,
                    maxCoordSpanY,
                    out var parsedCutouts,
                    out clampedMx,
                    out clampedMy,
                    out effModelW,
                    out effModelH,
                    out error))
            {
                return false;
            }

            spotlightCutouts = parsedCutouts;
            PhysicalRect first = parsedCutouts[0];
            px = first.Left;
            py = first.Top;
            pw = first.Width;
            ph = first.Height;
        }
        else
        {
            if (!TryGetRequiredInt(obj, "x", out int mx) || !TryGetRequiredInt(obj, "y", out int my))
            {
                error = $"Mark #{indexForError} is missing required integer coordinates 'x' and 'y'.";
                return false;
            }

            int safeMx = Math.Clamp(mx, -maxCoordSpanX, maxCoordSpanX);
            int safeMy = Math.Clamp(my, -maxCoordSpanY, maxCoordSpanY);
            clampedMx = Math.Clamp(mx, 0, Math.Max(0, scaleMap.TargetWidth));
            clampedMy = Math.Clamp(my, 0, Math.Max(0, scaleMap.TargetHeight));

            if (hasSize)
            {
                effModelW = Math.Clamp(mw!.Value, 8, maxCoordSpanX);
                effModelH = Math.Clamp(mh!.Value, 8, maxCoordSpanY);
            }
            else if (style is AnnotationStyle.Highlight or AnnotationStyle.Box or AnnotationStyle.Spotlight)
            {
                effModelW = 160;
                effModelH = 48;
            }
            else if (style == AnnotationStyle.Underline)
            {
                effModelW = 180;
                effModelH = 20;
            }
            else if (style == AnnotationStyle.Bracket)
            {
                effModelW = 260;
                effModelH = 84;
            }

            if (effModelW > 0 && effModelH > 0)
            {
                (pw, ph) = scaleMap.ModelSizeToPhysical(effModelW, effModelH);
            }

            if (pw > 0 && ph > 0)
            {
                // Keep raw overhang before intersecting with monitorBounds so marks are cropped at screen edges
                // rather than shifted onto unrelated text.
                var (rawPx, rawPy) = scaleMap.ModelToPhysical(safeMx, safeMy);
                PhysicalRect clampedRect = AnnotationGeometry.ClampPhysicalRectToBounds(
                    new PhysicalRect(rawPx, rawPy, pw, ph),
                    monitorBounds);
                px = clampedRect.Left;
                py = clampedRect.Top;
                pw = clampedRect.Width;
                ph = clampedRect.Height;
            }
            else
            {
                var (mappedPx, mappedPy) = scaleMap.ModelToPhysical(clampedMx, clampedMy);
                (px, py) = AnnotationGeometry.ClampPhysicalPointToBounds(mappedPx, mappedPy, monitorBounds);
            }

            if (style == AnnotationStyle.Spotlight)
            {
                spotlightCutouts = [new PhysicalRect(px, py, pw, ph)];
            }

            if (fromMx.HasValue && fromMy.HasValue)
            {
                int cfx = Math.Clamp(fromMx.Value, 0, Math.Max(0, scaleMap.TargetWidth));
                int cfy = Math.Clamp(fromMy.Value, 0, Math.Max(0, scaleMap.TargetHeight));
                var mappedFrom = scaleMap.ModelToPhysical(cfx, cfy);
                var clampedFrom = AnnotationGeometry.ClampPhysicalPointToBounds(mappedFrom.PhysicalX, mappedFrom.PhysicalY, monitorBounds);
                fromPx = clampedFrom.X;
                fromPy = clampedFrom.Y;
            }
        }

        var candidate = new PlannedAnnotation(
            Id: Guid.NewGuid().ToString("N"),
            Style: style,
            ModelX: clampedMx,
            ModelY: clampedMy,
            ModelWidth: Math.Min(effModelW, Math.Max(0, scaleMap.TargetWidth)),
            ModelHeight: Math.Min(effModelH, Math.Max(0, scaleMap.TargetHeight)),
            PhysicalX: px,
            PhysicalY: py,
            PhysicalWidth: pw,
            PhysicalHeight: ph,
            FromPhysicalX: fromPx,
            FromPhysicalY: fromPy,
            Label: label,
            Body: body,
            Accent: accent,
            Persist: persist,
            AnchorToWindow: anchorToWindow,
            DurationMs: durationMs,
            ClientId: clientId,
            StepNumber: stepNumber,
            PhysicalPoints: physicalPoints,
            Closed: closed,
            ArrowEnd: arrowEnd,
            Dashed: dashed,
            Curved: curved,
            FromMarkClientId: fromMarkId,
            ToMarkClientId: toMarkId,
            ConnectorFromBounds: connectorFromBounds,
            ConnectorToBounds: connectorToBounds,
            SpotlightCutouts: spotlightCutouts);

        if (activeApprovalPhysicalRect is { IsEmpty: false } activeApproval)
        {
            PhysicalRect expandedApproval = activeApproval.Inflate(8);
            if (candidate.IntersectsPhysicalRect(expandedApproval))
            {
                error = $"Refused mark #{indexForError}: annotations cannot cover an active approval card.";
                return false;
            }
        }

        planned = candidate;
        return true;
    }

    private static bool TryParsePhysicalPoints(
        JsonObject obj,
        int indexForError,
        ScreenScaleMap scaleMap,
        PhysicalRect monitorBounds,
        out List<PhysicalPoint> physicalPoints,
        out int firstModelX,
        out int firstModelY,
        out string? error)
    {
        physicalPoints = new List<PhysicalPoint>();
        firstModelX = 0;
        firstModelY = 0;
        error = null;

        if (!obj.TryGetPropertyValue("points", out JsonNode? ptsNode) || ptsNode is not JsonArray ptsArr)
        {
            error = $"Mark #{indexForError} (polyline/freehand) requires a 'points' array of at least 2 points.";
            return false;
        }

        if (ptsArr.Count < 2)
        {
            error = $"Mark #{indexForError} 'points' must contain at least 2 points.";
            return false;
        }

        if (ptsArr.Count > MaxPointsPerPath)
        {
            error = $"Mark #{indexForError} has too many points ({ptsArr.Count}); maximum is {MaxPointsPerPath} per path.";
            return false;
        }

        for (int i = 0; i < ptsArr.Count; i++)
        {
            int mx;
            int my;
            if (ptsArr[i] is JsonObject ptObj)
            {
                if (!TryGetRequiredInt(ptObj, "x", out mx) || !TryGetRequiredInt(ptObj, "y", out my))
                {
                    error = $"Mark #{indexForError} point #{i + 1} must have integer 'x' and 'y' coordinates.";
                    return false;
                }
            }
            else if (ptsArr[i] is JsonArray pair && pair.Count >= 2)
            {
                var wrapper = new JsonObject
                {
                    ["x"] = pair[0]?.DeepClone(),
                    ["y"] = pair[1]?.DeepClone()
                };
                if (!TryGetRequiredInt(wrapper, "x", out mx) || !TryGetRequiredInt(wrapper, "y", out my))
                {
                    error = $"Mark #{indexForError} point #{i + 1} must be [x, y] numeric coordinates.";
                    return false;
                }
            }
            else
            {
                error = $"Mark #{indexForError} point #{i + 1} must be an {{x, y}} object or [x, y] pair.";
                return false;
            }

            int cmx = Math.Clamp(mx, 0, Math.Max(0, scaleMap.TargetWidth));
            int cmy = Math.Clamp(my, 0, Math.Max(0, scaleMap.TargetHeight));
            if (i == 0)
            {
                firstModelX = cmx;
                firstModelY = cmy;
            }

            var mapped = scaleMap.ModelToPhysical(cmx, cmy);
            var clamped = AnnotationGeometry.ClampPhysicalPointToBounds(mapped.PhysicalX, mapped.PhysicalY, monitorBounds);
            var pt = new PhysicalPoint(clamped.X, clamped.Y);
            if (physicalPoints.Count == 0 || physicalPoints[^1] != pt)
            {
                physicalPoints.Add(pt);
            }
        }

        if (physicalPoints.Count < 2)
        {
            error = $"Mark #{indexForError} 'points' must contain at least 2 distinct points.";
            return false;
        }

        return true;
    }

    private static bool TryParseConnectorEndpoints(
        JsonObject obj,
        int indexForError,
        string? fromMarkId,
        string? toMarkId,
        int? fromMx,
        int? fromMy,
        ScreenScaleMap scaleMap,
        PhysicalRect monitorBounds,
        IReadOnlyDictionary<string, PhysicalRect>? availableMarkBounds,
        out PhysicalRect fromBounds,
        out PhysicalRect toBounds,
        out int toModelX,
        out int toModelY,
        out string? error)
    {
        fromBounds = PhysicalRect.Empty;
        toBounds = PhysicalRect.Empty;
        toModelX = 0;
        toModelY = 0;
        error = null;

        // Resolve "from" endpoint (either from_mark ID or explicit from_x/from_y).
        if (fromMarkId is not null)
        {
            if (availableMarkBounds is null || !availableMarkBounds.TryGetValue(fromMarkId, out fromBounds) || fromBounds.IsEmpty)
            {
                error = $"Mark #{indexForError} connector references from_mark '{fromMarkId}', which is unknown or no longer pinned (it may have faded when its window scrolled, another window was selected, or marks were cleared).";
                return false;
            }
        }
        else if (fromMx.HasValue && fromMy.HasValue)
        {
            int cfx = Math.Clamp(fromMx.Value, 0, Math.Max(0, scaleMap.TargetWidth));
            int cfy = Math.Clamp(fromMy.Value, 0, Math.Max(0, scaleMap.TargetHeight));
            var mapped = scaleMap.ModelToPhysical(cfx, cfy);
            var clamped = AnnotationGeometry.ClampPhysicalPointToBounds(mapped.PhysicalX, mapped.PhysicalY, monitorBounds);
            fromBounds = new PhysicalRect(clamped.X - 2, clamped.Y - 2, 4, 4);
        }
        else
        {
            error = $"Mark #{indexForError} connector requires 'from_mark' or ('from_x', 'from_y').";
            return false;
        }

        // Resolve "to" endpoint (either to_mark ID or explicit x/y).
        if (toMarkId is not null)
        {
            if (availableMarkBounds is null || !availableMarkBounds.TryGetValue(toMarkId, out toBounds) || toBounds.IsEmpty)
            {
                error = $"Mark #{indexForError} connector references to_mark '{toMarkId}', which is unknown or no longer pinned (it may have faded when its window scrolled, another window was selected, or marks were cleared).";
                return false;
            }

            int centerPx = toBounds.Left + toBounds.Width / 2;
            int centerPy = toBounds.Top + toBounds.Height / 2;
            toModelX = scaleMap.PhysicalWidth > 0
                ? Math.Clamp((int)Math.Round((centerPx - scaleMap.OriginX) * (double)scaleMap.TargetWidth / scaleMap.PhysicalWidth), 0, scaleMap.TargetWidth)
                : 0;
            toModelY = scaleMap.PhysicalHeight > 0
                ? Math.Clamp((int)Math.Round((centerPy - scaleMap.OriginY) * (double)scaleMap.TargetHeight / scaleMap.PhysicalHeight), 0, scaleMap.TargetHeight)
                : 0;
        }
        else if (TryGetRequiredInt(obj, "x", out int mx) && TryGetRequiredInt(obj, "y", out int my))
        {
            toModelX = Math.Clamp(mx, 0, Math.Max(0, scaleMap.TargetWidth));
            toModelY = Math.Clamp(my, 0, Math.Max(0, scaleMap.TargetHeight));
            var mapped = scaleMap.ModelToPhysical(toModelX, toModelY);
            var clamped = AnnotationGeometry.ClampPhysicalPointToBounds(mapped.PhysicalX, mapped.PhysicalY, monitorBounds);
            toBounds = new PhysicalRect(clamped.X - 2, clamped.Y - 2, 4, 4);
        }
        else
        {
            error = $"Mark #{indexForError} connector requires 'to_mark' or ('x', 'y').";
            return false;
        }

        if (fromMarkId is not null && toMarkId is not null && fromMarkId.Equals(toMarkId, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Mark #{indexForError} connector cannot connect mark '{fromMarkId}' to itself.";
            return false;
        }

        int fx = fromBounds.Left + fromBounds.Width / 2;
        int fy = fromBounds.Top + fromBounds.Height / 2;
        int tx = toBounds.Left + toBounds.Width / 2;
        int ty = toBounds.Top + toBounds.Height / 2;
        if (double.Hypot(tx - fx, ty - fy) < 4.0)
        {
            error = $"Mark #{indexForError} connector endpoints are too close together.";
            return false;
        }

        return true;
    }

    private static bool TryParseSpotlightCutouts(
        JsonObject obj,
        int indexForError,
        int? mw,
        int? mh,
        bool hasPrimarySize,
        ScreenScaleMap scaleMap,
        PhysicalRect monitorBounds,
        int maxCoordSpanX,
        int maxCoordSpanY,
        out List<PhysicalRect> cutouts,
        out int firstModelX,
        out int firstModelY,
        out int firstModelW,
        out int firstModelH,
        out string? error)
    {
        cutouts = new List<PhysicalRect>();
        firstModelX = 0;
        firstModelY = 0;
        firstModelW = 0;
        firstModelH = 0;
        error = null;

        if (!obj.TryGetPropertyValue("cutouts", out JsonNode? cNode) || cNode is not JsonArray cArr)
        {
            error = $"Mark #{indexForError} spotlight 'cutouts' must be a JSON array.";
            return false;
        }

        bool hasPrimary = hasPrimarySize
            && TryGetRequiredInt(obj, "x", out int pmx)
            && TryGetRequiredInt(obj, "y", out int pmy);
        int totalRequested = cArr.Count + (hasPrimary ? 1 : 0);
        if (totalRequested == 0)
        {
            error = $"Mark #{indexForError} spotlight 'cutouts' must contain at least 1 cutout rectangle.";
            return false;
        }

        if (totalRequested > MaxSpotlightCutoutsPerMark)
        {
            error = $"Mark #{indexForError} spotlight has too many cutouts ({totalRequested}); maximum is {MaxSpotlightCutoutsPerMark}.";
            return false;
        }

        var list = new List<PhysicalRect>();
        int fx = 0;
        int fy = 0;
        int fw = 0;
        int fh = 0;

        void AddCutout(int mx, int my, int w, int h)
        {
            int safeMx = Math.Clamp(mx, -maxCoordSpanX, maxCoordSpanX);
            int safeMy = Math.Clamp(my, -maxCoordSpanY, maxCoordSpanY);
            int effW = Math.Clamp(w, 8, maxCoordSpanX);
            int effH = Math.Clamp(h, 8, maxCoordSpanY);
            var (rawPx, rawPy) = scaleMap.ModelToPhysical(safeMx, safeMy);
            var (rawPw, rawPh) = scaleMap.ModelSizeToPhysical(effW, effH);
            PhysicalRect clamped = AnnotationGeometry.ClampPhysicalRectToBounds(
                new PhysicalRect(rawPx, rawPy, rawPw, rawPh),
                monitorBounds);
            if (list.Count == 0)
            {
                fx = Math.Clamp(mx, 0, Math.Max(0, scaleMap.TargetWidth));
                fy = Math.Clamp(my, 0, Math.Max(0, scaleMap.TargetHeight));
                fw = Math.Min(effW, Math.Max(0, scaleMap.TargetWidth));
                fh = Math.Min(effH, Math.Max(0, scaleMap.TargetHeight));
            }

            if (!list.Contains(clamped))
            {
                list.Add(clamped);
            }
        }

        if (hasPrimary)
        {
            TryGetRequiredInt(obj, "x", out int rx);
            TryGetRequiredInt(obj, "y", out int ry);
            AddCutout(rx, ry, mw!.Value, mh!.Value);
        }

        for (int i = 0; i < cArr.Count; i++)
        {
            if (cArr[i] is not JsonObject cObj)
            {
                error = $"Mark #{indexForError} spotlight cutout #{i + 1} must be a JSON object.";
                return false;
            }

            if (!TryGetRequiredInt(cObj, "x", out int cx)
                || !TryGetRequiredInt(cObj, "y", out int cy)
                || !TryGetRequiredInt(cObj, "width", out int cw)
                || !TryGetRequiredInt(cObj, "height", out int ch)
                || cw <= 4
                || ch <= 4)
            {
                error = $"Mark #{indexForError} spotlight cutout #{i + 1} requires integer x, y, width (>4), and height (>4).";
                return false;
            }

            AddCutout(cx, cy, cw, ch);
        }

        cutouts = list;
        firstModelX = fx;
        firstModelY = fy;
        firstModelW = fw;
        firstModelH = fh;
        return cutouts.Count > 0;
    }

    private static bool TryGetRequiredInt(JsonObject obj, string key, out int value)
    {
        int? parsed = AgentController.GetOptionalInt(obj, key);
        if (parsed.HasValue)
        {
            value = parsed.Value;
            return true;
        }

        value = 0;
        return false;
    }
}
