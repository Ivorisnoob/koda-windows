using System.Globalization;
using System.Text.Json.Nodes;
using Koda.Core.Cloud;
using Koda.Core.Profiles;
using Koda.Interop;
using Koda.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Koda.Pages;

internal sealed class CloudDialog
{
    private readonly CloudAccount _cloud;
    private readonly CancellationTokenSource _closed = new();
    private readonly StackPanel _panel = new() { MinWidth = 340, Spacing = 8 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel _actions = new() { Spacing = 8 };
    private readonly TextBox _server = new() { Header = "Server address", Text = CloudAccount.DefaultServer };
    private readonly ContentDialog _dialog;
    private bool _busy;

    private CloudDialog(XamlRoot root)
    {
        _cloud = CloudHost.ActiveAccount;
        _panel.Children.Add(_status);
        _panel.Children.Add(_actions);
        _dialog = new ContentDialog
        {
            XamlRoot = root, Title = "Koda Cloud (preview)", CloseButtonText = "Close",
            Content = new ScrollViewer { Content = _panel, MaxHeight = 540, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        _dialog.Opened += async (_, _) => await Run(Load);
        _dialog.Closing += (_, _) => _closed.Cancel();
    }

    internal static async Task ShowAsync(XamlRoot root)
    {
        var view = new CloudDialog(root);
        try { await view._dialog.ShowAsync(); }
        finally
        {
            view._closed.Cancel();
            view._closed.Dispose();
        }
    }

    private static TextBlock Label(string message) => new() { Text = message, TextWrapping = TextWrapping.Wrap };
    private Button Add(string label, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += async (_, _) => await Run(action);
        _actions.Children.Add(button);
        return button;
    }

    private async Task Run(Func<Task> action)
    {
        if (_busy || _closed.IsCancellationRequested) return;
        _busy = true;
        try { await action(); }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (Exception e)
        {
            _status.Text = e is CloudException ? e.Message : "Koda Cloud couldn't complete that action. Check your connection and try again.";
            _actions.Children.Clear();
            Add("Back", Load);
        }
        finally { _busy = false; }
    }

    private async Task Load()
    {
        var ct = _closed.Token;
        var info = await _cloud.OpenAsync(ct);
        _actions.Children.Clear();
        if (info is null)
        {
            _status.Text = "Connect this profile to Koda Cloud. This preview supports account and device setup and manual sync for your library and profile name.";
            _actions.Children.Add(_server);
            Add("Create account", async () => ShowWords(await _cloud.CreateAsync(_server.Text, Environment.MachineName, ct)));
            Add("Join an account", Join);
            Add("Recover an account", Recover);
            return;
        }

        _status.Text = "Connected to " + Read(info, "origin");
        if (CloudHost.LastStatus is { } status) _status.Text += "\n" + status;
        var list = info["devices"]?.AsArray();
        foreach (var node in list ?? new JsonArray())
        {
            var device = node!.AsObject();
            if (device["active"]?.GetValue<bool>() == false) continue;
            var id = Read(device, "id") ?? Read(device, "device_id");
            if (id is null) continue;
            var name = Read(device, "name") ?? "Unnamed device";
            var platform = Read(device, "platform") ?? "windows";
            var isHere = id == Read(info, "device_id");
            _actions.Children.Add(Label($"{name} ({platform})" + (isHere ? " · This PC" : "")));
            if (!isHere && CloudHost.Devices.Any(d => d.Id == id && d.Online))
                Add("Control " + name, () => Control(id, name));
            Add("Rename " + name, () => Rename(id, name, platform));
            if (!isHere)
                Add("Remove " + name, () => ConfirmAction($"Remove {name}?", "This device won't receive future Cloud changes.",
                    async () => { await _cloud.RemoveAsync(id, ct); await Load(); }));
        }
        Add("Refresh devices and usage", async () =>
        {
            await _cloud.ReadAccountAsync(ct);
            var usage = await _cloud.ReadUsageAsync(ct);
            await Load();
            var dateByDevice = usage["devices_seen"]?.AsArray() ?? new JsonArray();
            var plan = Read(usage, "plan");
            if (plan is not null) _status.Text += $" · {plan} plan";
            if (usage["read_only"]?.GetValue<bool>() == true) _status.Text += " · Read-only device";
            foreach (var row in dateByDevice)
            {
                var item = row!.AsObject();
                var deviceId = Read(item, "device_id");
                var match = list?.Select(x => x!.AsObject()).FirstOrDefault(x => Read(x, "id") == deviceId || Read(x, "device_id") == deviceId);
                var deviceName = match is null ? "Unnamed device" : Read(match, "name") ?? "Unnamed device";
                var ms = item["last_seen_ms"]?.GetValue<long>() ?? 0;
                var detail = ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "Never";
                _actions.Children.Add(Label($"{deviceName}: last seen {detail}"));
            }
        });
        Add("Sync library and profile", () => ConfirmAction("Sync this profile’s library?",
            "This merges your likes, saved items, followed artists, playlists and profile name with the Cloud account. Play history syncs only if enabled in Settings. Downloads and playback controls are not enabled in this preview.",
            async () =>
            {
                await CloudHost.SyncNowAsync(ct);
                await Load();
                _status.Text += " · Library synced";
            }));
        Add(CloudHost.BackgroundEnabled ? "Turn off background sync" : "Turn on background sync", async () =>
        {
            await CloudHost.ToggleBackgroundAsync(!CloudHost.BackgroundEnabled, ct);
            await Load();
        });
        Add("Add another device", AddDevice);
        Add("Replace recovery words", () => ConfirmAction("Replace the recovery words?",
            "The old words stop working. Save the new words when they appear.",
            async () => ShowWords(await _cloud.ReplaceRecoveryWordsAsync(ct))));
        Add("Disconnect this PC", () => ConfirmAction("Disconnect this PC?", "This keeps the Cloud account and local library.",
            async () => { await CloudHost.StopBackgroundAsync(); await _cloud.DisconnectAsync(ct); await Load(); }));
        Add("Delete Cloud account", () => ConfirmAction("Delete the Cloud account on every device?",
            "The Cloud account and its synced data will be permanently deleted. Your local library stays on this PC.",
            async () => { await _cloud.DeleteCloudAccountAsync(ct); await CloudHost.StopBackgroundAsync(); await Load(); }));
    }

    private static string? Read(JsonObject j, string key) => j[key]?.GetValue<string>();

    private Task ConfirmAction(string title, string detail, Func<Task> action)
    {
        _actions.Children.Clear();
        _status.Text = title;
        _actions.Children.Add(Label(detail));
        Add("Cancel", Load);
        Add("Confirm", action);
        return Task.CompletedTask;
    }

    private Task Control(string deviceId, string name)
    {
        _actions.Children.Clear();
        var playing = CloudHost.Devices.FirstOrDefault(d => d.Id == deviceId)?.NowPlaying;
        _status.Text = playing is null ? name : $"{name} · {playing}";
        async Task Command(string action, long amount = 0)
        {
            _status.Text = $"{name} · Waiting for response…";
            _status.Text = await CloudHost.ControlDeviceAsync(deviceId, action, amount);
        }
        Add("Play Here", async () =>
        {
            _status.Text = $"{name} · Moving playback…";
            _status.Text = await CloudHost.PlayHereAsync(deviceId);
        });
        Add("Play", () => Command("play"));
        Add("Pause", () => Command("pause"));
        Add("Previous", () => Command("previous"));
        Add("Next", () => Command("next"));
        var seconds = new NumberBox { Header = "Seek to (seconds)", Minimum = 0, Maximum = 604800, Value = 0 };
        _actions.Children.Add(seconds);
        Add("Seek", () => double.IsFinite(seconds.Value) ? Command("seek", (long)(1000 * seconds.Value)) : Task.CompletedTask);
        var volume = new NumberBox { Header = "Volume (%)", Minimum = 0, Maximum = 100, Value = 50 };
        _actions.Children.Add(volume);
        Add("Set volume", () => double.IsFinite(volume.Value) ? Command("set_volume", (long)volume.Value) : Task.CompletedTask);
        Add("Back", Load);
        return Task.CompletedTask;
    }

    private Task Rename(string id, string name, string platform)
    {
        _actions.Children.Clear();
        _status.Text = "Rename device";
        var input = new TextBox { Header = "Device name", Text = name, MaxLength = 64 };
        _actions.Children.Add(input);
        Add("Save name", async () =>
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            await _cloud.RenameAsync(id, input.Text, platform, _closed.Token);
            await Load();
        });
        Add("Cancel", Load);
        return Task.CompletedTask;
    }

    private void ShowWords(string words)
    {
        _status.Text = "Write down these 24 recovery words and keep them somewhere safe. Anyone with them can recover your account. They won't be shown again.";
        _actions.Children.Clear();
        _actions.Children.Add(Label(words));
        Add("I've saved the words", Load);
    }

    private Task Join()
    {
        _status.Text = "Enter the code or paste the pairing link shown on a device already connected.";
        _actions.Children.Clear();
        var code = new TextBox { Header = "Pairing code or link", MaxLength = 1024 };
        _actions.Children.Add(code);
        Add("Start pairing", async () =>
        {
            var value = code.Text.Trim();
            if (value.Length == 0) return;
            _actions.Children.Clear();
            _status.Text = "Waiting for the other device…";
            await _cloud.JoinAsync(_server.Text, value, CompareDigits, _closed.Token);
            await Load();
        });
        Add("Cancel", Load);
        return Task.CompletedTask;
    }

    private async Task AddDevice()
    {
        _status.Text = "Opening a pairing session…";
        _actions.Children.Clear();
        await _cloud.AddDeviceAsync((code, link) =>
        {
            _status.Text = "Open Koda Cloud on the other device and enter this code:";
            _actions.Children.Add(Label(code));
            _actions.Children.Add(new TextBox { Header = "Pairing link", Text = link, IsReadOnly = true, TextWrapping = TextWrapping.Wrap });
        }, CompareDigits, _closed.Token);
        await Load();
    }

    private async Task<bool> CompareDigits(string digits, CancellationToken ct)
    {
        _status.Text = $"Do these six digits match on both devices? {digits}";
        _actions.Children.Clear();
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Choice(string text, bool value)
        {
            var button = new Button { Content = text };
            button.Click += (_, _) => decision.TrySetResult(value);
            _actions.Children.Add(button);
        }
        Choice("They match", true);
        Choice("They don't match", false);
        var confirmed = await decision.Task.WaitAsync(ct);
        _status.Text = "Waiting for pairing to finish…";
        _actions.Children.Clear();
        return confirmed;
    }

    private Task Recover()
    {
        _status.Text = "Enter the 24 recovery words from your Cloud account.";
        _actions.Children.Clear();
        var words = new PasswordBox { Header = "Recovery words", PasswordRevealMode = PasswordRevealMode.Hidden };
        _actions.Children.Add(words);
        Add("Recover", async () =>
        {
            var value = words.Password;
            words.Password = "";
            await _cloud.RecoverAsync(_server.Text, value, Environment.MachineName, _closed.Token);
            await Load();
        });
        Add("Cancel", Load);
        return Task.CompletedTask;
    }
}
