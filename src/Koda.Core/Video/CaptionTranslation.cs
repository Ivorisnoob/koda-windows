using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Koda.Core.Video;

/// <summary>A line of captions and when it is up, in seconds of the video.</summary>
public sealed record CaptionCue(double Start, double End, string Text)
{
    /// <summary>The cues of a WebVTT or SubRip file, in order.</summary>
    public static CaptionCue[] Read(string file)
    {
        var cues = new List<CaptionCue>();
        var lines = file.Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Split("-->") is not [var from, var to]) continue;
            if (Seconds(from.Trim().Split(' ')[^1]) is not { } start || Seconds(to.Trim().Split(' ')[0]) is not { } end) continue;
            var text = new List<string>();
            for (i++; i < lines.Length && lines[i].Trim().Length > 0; i++)
            {
                // Markup goes first: an escaped "&lt;i&gt;" is text.
                var line = WebUtility.HtmlDecode(Regex.Replace(lines[i], "<[^>]*>", "")).Trim();
                if (line.Length > 0) text.Add(line);
            }

            if (end > start && text.Count > 0) cues.Add(new(start, end, string.Join('\n', text)));
        }

        return [.. cues.OrderBy(cue => cue.Start)];
    }

    private static double? Seconds(string text)
    {
        var total = 0d;
        var parts = text.Replace(',', '.').Split(':');
        if (parts.Length is < 2 or > 3) return null;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return null;
            total = total * 60 + value;
        }

        return total;
    }

    /// <summary>Each cue gone by the time the next begins: auto-generated lines stay up while the
    /// next is already being said. Two that begin together, such as two people at once, become one.</summary>
    internal static CaptionCue[] OneAtATime(IEnumerable<CaptionCue> cues)
    {
        var ordered = new List<CaptionCue>();
        foreach (var cue in cues.OrderBy(cue => cue.Start))
        {
            if (ordered.Count > 0 && ordered[^1] is var last && last.Start == cue.Start)
                ordered[^1] = new(cue.Start, Math.Max(last.End, cue.End), last.Text + "\n" + cue.Text);
            else ordered.Add(cue);
        }

        return [.. ordered.Select((cue, i) => i + 1 < ordered.Count ? cue with { End = Math.Min(cue.End, ordered[i + 1].Start) } : cue)];
    }
}

/// <summary>
/// How a caption track is translated a stretch at a time. YouTube translates text, not timings, and
/// auto-generated captions cut sentences wherever the line was full. So the cues are read back into
/// sentences, sent as passages of a few sentences (about a minute of speech), and each translated
/// sentence is laid over the cues it came from, in proportion to how much of the original each held.
/// Ported from KodaCore's CaptionTranslation.swift.
/// </summary>
internal sealed class CaptionTranslationPlan
{
    private sealed class Passage(CaptionCue[][] sentences)
    {
        public readonly CaptionCue[][] Sentences = sentences;
        public CaptionCue[]? Translated;
        public double Start => Sentences[0][0].Start;
        public double End => Sentences[^1][^1].End;
        public string Text => string.Join('\n', Sentences.Select(sentence => string.Join(' ', sentence.Select(cue => cue.Text))));
    }

    /// <summary>About a minute of speech, and well inside what one request takes.</summary>
    internal const int PassageLength = 900;
    /// <summary>Unpunctuated speech is cut into stretches of about this length.</summary>
    private const int SentenceLength = 220;
    /// <summary>A silence this long ends a sentence, whatever its punctuation says.</summary>
    private const double Silence = 2.5;

    private readonly List<Passage> _passages = [];

    public CaptionTranslationPlan(IEnumerable<CaptionCue> cues)
    {
        var spoken = CaptionCue.OneAtATime(cues)
            .Select(cue => cue with { Text = string.Join(' ', cue.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) })
            // A cue of notes or dashes has nothing to translate.
            .Where(cue => cue.Text.Any(char.IsLetterOrDigit)).ToArray();
        var gathered = new List<CaptionCue[]>();
        var length = 0;
        foreach (var sentence in Sentences(spoken))
        {
            var size = sentence.Sum(cue => cue.Text.Length + 1);
            if (gathered.Count > 0 && length + size > PassageLength)
            {
                _passages.Add(new([.. gathered]));
                gathered.Clear();
                length = 0;
            }

            gathered.Add(sentence);
            length += size;
        }

        if (gathered.Count > 0) _passages.Add(new([.. gathered]));
    }

