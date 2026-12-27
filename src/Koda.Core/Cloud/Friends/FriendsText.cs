using System.Globalization;
using System.Text;

namespace Koda.Core.Cloud;

/// <summary>The small rules friends' words follow, as the client and server count them, and what is said when something is refused.</summary>
internal static class FriendsText
{
    // What each may hold, in UTF-8 bytes.
    public const int NoteBytes = 200;
    public const int SendNoteBytes = 280;
    public const int BioBytes = 160;
    public const int NameBytes = 64;
    public const int ChatBytes = 500;
    public const int RoomTitleBytes = 64;
    public const int PlaylistNameBytes = 256;
    /// <summary>A picture on a card: a square JPEG.</summary>
    public const int PictureBytes = 24 * 1024;
    public const int PictureSide = 256;

    /// <summary>A username as it is kept, from what someone typed or pasted: no spaces around it, no leading @, lower case.</summary>
    public static string Username(string typed) => typed.Trim().TrimStart('@').ToLowerInvariant();

    /// <summary>"Maya" of "Maya Lindqvist"; a username or a single word as it is.</summary>
    public static string FirstName(string name) => name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;

    /// <summary><paramref name="text"/> cut to whole characters within <paramref name="bytes"/> UTF-8 bytes.</summary>
    public static string Clipped(string text, int bytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes) return text;
        var kept = new StringBuilder();
        var used = 0;
        var characters = StringInfo.GetTextElementEnumerator(text);
        while (characters.MoveNext())
        {
            var character = characters.GetTextElement();
            var size = Encoding.UTF8.GetByteCount(character);
            if (used + size > bytes) break;
            kept.Append(character);
            used += size;
        }
        return kept.ToString();
    }

    /// <summary>A safety code's digits in groups of five, as they are read aloud.</summary>
    public static string[] Groups(string digits) =>
        digits.Where(char.IsAsciiDigit).Chunk(5).Select(group => new string(group)).ToArray();

    /// <summary>
    /// Why an action was refused (<c>error</c> events), in words. <paramref name="code"/> is the
    /// client's or the server's; one this version doesn't know still says something true.
    /// </summary>
    public static string Problem(string code, string action, TimeSpan? retryAfter = null) => code switch
    {
        "bad_link" => "That isn't a Koda invite, or part of it is missing.",
        "other_server" => "That invite is for another Koda Cloud server. Both of you need an account on the same one.",
        "yourself" => action == "add_by_username" ? "That's your own username." : "That's your own invite.",
        "already_friends" => "You're already friends.",
        "unreadable" => "This request can't be read by this version of Koda.",
        "username_taken" => "That username is taken.",
        "in_room" => "Leave the room you're in first.",
        "not_hosting" => "Only the host can do that.",
        "not_allowed" => "Only the host controls this room.",
        "not_owner" => "Only the playlist's owner can do that.",
        "unavailable" => "Friends aren't available right now.",
        "not_found" or "gone" => action switch
        {
            "add_by_username" => "Nobody has that username.",
            "add_by_link" => "This invite has been used or has expired. Ask for a new one.",
            "room_answer" => "That room has ended.",
            _ => "It isn't there any more.",
        },
        "limit_reached" => action switch
        {
            "room_start" => "You already have as many rooms open as your plan allows.",
            "room_answer" or "room_invite" => "The room is full.",
            _ => "You've reached your plan's limit for this.",
        },
        "rate_limited" => retryAfter is { TotalMinutes: >= 1 } wait
            ? $"Too many tries. Try again in {Wait(wait)}."
            : "Too many tries. Wait a moment and try again.",
        "maintenance" => "The server is down for maintenance. Try again later.",
        _ => "That didn't work. Try again in a moment.",
    };

    private static string Wait(TimeSpan wait)
    {
        var (count, unit) = wait.TotalDays >= 1 ? (Math.Ceiling(wait.TotalDays), "day")
            : wait.TotalHours >= 1 ? (Math.Ceiling(wait.TotalHours), "hour")
            : (Math.Ceiling(wait.TotalMinutes), "minute");
        return count == 1 ? $"1 {unit}" : $"{count} {unit}s";
    }

    /// <summary>"just now", "5 minutes ago", "yesterday", "3 days ago"; nothing when it isn't known.</summary>
    public static string Ago(DateTimeOffset? then, DateTimeOffset now)
    {
        if (then is not { } when) return "";
        var past = now - when;
        if (past.TotalMinutes < 1) return "just now";
        if (past.TotalHours < 1) return Some((int)past.TotalMinutes, "minute");
        if (past.TotalHours < 24) return Some((int)past.TotalHours, "hour");
        var days = (now.LocalDateTime.Date - when.LocalDateTime.Date).Days;
        if (days <= 1) return "yesterday";
        if (days < 7) return Some(days, "day");
        if (days < 31) return Some(days / 7, "week");
        return days < 365 ? Some(days / 30, "month") : Some(days / 365, "year");

        static string Some(int count, string unit) => count == 1 ? $"1 {unit} ago" : $"{count} {unit}s ago";
    }

    private const string InviteStart = "koda-cloud://invite?";

    /// <summary>An invite link in what was pasted, on its own or inside a message.</summary>
    public static string? InviteLink(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(word => word.StartsWith(InviteStart, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The server an invite link names, for someone without an account to make one on it. Only
    /// what the link says: the client reads and checks the link itself.
    /// </summary>
    public static string? ServerOf(string link)
    {
        if (InviteLink(link) is not { } invite) return null;
        foreach (var part in invite[InviteStart.Length..].Split('&'))
        {
            if (!part.StartsWith("s=", StringComparison.Ordinal)) continue;
            var origin = Uri.UnescapeDataString(part[2..]);
            return Uri.TryCreate(origin, UriKind.Absolute, out var url) && url is { Host.Length: > 0, Scheme: "https" or "http" } ? origin : null;
        }
        return null;
    }

    /// <summary>What to paste in a chat with a friend.</summary>
    public static string InviteMessage(string link) =>
        $"Let's be friends on Koda: {link}\n\nIf the link doesn't open, copy this whole message and paste it in Koda, under Add a Friend.";

    public static string Songs(long count) => count == 1 ? "1 song" : $"{count:N0} songs";
}

/// <summary>
/// What this account plays most, for a blend: the songs of the last 90 days by how often each was
/// played (<c>blend_sample</c>), most first.
/// </summary>
internal static class BlendSample
{
    public const int Days = 90;
    public const int Limit = 150;

    /// <summary>Songs played as often as each other go by the one played last. <paramref name="isHidden"/>
    /// leaves out what the listener asked not to hear about.</summary>
    public static (Song Song, int Plays)[] Picks(IEnumerable<PlayEvent> plays, DateTimeOffset now, Func<Song, bool>? isHidden = null)
    {
        var since = now.AddDays(-Days);
        return plays.Where(play => play.Date > since && play.Date <= now)
            .GroupBy(play => play.Song.Id, StringComparer.Ordinal)
            .Select(same => (Last: same.MaxBy(play => play.Date)!, Plays: same.Count()))
            .Where(pick => isHidden?.Invoke(pick.Last.Song) != true)
            .OrderByDescending(pick => pick.Plays).ThenByDescending(pick => pick.Last.Date).ThenByDescending(pick => pick.Last.Song.Id, StringComparer.Ordinal)
            .Take(Limit)
            .Select(pick => (pick.Last.Song, pick.Plays))
            .ToArray();
    }
}
