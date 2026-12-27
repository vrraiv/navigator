namespace SkydiveWin.Services;

public enum ConsequentialClickKind
{
    None,
    Payment,
    Permission,
    Destructive,
    Submit
}

/// <summary>
/// Recognizes buttons whose label says the click pays, grants a permission, deletes or submits. These clicks ask the
/// user first. The label comes from the app, so this protects on honest sites only: a hostile page can name its
/// buttons anything. Labels are English only. Send, Post and Reply are matched here too; inside a mail or chat app
/// the caller leaves them to the messaging send guard.
/// </summary>
public static class ConsequentialClickPolicy
{
    // A label matches when it equals an entry, or starts with an entry followed by a space ("Pay $20", "Delete 3 items").
    private static readonly (ConsequentialClickKind Kind, string[] Labels)[] PrefixLabels =
    [
        (ConsequentialClickKind.Payment,
            ["pay", "buy", "purchase", "place order", "place your order", "complete purchase", "complete order",
             "confirm purchase", "confirm payment", "confirm order", "subscribe", "donate", "send money"]),
        (ConsequentialClickKind.Permission, ["allow", "authorize", "authorise", "accept", "i agree", "grant access"]),
        (ConsequentialClickKind.Destructive,
            ["delete", "erase", "uninstall", "permanently delete", "empty recycle bin", "wipe"]),
        (ConsequentialClickKind.Submit, ["submit", "publish"])
    ];

    // Verbs that are common in harmless labels ("Reset zoom", "Remove filter", "Share screen") match only on their own.
    private static readonly (ConsequentialClickKind Kind, string[] Labels)[] ExactLabels =
    [
        (ConsequentialClickKind.Payment, ["transfer", "checkout and pay"]),
        (ConsequentialClickKind.Permission, ["grant", "approve", "agree", "yes, allow"]),
        (ConsequentialClickKind.Destructive, ["remove", "reset", "format", "discard", "clear all"]),
        (ConsequentialClickKind.Submit, ["confirm", "share", "sign"])
    ];

    // Web pages often build buttons from plain elements, which UI Automation reports as Text, Group, Image or Custom.
    private static readonly HashSet<string> ClickableControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "SplitButton", "MenuItem", "Hyperlink", "Link", "Text", "Group", "Image", "Custom", "Control"
    };

    /// <summary>
    /// <paramref name="controlType"/> excludes rows, tabs, documents and text boxes, so a list row or a document
    /// that happens to start with "Delete" is not gated. An unknown control type is treated as clickable.
    /// </summary>
    public static ConsequentialClickKind Classify(string? label, string? controlType)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return ConsequentialClickKind.None;
        }

        if (!string.IsNullOrWhiteSpace(controlType) && !ClickableControlTypes.Contains(controlType.Replace(" ", string.Empty)))
        {
            return ConsequentialClickKind.None;
        }

        string normalized = label.Replace("&", string.Empty).Trim().TrimEnd('.', '!', '\u2026', ':').Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            return ConsequentialClickKind.None;
        }

        if (IsCookieBannerLabel(normalized))
        {
            return ConsequentialClickKind.None;
        }

        if (SendGuardPolicy.IsSendLabel(normalized))
        {
            return ConsequentialClickKind.Submit;
        }

        foreach (var (kind, labels) in ExactLabels)
        {
            if (labels.Contains(normalized))
            {
                return kind;
            }
        }

        foreach (var (kind, labels) in PrefixLabels)
        {
            if (labels.Any(entry => normalized == entry || normalized.StartsWith(entry + " ", StringComparison.Ordinal)))
            {
                return kind;
            }
        }

        return ConsequentialClickKind.None;
    }

    /// <summary>
    /// Cookie banners are left out by the owner's choice: a card on every site was more noise than it was worth.
    /// That covers a bare "Accept" or "Accept all", and an accept or allow label that mentions cookies. A bare
    /// "Accept" on a terms dialog is left out with them, since the label alone cannot tell the two apart.
    /// "Accept terms", "Allow access" and the like still ask.
    /// </summary>
    private static bool IsCookieBannerLabel(string normalizedLabel) =>
        normalizedLabel is "accept" or "accept all"
        || ((normalizedLabel.StartsWith("accept", StringComparison.Ordinal) || normalizedLabel.StartsWith("allow", StringComparison.Ordinal))
            && normalizedLabel.Contains("cookie", StringComparison.Ordinal));

    /// <summary>A plain statement about undoing the click, shown on the approval card.</summary>
    public static string UndoNote(ConsequentialClickKind kind) => kind switch
    {
        ConsequentialClickKind.Payment => "Payments may not be reversible",
        ConsequentialClickKind.Permission => "Permissions can be hard to take back",
        ConsequentialClickKind.Submit => "Can't be taken back once it's sent",
        _ => "May not be reversible"
    };

    public static string Describe(ConsequentialClickKind kind) => kind switch
    {
        ConsequentialClickKind.Payment => "This looks like a payment or purchase.",
        ConsequentialClickKind.Permission => "This looks like it grants a permission or accepts terms.",
        ConsequentialClickKind.Destructive => "This looks like it deletes or resets something.",
        ConsequentialClickKind.Submit => "This looks like it submits or publishes something.",
        _ => string.Empty
    };
}