    public bool IsEmpty => _passages.Count == 0;
    public bool IsComplete => _passages.All(passage => passage.Translated is not null);
    /// <summary>Every cue translated so far, in order.</summary>
    public CaptionCue[] Cues => [.. _passages.SelectMany(passage => passage.Translated ?? [])];

    /// <summary>The passage someone at <paramref name="time"/> needs next: the one being said, or the
    /// first to begin within <paramref name="ahead"/> seconds. Null when those are done.</summary>
    public int? NextPassage(double time, double ahead) =>
        _passages.FindIndex(p => p.Translated is null && p.End > time && p.Start <= time + ahead) is var at and >= 0 ? at : null;

    /// <summary>The next passage still to translate after this one, however far off.</summary>
    public int? PassageAfter(int passage) => _passages.FindIndex(passage + 1, p => p.Translated is null) is var at and >= 0 ? at : null;

    /// <summary>Leaves a passage in its own words: YouTube won't translate this one.</summary>
    public void KeepOriginal(int passage) => _passages[passage].Translated = [.. _passages[passage].Sentences.SelectMany(cues => cues)];

    /// <summary>What to have translated for a passage: one sentence on each line.</summary>
    public string TextOf(int passage) => _passages[passage].Text;

    /// <summary>Lays a passage's translation over its cues; <paramref name="language"/> is what it is in.</summary>
    public void Fill(int passage, string translation, string language)
    {
        var sentences = _passages[passage].Sentences;
        var lines = translation.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Speech without punctuation comes back as one paragraph. The passage is then the unit,
        // which bounds how far a line can drift.
        _passages[passage].Translated = lines.Length == sentences.Length
            ? [.. sentences.Zip(lines).SelectMany(pair => Lay(pair.Second, pair.First, language))]
            : Lay(string.Join(' ', lines), [.. sentences.SelectMany(cues => cues)], language);
    }

    private static List<CaptionCue[]> Sentences(CaptionCue[] cues)
    {
        var sentences = new List<CaptionCue[]>();
        var sentence = new List<CaptionCue>();
        var length = 0;
        for (var i = 0; i < cues.Length; i++)
        {
            sentence.Add(cues[i]);
            length += cues[i].Text.Length + 1;
            var pause = i + 1 < cues.Length ? cues[i + 1].Start - cues[i].End : double.PositiveInfinity;
            if (!EndsSentence(cues[i].Text) && length < SentenceLength && pause < Silence) continue;
            sentences.Add([.. sentence]);
            sentence.Clear();
            length = 0;
        }

        return sentences;
    }

    private static bool EndsSentence(string text) =>
        text.TrimEnd('"', '\'', '”', '’', '»', ')', ']', '」', '』') is { Length: > 0 } said && ".!?…。！？।؟۔".Contains(said[^1]);

    /// <summary><paramref name="text"/> split over <paramref name="cues"/> by how much of the original
    /// each held. With fewer words than cues it stays up whole for all of them rather than leaving
    /// the last ones blank.</summary>
    internal static CaptionCue[] Lay(string text, CaptionCue[] cues, string language)
    {
        if (cues.Length == 0 || string.IsNullOrWhiteSpace(text)) return [];
        // Languages written without spaces are cut between characters instead.
        var unspaced = CaptionLanguage.Base(language) is "zh" or "ja" or "th" or "lo" or "km" or "my";
        var words = unspaced ? Characters(text) : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < cues.Length) return [new(cues[0].Start, cues[^1].End, text)];
        var total = Math.Max(1, cues.Sum(cue => cue.Text.Length));
        var (said, from) = (0, 0);
        var laid = new List<CaptionCue>();
        for (var i = 0; i < cues.Length; i++)
        {
            said += cues[i].Text.Length;
            var left = cues.Length - 1 - i;
            var to = left == 0 ? words.Length : Math.Min(Math.Max(words.Length * said / total, from + 1), words.Length - left);
            var part = string.Join(unspaced ? "" : " ", words[from..to]).Trim();
            from = to;
            if (part.Length > 0) laid.Add(cues[i] with { Text = part });
        }

