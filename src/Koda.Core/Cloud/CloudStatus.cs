using System.Globalization;
using System.Text.Json.Nodes;

namespace Koda.Core.Cloud;

/// <summary>One device of the account, as the shared client's <c>account.info</c> lists it. Every
/// place that shows or uses devices reads them here, so the settings page, Send to Device and the
/// player bar can never disagree about which devices there are.</summary>
public sealed record CloudDevice(string Id, string Name, string Platform, DateTimeOffset? Added, bool IsThisDevice)
{
    /// <summary>The account's active devices. Removed devices stay in the chain with
    /// <c>active: false</c>; they are left out.</summary>
    public static CloudDevice[] Read(JsonObject? info)
    {
        if (info?["devices"] is not JsonArray rows) return [];
        var me = Text(info, "device_id");
        var devices = new List<CloudDevice>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (Text(row, "device_id") is not { } id || row["active"]?.GetValue<bool>() == false) continue;
            var added = Number(row, "added_ms") is > 0 and <= 253402300799999L and var ms
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
            devices.Add(new(id, Text(row, "name") ?? "", Text(row, "platform") ?? "", added,
                row["this_device"]?.GetValue<bool>() == true || id == me));
        }
        return [.. devices];
    }

    /// <summary>What the device is, in words: Koda for Android's names for each platform.</summary>
    public string Kind => Platform switch
    {
        "ios" => "iPhone",
        "macos" => "Mac",
        "android" => "Android phone",
        "windows" => "Windows PC",
        _ => "Another device",
    };

    /// <summary>Its own name, or what it is when it was never named.</summary>
    public string Label => Name.Length > 0 ? Name : Kind;

    /// <summary>The app it runs, for the line under its name.</summary>
    public string App => Platform switch
    {
        "ios" => "Koda for iPhone",
        "macos" => "Koda for Mac",
        "android" => "Koda for Android",
        "windows" => "Koda for Windows",
        _ => "Koda",
    };

    /// <summary>A device unseen for 90 days is offered for removal, as on the other apps. The clock
    /// starts when it was added if the server never saw it.</summary>
    public bool IsStale(DateTimeOffset? lastSeen, DateTimeOffset now) =>
        !IsThisDevice && (lastSeen ?? Added) is { } since && now - since > TimeSpan.FromDays(90);

    private static string? Text(JsonObject j, string key) =>
        j[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static long? Number(JsonObject j, string key) =>
        j[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
}

/// <summary>The account's plan and what it uses, from the shared client's <c>usage.read</c>.</summary>
public sealed record CloudPlan(string Name, long SyncBytes, long SyncLimit, int Devices, int DeviceLimit,
    int RestoreDays, bool ReadOnly, IReadOnlyDictionary<string, DateTimeOffset> LastSeen)
{
    public static CloudPlan Read(JsonObject usage)
    {
        var limits = usage["limits"] as JsonObject ?? new JsonObject();
        var used = usage["usage"] as JsonObject ?? new JsonObject();
        var seen = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var row in (usage["devices_seen"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (row["device_id"] is JsonValue id && id.TryGetValue<string>(out var device)
                && Long(row, "last_seen_ms") is > 0 and <= 253402300799999L and var ms)
                seen[device] = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }
        var name = usage["plan"] is JsonValue p && p.TryGetValue<string>(out var plan) && plan.Length > 0 ? plan : "Free";
        return new(char.ToUpper(name[0], CultureInfo.InvariantCulture) + name[1..],
            Long(used, "sync_bytes") ?? 0, Long(limits, "sync_bytes") ?? 0,
            (int)(Long(used, "devices") ?? 0), (int)(Long(limits, "devices") ?? 0),
            (int)(Long(limits, "restore_days") ?? 0), usage["read_only"]?.GetValue<bool>() == true, seen);
    }

    /// <summary>How full storage is, 0 to 1; 0 when the server sets no limit.</summary>
    public double StorageFraction => SyncLimit > 0 ? Math.Clamp((double)SyncBytes / SyncLimit, 0, 1) : 0;

    public bool IsFull => SyncLimit > 0 && SyncBytes >= SyncLimit;

    /// <summary>Whether the plan has room for one more device. The device list can be a sync
    /// behind the server's count, so the smaller of the two decides, as on Android.</summary>
    public bool HasRoomForDevice(int listed) => DeviceLimit <= 0 || Math.Min(Devices, listed) < DeviceLimit;

    /// <summary>Bytes in binary units, as the server's limits are set (50 MB = 50 × 2^20 bytes).</summary>
    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = Math.Max(0d, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        var whole = unit == 0 || value >= 100 || value % 1 < 0.05;
        return value.ToString(whole ? "0" : "0.0", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    private static long? Long(JsonObject j, string key) =>
        j[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
}

/// <summary>When to sync, as Koda for Android paces it: every five minutes, half a minute after
/// the library changes here (so a run of changes goes as one), and at once when the server says
/// another device wrote something. After a failure it waits, half a minute at first and twice as
/// long each time up to the five minutes, so a PC that can't reach the server doesn't try on
/// every turn.</summary>
public sealed class CloudSyncPace
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan AfterChange = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(30);

    private DateTimeOffset? _synced;
    private DateTimeOffset? _changed;
    private DateTimeOffset? _hinted;
    private DateTimeOffset? _retryAt;
    private int _failures;

    public DateTimeOffset? LastSynced => _synced;

    public void Changed(DateTimeOffset now) => _changed ??= now;
    public void Hinted(DateTimeOffset now) => _hinted ??= now;

    public void Synced(DateTimeOffset now, DateTimeOffset started)
    {
        _synced = now;
        // A change or a hint that came while the sync ran may have missed it, so it stands.
        if (_hinted is { } hinted && hinted <= started) _hinted = null;
        if (_changed is { } changed && changed <= started) _changed = null;
        _failures = 0;
        _retryAt = null;
    }

    /// <summary>A sync failed: what it was for still stands, and is tried again after the wait.</summary>
    public void Failed(DateTimeOffset now)
    {
        _failures = Math.Min(_failures + 1, 8);
        var wait = TimeSpan.FromTicks(Math.Min(FirstRetry.Ticks << (_failures - 1), Interval.Ticks));
        _retryAt = now + wait;
    }

    public bool Due(DateTimeOffset now) =>
        (_retryAt is not { } retry || now >= retry)
        && (_hinted is not null || _synced is not { } synced || now - synced >= Interval
            || _changed is { } changed && now - changed >= AfterChange);
}

/// <summary>Checks recovery words against the list the shared client uses, as they're typed.</summary>
public sealed class CloudWordList(IEnumerable<string> words)
{
    private readonly string[] _words = [.. words.Select(w => w.Trim().ToLowerInvariant()).Where(w => w.Length > 0)];
    private readonly HashSet<string> _known = new(words.Select(w => w.Trim().ToLowerInvariant()), StringComparer.Ordinal);

    public int Count => _words.Length;

    /// <summary>The list's word that <paramref name="typed"/> names: itself, or the one word it's
    /// the start of. The list's words are told apart by their first four letters.</summary>
    public string? Match(string typed)
    {
        var word = typed.Trim().ToLowerInvariant();
        if (word.Length == 0) return null;
        if (_known.Contains(word)) return word;
        if (word.Length < 3) return null;
        string? found = null;
        foreach (var candidate in _words)
        {
            if (!candidate.StartsWith(word, StringComparison.Ordinal)) continue;
            if (found is not null) return null;
            found = candidate;
        }
        return found;
    }

    /// <summary>Words pasted together, split however they were written down: spaces, new lines,
    /// commas, or numbered ("1. apple 2. banana").</summary>
    public static string[] Split(string text) =>
        [.. text.Split([' ', '\n', '\r', '\t', ',', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.TrimEnd('.', ')').Trim())
            .Where(w => w.Length > 0 && !w.All(char.IsAsciiDigit))];
}
