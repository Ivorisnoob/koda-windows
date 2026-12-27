using Koda.Core.Video;
using Xunit;

namespace Koda.Core.Tests;

public class CaptionTranslationTests
{
    private static CaptionCue Cue(double start, double end, string text) => new(start, end, text);
    private static VideoCaptionTrack Track(string language, string name, bool auto = false, bool can = true) =>
        new(language, name, auto, new Uri($"https://www.youtube.com/api/timedtext?v=a&lang={language}"), can);

    [Fact]
    public void Cues_are_read_from_subrip_and_webvtt()
    {
        const string subRip = "1\r\n00:00:01,500 --> 00:00:04,000\r\nTom &amp; <i>Ann</i>\r\nsaid &lt;hi&gt;\r\n\r\n2\r\n01:00:00,000 --> 01:00:02,250\r\nLater\r\n\r\n3\r\n01:00:03,000 --> 01:00:04,000\r\n\r\n";
        Assert.Equal([Cue(1.5, 4, "Tom & Ann\nsaid <hi>"), Cue(3600, 3602.25, "Later")], CaptionCue.Read(subRip));
        Assert.Equal([Cue(61, 62.5, "Hello")], CaptionCue.Read("WEBVTT\n\n01:01.000 --> 01:02.500 align:start position:0%\n<00:01.2><c>Hello</c>\n"));
        Assert.Empty(CaptionCue.Read("<html>Sorry</html>"));
    }

    [Fact]
    public void One_line_at_a_time()
    {
        Assert.Equal([Cue(0, 2, "first"), Cue(2, 7, "second")], CaptionCue.OneAtATime([Cue(0, 5, "first"), Cue(2, 7, "second")]));
        Assert.Equal([Cue(0, 3, "- Hi\n- Hello"), Cue(4, 5, "Bye")], CaptionCue.OneAtATime([Cue(0, 2, "- Hi"), Cue(0, 3, "- Hello"), Cue(4, 5, "Bye")]));
    }

    [Fact]
    public void Translation_starts_from_what_shows_then_the_speakers_language()
    {
        var (french, english, transcript) = (Track("fr", "French"), Track("en-GB", "English (UK)"), Track("en", "English", auto: true));
        Assert.Equal(french, CaptionTracks.TranslationSource([french, transcript, english], french));
        Assert.Equal(english, CaptionTracks.TranslationSource([french, transcript, english], null));
        Assert.Equal(transcript, CaptionTracks.TranslationSource([french, transcript], null));
        Assert.Null(CaptionTracks.TranslationSource([Track("fr", "French", can: false)], null));
    }

    [Fact]
    public void A_sentence_cut_across_cues_is_translated_whole()
    {
        var plan = new CaptionTranslationPlan([Cue(0, 2, "so today we are"), Cue(2, 4, "going to\nthe zoo."), Cue(4, 6, "Come along!")]);
        Assert.Equal("so today we are going to the zoo.\nCome along!", plan.TextOf(0));
        plan.Fill(0, "alors aujourd'hui nous allons au zoo.\nVenez !", "fr");
        Assert.Equal([Cue(0, 2, "alors aujourd'hui"), Cue(2, 4, "nous allons au zoo."), Cue(4, 6, "Venez !")], plan.Cues);
        Assert.True(plan.IsComplete);
    }

    [Fact]
    public void An_answer_of_another_shape_is_spread_over_the_passage()
    {
        var plan = new CaptionTranslationPlan([Cue(0, 1, "One two."), Cue(1, 2, "Three four.")]);
        plan.Fill(0, "Un deux, trois quatre.", "fr");
        Assert.Equal(["Un", "deux, trois quatre."], plan.Cues.Select(cue => cue.Text));
        Assert.Equal([Cue(0, 3, "De nada")], CaptionTranslationPlan.Lay("De nada", [Cue(0, 1, "you"), Cue(1, 2, "are"), Cue(2, 3, "welcome")], "es"));
        // Without spaces it is cut between characters, and no line opens with a comma.
        var laid = CaptionTranslationPlan.Lay("こんにちは、私の友達。", [Cue(0, 1, "hello"), Cue(1, 2, "my friend")], "ja");
        Assert.Equal(2, laid.Length);
        Assert.Equal("こんにちは、私の友達。", string.Concat(laid.Select(cue => cue.Text)));
        Assert.False(char.IsPunctuation(laid[1].Text[0]));
    }