        return [.. laid];
    }

    /// <summary>Each character with the punctuation after it, so no line opens with a full stop.</summary>
    private static string[] Characters(string text)
    {
        var characters = new List<string>();
        var every = StringInfo.GetTextElementEnumerator(text);
        while (every.MoveNext())
        {
            var one = every.GetTextElement();
            if (characters.Count > 0 && (char.IsWhiteSpace(one, 0) || char.IsPunctuation(one, 0))) characters[^1] += one;
            else characters.Add(one);
        }

        return [.. characters];
    }
}

/// <summary>
/// YouTube's machine translation of captions, by the service behind "Translate to…" under a
/// comment, which takes any text from anyone: the original track is fetched and its sentences are
/// sent through it. (The player's own way, <c>tlang</c> on the caption address, has answered with
/// "too many requests" since 2025.) Ported from KodaCore's CaptionTranslator.swift.
/// </summary>
internal static class CaptionTranslator
{
    /// <summary>A minute: one passage in hand while the one before is being said.</summary>
    internal const double LookAhead = 60;
    private const int MaxFailures = 3;

    /// <summary>Translates passage by passage, just ahead of the listener: most of a video that is
    /// opened is never watched, and a long talk is more than a hundred passages.</summary>
    internal static async Task FollowAsync(CaptionTranslationPlan plan, string language, Func<double> position, Action<CaptionCue[]> deliver,
        Func<string, Task<string>> translate, CancellationToken cancellation, Func<TimeSpan, Task>? pause = null)
    {
        pause ??= wait => Task.Delay(wait, cancellation);
        if (plan.IsEmpty) throw MusicException.BadResponse(200);
        var failures = 0;
        var hasStarted = false;
        while (!plan.IsComplete)
        {
            cancellation.ThrowIfCancellationRequested();
            if (plan.NextPassage(position(), LookAhead) is not { } passage)
            {
                // Nothing is said for the next minute: an answer too, not work still going on.
                if (!hasStarted) deliver([]);
                hasStarted = true;
                await pause(TimeSpan.FromMilliseconds(500));
                continue;
            }

            try
            {
                plan.Fill(passage, await translate(plan.TextOf(passage)), language);
                failures = 0;
                hasStarted = true;
                deliver(plan.Cues);
            }
            catch (MusicException error)
            {
                failures++;
                // One passage YouTube refuses isn't the end of the video. If the one after it goes
                // through, the first stays as it was said.
                if (hasStarted && failures >= MaxFailures && error.Kind != MusicException.Reason.RateLimited && plan.PassageAfter(passage) is { } after)
                {
                    try
                    {
                        var next = await translate(plan.TextOf(after));
                        plan.KeepOriginal(passage);
                        plan.Fill(after, next, language);
                        failures = 0;
                        deliver(plan.Cues);
                        continue;
                    }
                    catch (MusicException) { }
                }

                // A dropped connection isn't the end while the words being said are still covered.
                if (failures >= MaxFailures && (!hasStarted || plan.NextPassage(position(), 0) is not null)) throw;
                await pause(TimeSpan.FromMilliseconds(Math.Min(1500 * failures, 10_000)));
            }
        }
    }

    /// <summary>The action YouTube's web client sends to translate a comment: type 22, blank ids
    /// (there is no comment), and the text and language in field 31.</summary>
    internal static string Action(string text, string language)
    {
        var translation = Field(3, Field(1, Field(1, text))).Concat(Field(2, " ")).Concat(Field(4, language)).ToArray();
        byte[] action = [.. Number(1, 22), .. Field(3, " "), .. Field(5, " "), .. Number(2, 2), .. Field(23, " "), .. Field(31, translation)];
        return Uri.EscapeDataString(Convert.ToBase64String(action));
    }

    private static byte[] Number(int field, ulong value) => [.. Varint((ulong)field << 3), .. Varint(value)];
    private static byte[] Field(int field, string value) => Field(field, Encoding.UTF8.GetBytes(value));
    private static byte[] Field(int field, byte[] value) => [.. Varint(((ulong)field << 3) | 2), .. Varint((ulong)value.Length), .. value];

    private static IEnumerable<byte> Varint(ulong value)
    {
        for (; value > 127; value >>= 7) yield return (byte)((value & 127) | 128);
        yield return (byte)value;
    }

