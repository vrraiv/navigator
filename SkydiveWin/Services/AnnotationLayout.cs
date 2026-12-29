using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkydiveWin.Models;

namespace SkydiveWin.Services;

public readonly record struct DipPoint(double X, double Y);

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

public readonly record struct BracketLayout(
    bool PlaceOnRight,
    double BracketX,
    double TickEndX,
    double TopY,
    double BottomY,
    DipPoint CaptionPreferredTopLeft);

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
    int DurationMs)
{
    /// <summary>Approximate physical footprint of this mark on screen for overlap checks.</summary>
    public PhysicalRect PhysicalBounds => ComputePhysicalBounds();

    private PhysicalRect ComputePhysicalBounds()
    {
        if (Style == AnnotationStyle.Arrow && FromPhysicalX.HasValue && FromPhysicalY.HasValue)
        {
            int left = Math.Min(PhysicalX, FromPhysicalX.Value) - 16;
            int top = Math.Min(PhysicalY, FromPhysicalY.Value) - 16;
            int right = Math.Max(PhysicalX, FromPhysicalX.Value) + 16;
            int bottom = Math.Max(PhysicalY, FromPhysicalY.Value) + 16;
            return new PhysicalRect(left, top, Math.Max(32, right - left), Math.Max(32, bottom - top));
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
    /// Computes all rectangles excluded from the spotlight dimming scrim.
    /// Excludes an active approval card when one is showing, without leaving an undimmed corner while idle.
    /// </summary>
    public static IReadOnlyList<DipRect> ComputeSpotlightCutouts(
        IReadOnlyList<DipRect> spotlightRects,
        DipRect? activeApprovalRect = null)
    {
        var cutouts = new List<DipRect>(spotlightRects.Count + 1);
        foreach (DipRect r in spotlightRects)
        {
            if (!r.IsEmpty)
            {
                cutouts.Add(r);
            }
        }

        if (activeApprovalRect is { IsEmpty: false } active)
        {
            cutouts.Add(active.Inflate(6.0));
        }

        return cutouts;
    }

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

    public static AnnotationPlanResult ParseSingleAnnotation(
        JsonObject input,
        ScreenScaleMap scaleMap,
        int currentPinnedCount,
        PhysicalRect? activeApprovalPhysicalRect = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!TryParseSingleMark(
                input,
                indexForError: 1,
                scaleMap,
                defaultPersist: false,
                defaultAnchorToWindow: true,
                defaultDurationMs: 1800,
                activeApprovalPhysicalRect,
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
        PhysicalRect? activeApprovalPhysicalRect = null)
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

        var planned = new List<PlannedAnnotation>(marksArray.Count);
        var allMarkTexts = new List<(string? Label, string? Body)>(marksArray.Count);
        int skippedForPinnedLimit = 0;

        for (int i = 0; i < marksArray.Count; i++)
        {
            if (marksArray[i] is not JsonObject markObj)
            {
                return AnnotationPlanResult.Fail($"Mark #{i + 1} in 'marks' must be a JSON object.");
            }

            if (!TryParseSingleMark(
                    markObj,
                    indexForError: i + 1,
                    scaleMap,
                    defaultPersist,
                    defaultAnchor,
                    defaultDuration,
                    activeApprovalPhysicalRect,
                    out PlannedAnnotation? mark,
                    out string? error))
            {
                return AnnotationPlanResult.Fail(error!);
            }

            allMarkTexts.Add((mark!.Label, mark.Body));

            if (mark.Persist)
            {
                if (remainingPinnedSlots > 0)
                {
                    planned.Add(mark);
                    remainingPinnedSlots--;
                }
                else
                {
                    skippedForPinnedLimit++;
                }
            }
            else
            {
                planned.Add(mark);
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

    public static AnnotationStyle ParseAnnotationStyle(string? rawStyle, bool hasSize, bool hasBody)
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
        }

        if (hasBody) return AnnotationStyle.Callout;
        return hasSize ? AnnotationStyle.Box : AnnotationStyle.Target;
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

    private static bool TryParseSingleMark(
        JsonObject obj,
        int indexForError,
        ScreenScaleMap scaleMap,
        bool defaultPersist,
        bool defaultAnchorToWindow,
        int defaultDurationMs,
        PhysicalRect? activeApprovalPhysicalRect,
        out PlannedAnnotation? planned,
        out string? error)
    {
        planned = null;
        error = null;

        if (!TryGetRequiredInt(obj, "x", out int mx) || !TryGetRequiredInt(obj, "y", out int my))
        {
            error = $"Mark #{indexForError} is missing required integer coordinates 'x' and 'y'.";
            return false;
        }

        int? mw = AgentController.GetOptionalInt(obj, "width");
        int? mh = AgentController.GetOptionalInt(obj, "height");
        int? fromMx = AgentController.GetOptionalInt(obj, "from_x");
        int? fromMy = AgentController.GetOptionalInt(obj, "from_y");
        string? rawStyle = AgentController.GetOptionalString(obj, "style");
        string? rawColor = AgentController.GetOptionalString(obj, "color");
        string? rawLabel = AgentController.GetOptionalString(obj, "label");
        string label = rawLabel is null
            ? "Highlight"
            : AnnotationSafetyPolicy.SanitizeText(rawLabel, AnnotationSafetyPolicy.MaxLabelLength);
        string? rawBody = AgentController.GetOptionalString(obj, "body");
        string? body = string.IsNullOrWhiteSpace(rawBody)
            ? null
            : AnnotationSafetyPolicy.SanitizeText(rawBody, AnnotationSafetyPolicy.MaxBodyLength);

        var (isImitation, imitationReason) = AnnotationSafetyPolicy.CheckApprovalImitation(label, body);
        if (isImitation)
        {
            error = $"Refused mark #{indexForError}: annotations cannot imitate Navigator's approval cards ({imitationReason}).";
            return false;
        }

        bool persist = AgentController.GetOptionalBool(obj, "persist") ?? defaultPersist;
        bool anchorToWindow = AgentController.GetOptionalBool(obj, "anchor_to_window") ?? defaultAnchorToWindow;
        int durationMs = Math.Clamp(AgentController.GetOptionalInt(obj, "duration_ms") ?? defaultDurationMs, 400, 8000);

        bool hasSize = mw.HasValue && mh.HasValue && mw.Value > 4 && mh.Value > 4;
        AnnotationStyle style = ParseAnnotationStyle(rawStyle, hasSize, !string.IsNullOrWhiteSpace(body));
        OverlayAccent accent = ParseAnnotationAccent(rawColor);

        int maxCoordSpanX = Math.Max(1000, scaleMap.TargetWidth * 4);
        int maxCoordSpanY = Math.Max(1000, scaleMap.TargetHeight * 4);
        int safeMx = Math.Clamp(mx, -maxCoordSpanX, maxCoordSpanX);
        int safeMy = Math.Clamp(my, -maxCoordSpanY, maxCoordSpanY);
        int clampedMx = Math.Clamp(mx, 0, Math.Max(0, scaleMap.TargetWidth));
        int clampedMy = Math.Clamp(my, 0, Math.Max(0, scaleMap.TargetHeight));

        int effModelW = 0;
        int effModelH = 0;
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

        int pw = 0;
        int ph = 0;
        if (effModelW > 0 && effModelH > 0)
        {
            (pw, ph) = scaleMap.ModelSizeToPhysical(effModelW, effModelH);
        }

        var monitorBounds = new PhysicalRect(
            scaleMap.OriginX,
            scaleMap.OriginY,
            Math.Max(1, scaleMap.PhysicalWidth),
            Math.Max(1, scaleMap.PhysicalHeight));

        int px;
        int py;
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

        int? fromPx = null;
        int? fromPy = null;
        if (fromMx.HasValue && fromMy.HasValue)
        {
            int cfx = Math.Clamp(fromMx.Value, 0, Math.Max(0, scaleMap.TargetWidth));
            int cfy = Math.Clamp(fromMy.Value, 0, Math.Max(0, scaleMap.TargetHeight));
            var mappedFrom = scaleMap.ModelToPhysical(cfx, cfy);
            var clampedFrom = AnnotationGeometry.ClampPhysicalPointToBounds(mappedFrom.PhysicalX, mappedFrom.PhysicalY, monitorBounds);
            fromPx = clampedFrom.X;
            fromPy = clampedFrom.Y;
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
            DurationMs: durationMs);

        if (activeApprovalPhysicalRect is { IsEmpty: false } activeApproval)
        {
            PhysicalRect expandedApproval = activeApproval.Inflate(8);
            if (candidate.PhysicalBounds.Intersects(expandedApproval))
            {
                error = $"Refused mark #{indexForError}: annotations cannot cover an active approval card.";
                return false;
            }
        }

        planned = candidate;
        return true;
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
