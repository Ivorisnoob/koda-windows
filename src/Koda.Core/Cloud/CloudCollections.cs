using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>
/// The protocol's register/history projection. It never infers a deletion from an absent key.
/// Unknown collections/fields do not change the local library.
/// </summary>
internal sealed class CloudCollections
{
    private readonly Dictionary<string, Dictionary<string, Entry>> _entries = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
        { "likes", "playlists", "history", "profile", "keep_offline", "inbox" };
    private sealed record Entry(Clock Version, JsonNode? Value);
    internal readonly record struct Clock(long Milliseconds, uint Count, string Device) : IComparable<Clock>
    {
        public int CompareTo(Clock other)
        {
            var order = Milliseconds.CompareTo(other.Milliseconds);
            if (order == 0) order = Count.CompareTo(other.Count);
            return order == 0 ? string.CompareOrdinal(Device, other.Device) : order;
        }

        public static Clock? Read(JsonNode? ms, JsonNode? count, JsonNode? id)
        {
            if (ms is not JsonValue m || !m.TryGetValue<long>(out var time) || time < 0
                || count is not JsonValue c || !c.TryGetValue<uint>(out var counter)
                || id is not JsonValue d || !d.TryGetValue<string>(out var device)
                || device.Length != 32 || device.Any(ch => !char.IsAsciiHexDigit(ch))) return null;
            return new(time, counter, device.ToLowerInvariant());
        }
    }

    public bool Apply(JsonObject operation)
    {
        if (Text(operation, "collection") is not { } collection || !Supported.Contains(collection)
            || Text(operation, "change") is not { } body
            || Clock.Read(operation["hlc_ms"], operation["hlc_count"], operation["device_id"]) is not { } clock)
            return false;
        try
        {
            return JsonNode.Parse(Convert.FromBase64String(body)) is JsonObject change && Apply(collection, change, clock);
        }
        catch (FormatException) { return false; }
        catch (JsonException) { return false; }
    }

    internal bool Apply(string collection, JsonObject change, Clock clock)
    {
        if (!Supported.Contains(collection) || Text(change, "k") is not { Length: > 0 } key || !change.ContainsKey("v")) return false;
        var value = change["v"];
        if (collection == "history" && !ValidHistory(key, value)) return false;
        if (!_entries.TryGetValue(collection, out var entries))
            _entries.Add(collection, entries = new(StringComparer.Ordinal));
        entries.TryGetValue(key, out var before);
        var newer = before is null || clock.CompareTo(before.Version) > 0;
        if (collection == "history" && key.StartsWith("play:", StringComparison.Ordinal))
        {
            var heard = Math.Max(Nonnegative(before?.Value, "heard_ms"), Nonnegative(value, "heard_ms"));
            if (!newer && heard == Nonnegative(before?.Value, "heard_ms")) return false;
            var merged = (newer ? value! : before!.Value!).DeepClone().AsObject();
            if (heard != 0) merged["heard_ms"] = heard;
            entries[key] = new(newer ? clock : before!.Version, merged);
            return true;
        }

        if (!newer) return false;
        entries[key] = new(clock, value?.DeepClone());
        return true;
    }

    public JsonObject Snapshot(string collection)
    {
        var items = new JsonArray();
        if (_entries.TryGetValue(collection, out var entries))
        {
            foreach (var (key, item) in entries.OrderBy(x => Encoding.UTF8.GetBytes(x.Key), ByteComparer.Instance))
            {
                var c = item.Version;
                items.Add(new JsonObject { ["k"] = key, ["v"] = item.Value?.DeepClone(),
                    ["c"] = new JsonArray(JsonValue.Create(c.Milliseconds), JsonValue.Create(c.Count), JsonValue.Create(c.Device)) });
            }
        }
        return new() { ["items"] = items };
    }

    public void ApplySnapshot(string collection, JsonObject body)
    {
        if (body["items"] is not JsonArray items) return;
        foreach (var row in items.OfType<JsonObject>())
            if (row["c"] is JsonArray { Count: 3 } c && Clock.Read(c[0], c[1], c[2]) is { } clock)
                Apply(collection, row, clock);
    }

    public IEnumerable<JsonObject> VisibleHistory()
    {
        if (!_entries.TryGetValue("history", out var history)) yield break;
        var clears = history.Where(row => row.Key.StartsWith("clear:", StringComparison.Ordinal))
            .Select(row => row.Value.Value!.AsObject())
            .Select(x => (From: Nonnegative(x, "from"), To: Nonnegative(x, "to"), Song: Text(x, "song")))
            .ToArray();
        foreach (var (key, entry) in history)
        {
            if (!key.StartsWith("play:", StringComparison.Ordinal)) continue;
            var play = entry.Value!.AsObject();
            var at = Nonnegative(play, "at");
            var songId = Text(play["song"], "id");
            if (!clears.Any(c => at >= c.From && at <= c.To && (c.Song is null || c.Song == songId)))
                yield return play.DeepClone().AsObject();
        }
    }

    private static bool ValidHistory(string key, JsonNode? value)
    {
        if (value is not JsonObject obj) return false;
        var split = key.Split(':');
        if (split is ["play", var song, var at])
            return song.Length > 0 && Text(obj["song"], "id") == song
                && Milliseconds(at, out var time) && Number(obj, "at") == time;
        if (split is ["clear", _, _] or ["clear", _, _, _])
            return Milliseconds(split[1], out var from) && Milliseconds(split[2], out var to) && from <= to
                && Number(obj, "from") == from && Number(obj, "to") == to
                && (split.Length == 3 ? !obj.ContainsKey("song") : split[3].Length > 0 && Text(obj, "song") == split[3]);
        return false;
    }
    private static bool Milliseconds(string s, out long n) =>
        long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out n)
        && n.ToString(CultureInfo.InvariantCulture) == s;
    private static string? Text(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;
    private static long? Number(JsonNode? node, string key) =>
        node is JsonObject obj && obj[key] is JsonValue v && v.TryGetValue<long>(out var value) ? value : null;
    private static long Nonnegative(JsonNode? obj, string key) => Math.Max(0, Number(obj, key) ?? 0);
    private sealed class ByteComparer : IComparer<byte[]>
    {
        public static ByteComparer Instance { get; } = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
