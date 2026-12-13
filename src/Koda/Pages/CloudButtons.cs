using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Pages;

/// <summary>A collection page's Send to Device and Keep Offline Everywhere buttons: shown only once
/// the profile is on a Cloud account, and the offline one shows whether the item is kept.</summary>
internal static class CloudButtons
{
    /// <summary>Keeps the buttons in step with Cloud while the page is loaded. Returns the update,
    /// for the page to call once it knows which item it shows.</summary>
    internal static Action Attach(Page page, Button? send, Button? offline, Func<string?> key)
    {
        void Update()
        {
            var connected = CloudHost.IsConnected;
            if (send is not null) send.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            if (offline is null) return;
            offline.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            var kept = key() is { } k && CloudHost.IsKeptOffline(k);
            if (offline.Content is FontIcon icon) icon.Glyph = kept ? "" : "";
            var label = kept ? "Kept Offline Everywhere" : "Keep Offline Everywhere";
            ToolTipService.SetToolTip(offline, kept ? "Kept offline everywhere. Click to stop." : label);
            AutomationProperties.SetName(offline, label);
        }
        void Changed() => page.DispatcherQueue.TryEnqueue(Update);
        page.Loaded += (_, _) => { CloudHost.Changed += Changed; Update(); };
        page.Unloaded += (_, _) => CloudHost.Changed -= Changed;
        return Update;
    }
}