    [Fact]
    public void Only_passages_near_playback_are_asked_for()
    {
        var line = string.Concat(Enumerable.Repeat("word ", 39)) + "end.";
        var plan = new CaptionTranslationPlan(Enumerable.Range(0, 40).Select(i => Cue(i * 10, (i + 1) * 10, line)));
        Assert.Equal(0, plan.NextPassage(0, 0));
        plan.Fill(0, line, "fr");
        Assert.Null(plan.NextPassage(0, 0));
        Assert.Equal(1, plan.NextPassage(0, 60));
        // A seek asks for where it landed, not for what was skipped.
        Assert.True(plan.NextPassage(300, 0) > 1);
        Assert.Null(plan.NextPassage(500, 60));
        Assert.True(new CaptionTranslationPlan([Cue(0, 1, "♪")]).IsEmpty);
    }

    private static readonly CaptionCue[] ThreeStretches =
        [Cue(0, 5, "One."), Cue(200, 260, string.Concat(Enumerable.Repeat("word ", 190)) + "two."), Cue(400, 405, "Three.")];

    private static async Task<(List<CaptionCue[]> Delivered, double Time, Exception? Error)> Follow(Func<string, string> translate, double step)
    {
        var (time, delivered) = (0d, new List<CaptionCue[]>());
        var error = await Record.ExceptionAsync(() => CaptionTranslator.FollowAsync(new CaptionTranslationPlan(ThreeStretches), "fr", () => time, delivered.Add,
            text => Task.FromResult(translate(text)), default, _ => { time += step; return Task.CompletedTask; }));
        return (delivered, time, error);
    }

    [Fact]
    public async Task Translation_follows_playback()
    {
        var (delivered, _, error) = await Follow(text => text.ToUpperInvariant(), 100);
        Assert.Null(error);
        Assert.Equal([1, 2, 3], delivered.Select(cues => cues.Length));
    }

    [Fact]
    public async Task Dropped_answers_end_it_only_once_nothing_is_left_to_show()
    {
        var (delivered, time, error) = await Follow(text => text == "One." ? "Un." : throw MusicException.Network(), 15);
        Assert.IsType<MusicException>(error);
        Assert.Single(delivered);
        Assert.True(time >= 200);
        (delivered, time, error) = await Follow(_ => throw MusicException.RateLimited(), 1);
        Assert.Equal(MusicException.Reason.RateLimited, Assert.IsType<MusicException>(error).Kind);
        Assert.Equal(2, time);
        Assert.Empty(delivered);
    }

    [Fact]
    public async Task A_stretch_youtube_refuses_stays_in_its_own_words()
    {
        var (delivered, _, error) = await Follow(text => text.Length < 100 ? text.ToUpperInvariant() : throw MusicException.BadResponse(400), 15);
        Assert.Null(error);
        Assert.Equal(["ONE.", ThreeStretches[1].Text, "THREE."], delivered[^1].Select(cue => cue.Text));
    }

    /// <summary>What YouTube's own web client sends for the same text and language (youtubei.js 18.3), as iKoda checks.</summary>
    [Fact]
    public void The_action_matches_youtubes_own_encoding() =>
        Assert.Equal("CBYaASAqASAQAroBASD6ASYaHQobChlIZWxsbyB0aGVyZS4KSG93IGFyZSB5b3U%2FEgEgIgJoaQ%3D%3D", CaptionTranslator.Action("Hello there.\nHow are you?", "hi"));

    [Fact]
    public void The_translation_is_read_from_the_comment_it_comes_back_as()
    {
        const string answer = """{"frameworkUpdates":{"entityBatchUpdate":{"mutations":[{"payload":{"commentEntityPayload":{"translatedContent":{"content":"Bonjour.\nÇa va ?"}}}}]}}}""";
        Assert.Equal("Bonjour.\nÇa va ?", CaptionTranslator.TranslatedText(Json.Parse(answer)));
        Assert.Null(CaptionTranslator.TranslatedText(Json.Parse("""{"actionResult":{"status":"STATUS_FAILED"}}""")));
        Assert.Equal("नमस्ते!  yes\nno", CaptionTranslator.WithoutSymbols("नमस्ते! 🎉 yes\nno"));
    }

    [Fact]
    public void The_menu_leads_with_the_likely_languages()
    {
        var (suggested, others) = CaptionLanguage.Menu("en-GB", "hi", ["en-IN", "zh-TW", "nb-NO"]);
        Assert.Equal(["hi", "zh-Hant", "no"], suggested.Select(language => language.Id));
        Assert.DoesNotContain(others, language => language.Id is "en" or "hi");
        Assert.Contains(others, language => language.Id == "zh-Hans");
    }
}
