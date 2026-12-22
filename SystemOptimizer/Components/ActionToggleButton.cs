using System;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace SystemOptimizer.Components;

/// <summary>
/// A toggle whose work is done in its Click handler. The standard toggle peer only flips IsChecked, so a screen reader
/// would show the button as on while nothing happened. Here an automation toggle is a full click.
/// </summary>
public sealed class ActionToggleButton : ToggleButton
{
    protected override AutomationPeer OnCreateAutomationPeer() => new ActionToggleButtonAutomationPeer(this);

    internal void PerformClick() => OnClick();
}

internal sealed class ActionToggleButtonAutomationPeer(ActionToggleButton owner)
    : ToggleButtonAutomationPeer(owner), IToggleProvider
{
    void IToggleProvider.Toggle()
    {
        if (!IsEnabled()) throw new ElementNotEnabledException();

        // The handler may open a dialog, which must not block the automation client.
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(((ActionToggleButton)Owner).PerformClick));
    }
}
