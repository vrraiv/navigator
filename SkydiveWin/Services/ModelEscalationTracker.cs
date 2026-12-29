using System.Text;

namespace SkydiveWin.Services;

/// <summary>
/// Pure, unit-testable escalation state tracker for AgentController.
/// Detects repeated consecutive tool errors, max_tokens truncations, or zero-progress action loops,
/// gates escalation to a stronger model once per run, and constructs a clean plain-English handoff
/// prompt so model-bound thinking signatures from the weaker model are never replayed to the stronger model.
/// </summary>
public sealed class ModelEscalationTracker
{
    private readonly List<string> _recentBlockers = new();

    public string ActiveModel { get; private set; }
    public int ConsecutiveStallTurns { get; private set; }
    public bool HasAttemptedEscalation { get; private set; }
    public IReadOnlyList<string> RecentBlockers => _recentBlockers;

    public ModelEscalationTracker(string initialModel)
    {
        ActiveModel = initialModel;
    }

    public void RecordTurnOutcome(bool hadErrorOrTruncation, bool hadMeaningfulProgress, string? blockerNote = null)
    {
        if (hadErrorOrTruncation || !hadMeaningfulProgress)
        {
            ConsecutiveStallTurns++;
            if (!string.IsNullOrWhiteSpace(blockerNote))
            {
                string trimmed = blockerNote.Trim();
                if (trimmed.Length > 160)
                {
                    trimmed = trimmed[..157] + "...";
                }

                _recentBlockers.Add(trimmed);
                while (_recentBlockers.Count > 4)
                {
                    _recentBlockers.RemoveAt(0);
                }
            }
        }
        else
        {
            ConsecutiveStallTurns = 0;
        }
    }

    public bool ShouldOfferEscalation(
        bool enabled,
        string escalationModel,
        int failureThreshold)
    {
        if (!enabled || HasAttemptedEscalation || string.IsNullOrWhiteSpace(escalationModel))
        {
            return false;
        }

        string target = escalationModel.Trim();
        if (ModelPricing.IsSameConfiguredModel(ActiveModel, target))
        {
            return false;
        }

        // Never offer to "escalate" to an equal or weaker/older model (e.g. Opus 5.6 -> Sonnet 5.6 or Sonnet 5.6 -> Sonnet 4.6).
        int? activeRank = ModelPricing.GetCapabilityRank(ActiveModel);
        int? targetRank = ModelPricing.GetCapabilityRank(target);
        if (activeRank.HasValue && targetRank.HasValue && targetRank.Value <= activeRank.Value)
        {
            return false;
        }

        int threshold = Math.Clamp(failureThreshold, 2, 10);
        return ConsecutiveStallTurns >= threshold;
    }

    public void MarkEscalationAttempted() => HasAttemptedEscalation = true;

    public void SwitchModel(string newModel)
    {
        ActiveModel = newModel.Trim();
        ConsecutiveStallTurns = 0;
        HasAttemptedEscalation = true;
    }

    /// <summary>Navigator's own part of the hand-off. The user's request is restated separately every turn.</summary>
    public string BuildHandoffSummary(string previousModel) =>
        $"[Escalation handoff from {FormatFriendlyModelName(previousModel)} after {ConsecutiveStallTurns} stalled/failed attempts] "
        + "Use the fresh screenshot and live UIA snapshot to choose a cleaner approach and finish the user's request.";

    /// <summary>What earlier tools reported. It can quote file or screen text, so it is sent as content.</summary>
    public string? BuildBlockerNotes() =>
        _recentBlockers.Count == 0
            ? null
            : "Blockers reported during the earlier attempts:\n- " + string.Join("\n- ", _recentBlockers);

    public string BuildHandoffNote(string originalInstruction, string previousModel)
    {
        var sb = new StringBuilder();
        sb.Append($"[Escalation handoff from {FormatFriendlyModelName(previousModel)} after {ConsecutiveStallTurns} stalled/failed attempts] ");
        sb.Append($"Complete the user's original request: \"{originalInstruction}\".");

        if (_recentBlockers.Count > 0)
        {
            sb.Append(" Recent blockers encountered:");
            foreach (string b in _recentBlockers)
            {
                sb.Append($"\n- {b}");
            }
        }

        sb.Append("\nUse the fresh screenshot and live UIA snapshot below to choose a cleaner approach and finish the task.");
        return sb.ToString();
    }

    public static string FormatFriendlyModelName(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return "stronger model";
        }

        if (ModelPricing.ResolveCanonicalModelId(modelId) is not null)
        {
            return ModelPricing.FormatPlainName(modelId);
        }

        string lower = modelId.Trim().ToLowerInvariant();
        if (lower.Contains("fable"))
        {
            return "Claude Fable";
        }
        if (lower.Contains("opus"))
        {
            return "Claude Opus";
        }
        if (lower.Contains("sonnet"))
        {
            return "Claude Sonnet";
        }
        if (lower.Contains("haiku"))
        {
            return "Claude Haiku";
        }

        return modelId.Trim();
    }

    public static string FormatCostGuidance(string? targetModelId)
    {
        string lower = (targetModelId ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("opus"))
        {
            return "~$0.03–$0.08 per turn (cached) vs ~$0.0005–$0.0015 on Haiku";
        }
        if (lower.Contains("sonnet"))
        {
            return "~$0.015–$0.04 per turn (cached) vs ~$0.0005–$0.0015 on Haiku";
        }

        return "standard model pricing";
    }
}