    /// <summary>The translation comes back as the content of a comment.</summary>
    internal static string? TranslatedText(Json root) => root["frameworkUpdates"].First("translatedContent")["content"].String is { Length: > 0 } text ? text : null;

    /// <summary>Letters, marks, digits, punctuation and spaces; line breaks are kept. The service
    /// refuses emoji and some symbols.</summary>
    internal static string WithoutSymbols(string text) => Regex.Replace(text, @"[^\p{L}\p{M}\p{N}\p{P}\p{Z}\n]", "");
}

/// <summary>A language captions can be translated into; <paramref name="Id"/> is YouTube's code for it.</summary>
public sealed record CaptionLanguage(string Id, string Name)
{
    /// <summary>What YouTube's own Auto-translate menu and its translation of comments both take.</summary>
    private static readonly string[] Codes = ("af ak sq am ar hy as ay az bn eu be bho bs bg my ca ceb zh-Hans zh-Hant co hr cs da dv nl en eo et ee "
        + "fil fi fr gl lg ka de el gn gu ht ha haw iw hi hmn hu is ig id ga it ja jv kn kk km rw ko kri ku ky "
        + "lo la lv ln lt lb mk mg ms ml mt mi mr mn ne nso no ny or om ps fa pl pt pa qu ro ru sm sa gd sr "
        + "sn sd si sk sl so st es su sw sv tg ta tt te th ti ts tr tk uk ur ug uz vi cy fy xh yi yo zu").Split(' ');

    private static CaptionLanguage Of(string code)
    {
        try
        {
            // YouTube spells Hebrew the old way.
            var name = CultureInfo.GetCultureInfo(code == "iw" ? "he" : code).DisplayName;
            return new(code, name.Length == 0 ? code : char.ToUpper(name[0], CultureInfo.CurrentCulture) + name[1..]);
        }
        catch (CultureNotFoundException) { return new(code, code); }
    }

    /// <summary>The menu: the language last translated into and the PC's own first, then the rest by
    /// name. The language the captions are already in is left out.</summary>
    public static (CaptionLanguage[] Suggested, CaptionLanguage[] Others) Menu(string? source, string? lastUsed, IEnumerable<string> own)
    {
        var offered = Codes.Where(code => source is null || !IsSame(code, source)).ToArray();
        var suggested = new List<string>();
        foreach (var wanted in own.Prepend(lastUsed ?? "").Where(code => code.Length > 0))
            if (offered.FirstOrDefault(code => IsSame(code, wanted)) is { } known && !suggested.Contains(known)) suggested.Add(known);
        return ([.. suggested.Select(Of)], [.. offered.Except(suggested).Select(Of).OrderBy(language => language.Name, StringComparer.CurrentCulture)]);
    }

    /// <summary>"en-GB" is English; simplified and traditional Chinese are two languages.</summary>
    internal static bool IsSame(string a, string b) => Base(a) == Base(b) && (Base(a) != "zh" || IsTraditional(a) == IsTraditional(b));

    /// <summary>The language alone. Windows says Bokmål or Nynorsk where YouTube says Norwegian, and
    /// "he" where it says "iw".</summary>
    internal static string Base(string code) => Parts(code)[0] switch { "nb" or "nn" => "no", "he" => "iw", "tl" => "fil", var language => language };

    private static bool IsTraditional(string code) => Parts(code) is var parts && !parts.Contains("hans") && parts.Any(part => part is "hant" or "tw" or "hk" or "mo");
    private static string[] Parts(string code) => code.ToLowerInvariant().Split('-', '_');
}

public static class CaptionTracks
{
    /// <summary>The track a translation starts from: the one on screen, else the author's captions in
    /// the language spoken (the one YouTube transcribed), else that transcript, else whatever there is.</summary>
    public static VideoCaptionTrack? TranslationSource(IReadOnlyList<VideoCaptionTrack> tracks, VideoCaptionTrack? shown)
    {
        var can = tracks.Where(track => track.IsTranslatable).ToArray();
        if (shown is { IsTranslatable: true } && can.Contains(shown)) return shown;
        if (can.FirstOrDefault(track => track.IsAutomatic) is not { } transcript) return can.FirstOrDefault();
        return can.FirstOrDefault(track => !track.IsAutomatic && CaptionLanguage.IsSame(track.Language, transcript.Language)) ?? transcript;
    }
}
