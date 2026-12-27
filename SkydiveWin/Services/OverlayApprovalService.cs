using System.Windows;

namespace SkydiveWin.Services;

/// <summary>
/// Shows the non-activating, capture-excluded ApprovalWindow above OverlayWindow and wires
/// global Ctrl+Shift+Y / Ctrl+Shift+N chord handling through KillSwitchService while waiting.
/// </summary>
public sealed class OverlayApprovalService : IApprovalService
{
    private readonly KillSwitchService _killSwitch;

    public OverlayApprovalService(KillSwitchService killSwitch)
    {
        _killSwitch = killSwitch;
    }

    public async Task<ApprovalDecision> RequestApprovalAsync(
        ApprovalRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ApprovalWindow? window = null;
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            window = new ApprovalWindow(request);
            window.Show();
        });

        if (window is null)
        {
            return new ApprovalDecision(false, "Unable to show approval card");
        }

        void OnApprovalChord(bool approved)
        {
            window.Resolve(approved, approved ? "Ctrl+Shift+Y chord" : "Ctrl+Shift+N chord");
        }

        _killSwitch.ApprovalDecisionKeyPressed += OnApprovalChord;
        _killSwitch.SetApprovalListening(true);

        using var reg = cancellationToken.Register(() => window.Resolve(false, "Cancelled"));

        try
        {
            ApprovalDecision decision = await window.DecisionTask.ConfigureAwait(false);
            if (decision.Approved)
            {
                // Ctrl+Shift+Y approves while Ctrl and Shift are still down. Wait for them to come up, so that what
                // Navigator does next is not turned into a shortcut. If they never come up, nothing is sent.
                bool released = await ModifierKeyRelease
                    .WaitAsync(ModifierKeyRelease.AnyModifierPhysicallyHeld, cancellationToken)
                    .ConfigureAwait(false);
                if (!released)
                {
                    return new ApprovalDecision(false, ModifierKeyRelease.StillHeldSource);
                }
            }

            return decision;
        }
        finally
        {
            _killSwitch.SetApprovalListening(false);
            _killSwitch.ApprovalDecisionKeyPressed -= OnApprovalChord;
        }
    }
}
