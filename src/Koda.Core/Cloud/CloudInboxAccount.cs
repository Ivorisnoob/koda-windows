namespace Koda.Core.Cloud;

public sealed partial class CloudAccount
{
    internal Task QueueDeliveryAsync(string device, string action, CloudItem item, CancellationToken ct = default)
        => Serial(async () =>
        {
            await ReadCollections(ct);
            _usesReplica = true;
            var active = Info()["devices"]!.AsArray().OfType<System.Text.Json.Nodes.JsonObject>()
                .Any(row => Str(row, "device_id") == device && Flag(row, "active") && !Flag(row, "this_device"));
            if (!active) throw new CloudException("device_missing", "That device is no longer on this account.");
            var (key, value) = CloudInbox.Make(device, action, item, Now);
            WriteChange("inbox", key, value);
            Save();
            return true;
        }, ct);

    internal Task<IReadOnlyList<CloudDelivery>> TakeInboxAsync(CancellationToken ct = default) => Serial(() =>
    {
        if (!_serverCollections.Contains("inbox")) return Task.FromResult<IReadOnlyList<CloudDelivery>>(Array.Empty<CloudDelivery>());
        var (seen, items) = CloudInbox.Ready(_replica.Snapshot("inbox"), Need(Info(), "device_id"), Now);
        foreach (var key in seen) WriteChange("inbox", key, null);
        if (seen.Count > 0) Save();
        return Task.FromResult(items);
    }, ct);
}
