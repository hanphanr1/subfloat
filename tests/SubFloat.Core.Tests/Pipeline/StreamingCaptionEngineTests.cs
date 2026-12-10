using System.Globalization;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingCaptionEngineTests
{
    private const int Frame = AudioFormat.CaptionFrameSize;
    private const int Chunk = FakeStreamingRecognizer.ChunkSamples;

    [Fact]
    public void First_partial_arrives_after_one_model_chunk_and_updates_every_chunk()
    {
        var recognizer = new FakeStreamingRecognizer("GOOD", "EVENING", "EVERY", "ONE");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 1_280);

        // Opening word surfaces immediately on chunk 1 (~320 ms TTFT); chunk 2 holds "evening" so Tail stays "Good"
        // (no duplicate partial); chunks 3 and 4 update every chunk with the trailing word held until stable.
        Assert.Equal(3, run.Partials.Count);
        Assert.Equal([320, 960, 1_280], run.PartialAudioMs);
        Assert.Equal(new PartialUpdatedEvent(1, string.Empty, "Good", "en"), run.Partials[0]);
        Assert.Equal(("Good evening", "every"), (run.Partials[^1].Committed, run.Partials[^1].Tail));
    }

    [Fact]
    public void Word_completion_hold_releases_stable_last_word_on_first_unchanged_chunk_and_flushes_on_end_audio()
    {
        var recognizer = new ScriptedRawRecognizer(
            "SURE ARTIFIC",
            "SURE ARTIFICIAL",
            "SURE ARTIFICIAL INTELLIGENCE",
            "SURE ARTIFICIAL INTELLIGENCE");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 320); // "Sure artific" -> only "Sure" shown
        Assert.Single(run.Partials);
        Assert.Equal("Sure", run.Partials[0].Tail);

        run.Play(milliseconds: 320); // "Sure artificial" -> still held, no half-word flicker
        Assert.Single(run.Partials);

        run.Play(milliseconds: 320); // "Sure artificial intelligence" -> "artificial" shown, "intelligence" held
        Assert.Equal(2, run.Partials.Count);
        Assert.Equal(("Sure", "artificial"), (run.Partials[1].Committed, run.Partials[1].Tail));

        run.Play(milliseconds: 320); // 1 unchanged chunk -> "intelligence" released immediately
        Assert.Equal(3, run.Partials.Count);
        Assert.Equal(("Sure", "artificial intelligence"), (run.Partials[2].Committed, run.Partials[2].Tail));

        // Single lone opening word surfaces immediately on chunk 1 and finalizes cleanly on EndAudio.
        var single = new ScriptedRawRecognizer("DONE");
        using var endRun = new EngineRun(single);
        endRun.Play(milliseconds: 320);
        Assert.Single(endRun.Partials);
        Assert.Equal("Done", endRun.Partials[0].Tail);
        endRun.Engine.EndAudio();
        Assert.Equal("Done.", Assert.Single(endRun.Finals).Text);
    }

    [Fact]
    public void Progressive_pronunciation_stream_holds_back_glued_stem_and_dangling_tail_from_committed_prefixes()
    {
        // Drives StreamingCaptionEngine end-to-end through the real-hardware "pronunciation" mistranslation sequence,
        // including the glued boundary suffix ("pronoun" + "ciation" -> tailAttached=true) and dangling function words
        // ("and also your"), proving no emitted CommittedPrefix ever cuts mid-word or ends with a dangling clause tail.
        var recognizer = new ScriptedRawRecognizer(
            "YOU",
            "YOU CAN",
            "YOU CAN PRACTICE",
            "YOU CAN PRACTICE YOUR",
            "YOU CAN PRACTICE YOUR LISTENING",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR PRONOUN",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR PRONOUN",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR PRONOUNCIATION",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR PRONUNCIATION SKILLS",
            "YOU CAN PRACTICE YOUR LISTENING SKILLS AND ALSO YOUR PRONUNCIATION SKILLS");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 14 * 320);
        run.Engine.EndAudio();

        string[] prefixes = run.Partials
            .Where(static p => p.CommittedPrefix is not null)
            .Select(static p => p.CommittedPrefix!)
            .ToArray();

        Assert.NotEmpty(prefixes);
        foreach (string prefix in prefixes)
        {
            Assert.DoesNotContain("pronoun ", prefix + " ", StringComparison.OrdinalIgnoreCase);
            Assert.False(prefix.EndsWith("your", StringComparison.OrdinalIgnoreCase), $"Dangling tail committed: '{prefix}'");
            Assert.False(prefix.EndsWith("also", StringComparison.OrdinalIgnoreCase), $"Dangling tail committed: '{prefix}'");
            Assert.False(prefix.EndsWith("and", StringComparison.OrdinalIgnoreCase), $"Dangling tail committed: '{prefix}'");
            Assert.True(PunctuationGuard.CountWords(prefix) >= 3, $"Short fragment committed: '{prefix}'");
        }

        string finalText = Assert.Single(run.Finals).Text;
        Assert.Contains("listening skills", finalText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("pronunciation skills", finalText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Attached_glued_stem_tail_holds_back_detached_stem_from_committed_prefix_under_local_cadence()
    {
        // Exercises the real TailAttached == true branch under production local cadence (8-word cadence, 4-word
        // subsequent dwell, 1.5 s interval): first "pronoun" enters Committed via a split hypothesis, then ASR merges
        // it into "pronounciation" so TailAttached == true at an eligible dwell commit boundary. The engine must pass
        // trailingWordComplete: false so the detached stem "pronoun" is held back and never sent to MT.
        var recognizer = new ScriptedRawRecognizer(
            "YOU CAN PRACTICE LISTENING",
            "YOU CAN PRACTICE LISTENING TODAY",
            "YOU CAN PRACTICE LISTENING TODAY ON",
            "YOU CAN PRACTICE LISTENING TODAY ON PRONOUN ALPHA BETA GAMMA",
            "YOU CAN PRACTICE LISTENING TODAY ON PRONOUNCIATION SKILLS TODAY",
            "YOU CAN PRACTICE LISTENING TODAY ON PRONOUNCIATION SKILLS TODAY");

        using var run = new EngineRun(
            recognizer,
            prefixWordCadenceUnits: SimultaneousPrefixPolicy.LocalWordCadenceUnits,
            prefixSubsequentDwellMinUnits: SimultaneousPrefixPolicy.LocalSubsequentDwellMinUnits);

        run.Play(milliseconds: 6 * 320);
        run.Engine.EndAudio();

        PartialUpdatedEvent[] attachedPartials = run.Partials.Where(static p => p.TailAttached).ToArray();
        Assert.NotEmpty(attachedPartials);
        // The attached-tail frame hits the 1.5 s dwell commit boundary (no earlier commit fired) and must emit a safe
        // prefix excluding both the detached stem "pronoun" and the dangling preposition "on".
        PartialUpdatedEvent attachedCommit = Assert.Single(attachedPartials, static p => p.CommittedPrefix is not null);
        Assert.Equal("You can practice listening today", attachedCommit.CommittedPrefix);
        Assert.DoesNotContain("pronoun ", attachedCommit.CommittedPrefix! + " ", StringComparison.OrdinalIgnoreCase);

        string[] prefixes = run.Partials
            .Where(static p => p.CommittedPrefix is not null)
            .Select(static p => p.CommittedPrefix!)
            .ToArray();
        Assert.NotEmpty(prefixes);
        Assert.All(prefixes, static p => Assert.DoesNotContain("pronoun ", p + " ", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Remote_opening_agreed_tail_extension_unblocks_dangling_committed_prefix_without_emitting_dangling_tail()
    {
        // Reproduces §1c Segment 5 ("Asking questions and making observations"): once displayCommitted holds
        // "Asking questions and" (3 raw words, trimmed to 2 clean words) and "making" has agreed across 2 chunks in
        // tail while followed by "observations", remote streaming commits the clean 4-word clause
        // "Asking questions and making" without waiting an extra 600-900 ms for "making" to leave UnstableTailMargin.
        var recognizer = new ScriptedRawRecognizer(
            "ASKING",
            "ASKING QUESTIONS",
            "ASKING QUESTIONS AND",
            "ASKING QUESTIONS AND MAKING",
            "ASKING QUESTIONS AND MAKING OBSERVATIONS",
            "ASKING QUESTIONS AND MAKING OBSERVATIONS TODAY");

        using var run = new EngineRun(
            recognizer,
            prefixCommitIntervalSamples: StreamingCaptionEngine.RemotePrefixCommitIntervalSamples,
            allowAgreedTailOnFirstCommit: true);

        run.Play(milliseconds: 5 * 320);

        PartialUpdatedEvent firstCommit = Assert.Single(run.Partials, static p => p.CommittedPrefix is not null);
        Assert.Equal("Asking questions and making", firstCommit.CommittedPrefix);
        Assert.Equal("Asking questions and", firstCommit.Committed);
    }

    [Fact]
    public void Remote_segment_seven_scaffolding_sequence_commits_negated_clause_without_dangling_article_or_half_word()
    {
        // Reproduces §1c Segment 7's exact Windows Zipformer token sequence for fleurs_tech_scaffolding.wav:
        //   chunk 1 (+0ms):    "SCAFF"
        //   chunk 2 (+320ms):  "SCAFFOLD"
        //   chunk 3 (+640ms):  "SCAFFOLDING"
        //   chunk 4 (+960ms):  "SCAFFOLDING IS NOT"
        //   chunk 5 (+1280ms): "SCAFFOLDING IS NOT A ME"   -> Committed="Scaffolding is not", Tail="a" (held="me")
        //   chunk 6 (+1600ms): "SCAFFOLDING IS NOT A METHOD OF"
        //   chunk 7 (+1920ms): "SCAFFOLDING IS NOT A METHOD OF LEAR"
        // Opening remote prefix must commit "Scaffolding is not" right on chunk 5 (+1280 ms, well under 1500 ms with
        // TTFT) rather than waiting until chunk 7 (+1920 ms), while never leaking the dangling article "a" or stem "me".
        var recognizer = new ScriptedRawRecognizer(
            "SCAFF",
            "SCAFFOLD",
            "SCAFFOLDING",
            "SCAFFOLDING IS NOT",
            "SCAFFOLDING IS NOT A ME",
            "SCAFFOLDING IS NOT A METHOD OF",
            "SCAFFOLDING IS NOT A METHOD OF LEAR");

        using var run = new EngineRun(
            recognizer,
            prefixCommitIntervalSamples: StreamingCaptionEngine.RemotePrefixCommitIntervalSamples,
            allowAgreedTailOnFirstCommit: true);

        run.Play(milliseconds: 5 * 320);

        PartialUpdatedEvent firstCommit = Assert.Single(run.Partials, static p => p.CommittedPrefix is not null);
        Assert.Equal("Scaffolding is not", firstCommit.CommittedPrefix);
        Assert.Equal("Scaffolding is not", firstCommit.Committed);
        Assert.DoesNotContain(" me", firstCommit.CommittedPrefix, StringComparison.OrdinalIgnoreCase);
        Assert.False(firstCommit.CommittedPrefix!.EndsWith(" a", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Acceptance 1: speech over a 60 s music bed with no pause is captioned continuously. The display updates at least
    /// every 400 ms of audio, nothing waits for a pause, and the stable prefix is committed for translation at least
    /// every two seconds (or six words).
    /// </summary>
    [Fact]
    public void Continuous_speech_over_a_music_bed_updates_every_chunk_and_commits_prefixes_every_two_seconds()
    {
        var recognizer = new FakeStreamingRecognizer(Words(400));
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 60_000);

        // First display update arrives immediately on chunk 1 (320 ms <= 400 ms); on chunk 2 of each new segment
        // (start of run and after each 24 s rollover), the second word is held without changing the lone displayed word
        // (so chunk 1 -> chunk 3 is 640 ms <= 700 ms); every subsequent chunk updates within 400 ms.
        Assert.True(run.DisplayAudioMs[0] <= 400, $"first display update arrived late at {run.DisplayAudioMs[0]} ms");
        var finalTimes = new HashSet<long>(run.Finals.Select(static f => (long)f.End.TotalMilliseconds));
        long last = run.DisplayAudioMs[0];
        bool segmentWordTwoHold = true;
        foreach (long at in run.DisplayAudioMs.Skip(1))
        {
            bool afterFinal = finalTimes.Contains(last);
            long budget = segmentWordTwoHold || afterFinal ? 700 : 400;
            Assert.True(at - last <= budget, $"no display update between {last} and {at} ms (budget {budget} ms)");
            segmentWordTwoHold = afterFinal;
            last = at;
        }

        Assert.True(60_000 - last <= 400);

        // No pause was ever heard: every final is a bounded rollover (continuation), none is a sentence end.
        Assert.All(run.Finals.Skip(1), static f => Assert.True(f.SegmentId < 0));
        Assert.All(run.Finals, static f => Assert.False(f.Text.EndsWith('.')));

        long lastTrigger = 0;
        foreach (long at in run.TranslationTriggerAudioMs)
        {
            Assert.True(at - lastTrigger <= 2_000, $"no prefix commit or final between {lastTrigger} and {at} ms");
            lastTrigger = at;
        }

        Assert.True(run.TranslationTriggerAudioMs.Count >= 25);
        foreach (PartialUpdatedEvent commit in run.Partials.Where(static p => p.CommittedPrefix is not null))
        {
            // The prefix holds stable words only: the growing tail is never sent for translation.
            Assert.StartsWith(commit.CommittedPrefix!, commit.Committed, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Acceptance 2 (P0-E 20/24 s rollover upgrade): 55 s of speech with no quiet chunk at all rolls over at the 24 s
    /// hard cap, the native session never holds more than twenty-four seconds, and the finals together are exactly the transcript.
    /// </summary>
    [Fact]
    public void Speech_without_any_gap_rolls_over_at_twenty_four_second_hard_cap_and_keeps_every_word_once()
    {
        string[] words = Words(250);
        var recognizer = new FakeStreamingRecognizer(words);
        using var run = new EngineRun(recognizer);

        // No native reset occurs before the 24 s hard cap when speech has no gaps (warm soft splits may publish bounded segments).
        run.Play(milliseconds: 23_000);
        Assert.Equal(0, recognizer.Resets);
        Assert.All(run.Partials.Where(static p => p.CommittedPrefix is not null),
            static p => Assert.True(p.CommittedPrefix!.Length <= StreamingCaptionEngine.MaxCommittedSegmentChars));

        run.Play(milliseconds: 32_000);
        run.Engine.EndAudio();

        Assert.True(run.Finals.Count >= 3);
        Assert.True(recognizer.Resets >= 2);
        Assert.All(run.Finals, static f => Assert.True(f.End - f.Start <= TimeSpan.FromMilliseconds(24_320), $"final of {f.End - f.Start}"));
        Assert.True(recognizer.MaxSessionSamples <= StreamingCaptionEngine.HardCapSamples);

        // 55 s holds 171 whole chunks plus flush remainder(s) at rollover and end-of-input; every emitted word appears once in order.
        string[] published = [.. run.Finals.SelectMany(static f => f.Text.TrimEnd('.').Split(' ')).Select(static w => w.ToLowerInvariant())];
        Assert.True(published.Length >= 171);
        Assert.Equal(words.Take(published.Length).Select(static w => w.ToLowerInvariant()), published);
        for (int i = 1; i < run.Finals.Count; i++)
        {
            Assert.Equal(run.Finals[i - 1].End, run.Finals[i].Start);
        }

        Assert.EndsWith(".", run.Finals[^1].Text, StringComparison.Ordinal);
    }

    // P0-E 20/24 s rollover upgrade: word-gap rollover waits until 20 s (no rollover at 10 s).
    [Fact]
    public void After_twenty_seconds_the_session_rolls_over_at_the_first_quiet_chunk_without_splitting_words()
    {
        // Quiet chunk at chunk 32 (10.56 s < 20 s: must NOT roll over) and at chunk 64 (20.80 s > 20 s: MUST roll over).
        string[] words = [.. Enumerable.Range(0, 120).Select(static i => i is 32 or 64 ? string.Empty : "W" + i.ToString(CultureInfo.InvariantCulture))];
        var recognizer = new FakeStreamingRecognizer(words);
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 320 * 35);
        Assert.Empty(run.Finals);
        Assert.Equal(0, recognizer.Resets);

        run.Play(milliseconds: 320 * 32);

        FinalizedEvent final = run.Finals[^1];
        Assert.Equal("w63", final.Text.Split(' ')[^1]);
        Assert.False(final.EndsSentence, "a rollover mid-speech continues the sentence");
        Assert.Equal(1, recognizer.Resets);
        Assert.True(run.Partials[^1].SegmentId < 0, "the speech continues under a continuation");
    }

    [Fact]
    public void Continuous_multi_sentence_speech_without_pauses_bounds_live_prefixes_without_resetting_native_stream()
    {
        // Feed 22.4 s (70 chunks, 0 pauses/silence) of multi-sentence speech (~420 chars) with a sentence punctuator.
        string[] sentences =
        [
            "RINSE THE FRESH CARROTS AND SLICE THE GINGER INTO THIN STRIPS FOR THE WARM SOUP",
            "SIMMER THE BROTH GENTLY FOR TWENTY MINUTES SO THE HERBS BLEND EVENLY TOGETHER",
            "THE COMMUNITY READING ROOM OPENS AT NINE EVERY MORNING AND CLOSES AT EIGHT",
            "VISITORS MAY BORROW UP TO FIVE BOOKS AT ONCE USING A STANDARD LIBRARY CARD",
            "GOOD EVENING EVERYONE TOMORROW MORNING BRINGS CLEAR SKIES ACROSS THE COASTAL VALLEY TODAY",
        ];
        string[] allWords = sentences.SelectMany(static s => s.Split(' ')).ToArray();
        Assert.True(allWords.Length >= 65);

        var sentenceEndWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "soup", "together", "eight", "card", "today",
        };
        var punctuator = new SentenceEndPunctuator(sentenceEndWords);
        var recognizer = new FakeStreamingRecognizer(allWords);
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        // 22.4 s < 24 s hard cap, zero pause chunks -> native Reset() must NEVER be called.
        run.Play(milliseconds: 320 * allWords.Length);
        Assert.Equal(0, recognizer.Resets);
        Assert.True(run.Finals.Count >= 2, $"Expected warm soft splits during 22 s multi-sentence speech, got {run.Finals.Count} finals.");

        run.Engine.EndAudio();

        // Every live CommittedPrefix must stay strictly bounded (<= MaxCommittedSegmentChars), never ~330-char blobs.
        List<string> livePrefixes = run.Partials
            .Where(static p => p.CommittedPrefix is not null)
            .Select(static p => p.CommittedPrefix!)
            .ToList();
        Assert.NotEmpty(livePrefixes);
        Assert.All(livePrefixes, static prefix =>
            Assert.True(
                prefix.Length <= StreamingCaptionEngine.MaxCommittedSegmentChars,
                $"Live prefix length {prefix.Length} exceeded {StreamingCaptionEngine.MaxCommittedSegmentChars}: '{prefix}'"));
        Assert.All(run.Finals, static f =>
            Assert.True(f.Text.Length <= 220, $"Warm-split final length {f.Text.Length} exceeded 220: '{f.Text}'"));

        // Concatenated finals must reproduce every spoken word once in exact order (0 drops, 0 duplicates).
        string[] emittedWords = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.', ',', '?', '!').ToLowerInvariant())
            .ToArray();
        Assert.Equal(allWords.Select(static w => w.ToLowerInvariant()), emittedWords);

        // Unpunctuated continuous run-on speech (no punctuator, 0 pauses, 22.4 s) must ALSO stay bounded with 0 native resets.
        var plainRecognizer = new FakeStreamingRecognizer(allWords);
        using var plainRun = new EngineRun(plainRecognizer, punctuator: null);
        plainRun.Play(milliseconds: 320 * allWords.Length);
        Assert.Equal(0, plainRecognizer.Resets);
        Assert.True(plainRun.Finals.Count >= 1, "Expected at least one warm soft split during 22 s unpunctuated speech.");
        plainRun.Engine.EndAudio();
        Assert.True(plainRun.Finals.Count >= 2);

        Assert.All(plainRun.Partials.Where(static p => p.CommittedPrefix is not null), static p =>
            Assert.True(
                p.CommittedPrefix!.Length <= StreamingCaptionEngine.MaxCommittedSegmentChars,
                $"Unpunctuated live prefix length {p.CommittedPrefix!.Length} exceeded {StreamingCaptionEngine.MaxCommittedSegmentChars}"));
        string[] plainEmitted = plainRun.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.').ToLowerInvariant())
            .ToArray();
        Assert.Equal(allWords.Select(static w => w.ToLowerInvariant()), plainEmitted);
    }

    [Fact]
    public void Short_opening_sentence_warm_splits_immediately_so_next_sentence_never_shares_a_prefix()
    {
        // Regression for NB2: a short 23-char opening sentence ("Good evening, everyone.") followed without pause
        // by a longer sentence must warm-split immediately at "everyone." so local single-sentence NMT (Opus-MT)
        // never receives a 2-sentence prefix and truncates at the first sentence's EOS.
        string[] words =
        [
            "GOOD", "EVENING", "EVERYONE",
            "TOMORROW", "MORNING", "BRINGS", "CLEAR", "SKIES", "ACROSS", "THE", "NORTHERN", "VALLEY",
            "FOLLOWED", "BY", "LIGHT", "AFTERNOON", "RAIN", "NEAR", "THE", "COAST",
        ];
        var punctuator = new GreetingPunctuator();
        var recognizer = new FakeStreamingRecognizer(words);
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        int previousCalls = 0;
        for (int i = 0; i < words.Length; i++)
        {
            run.Play(milliseconds: 320);
            int delta = punctuator.Calls - previousCalls;
            Assert.True(delta <= 1, $"Expected <= 1 punctuator call per chunk, saw {delta} at chunk {i}.");
            previousCalls = punctuator.Calls;
        }

        Assert.Equal(0, recognizer.Resets);
        FinalizedEvent opening = Assert.Single(run.Finals);
        Assert.Equal("Good evening, everyone.", opening.Text);
        Assert.True(opening.SegmentId > 0);
        Assert.True(opening.EndsSentence, "a warm sentence split ends the sentence so local refinement can fire");

        // No live CommittedPrefix on segment 2 may carry the already-split opening sentence.
        List<PartialUpdatedEvent> seg2Prefixes = run.Partials
            .Where(p => p.SegmentId != opening.SegmentId && p.CommittedPrefix is not null)
            .ToList();
        Assert.NotEmpty(seg2Prefixes);
        Assert.All(seg2Prefixes, static p =>
        {
            Assert.DoesNotContain("Good evening", p.CommittedPrefix!, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("Tomorrow", p.CommittedPrefix!, StringComparison.Ordinal);
        });

        run.Engine.EndAudio();
        string[] emitted = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.', ',', '?', '!').ToLowerInvariant())
            .ToArray();
        Assert.Equal(words.Select(static w => w.ToLowerInvariant()), emitted);
    }

    [Fact]
    public void Warm_split_with_multi_word_burst_never_exceeds_one_punctuator_call_per_chunk()
    {
        // Regression for mi3: 16 words ending a sentence at "soup." followed by a 6-word burst in the same chunk.
        // Re-seeding the next warm segment must NOT trigger a 2nd punctuator.Restore call in the same decoded chunk.
        string prefix16 = "RINSE THE FRESH CARROTS AND SLICE THE GINGER INTO THIN STRIPS FOR THE VERY WARM SOUP";
        string[] prefixWords = prefix16.Split(' ');
        var chunks = new List<string>(prefixWords.Length + 4);
        for (int i = 1; i <= prefixWords.Length; i++)
        {
            chunks.Add(string.Join(' ', prefixWords.Take(i)));
        }

        // Next chunks: add a 6-word burst at once so >= 5 words remain after the Rule 1 split at "soup.".
        chunks.Add(prefix16 + " SIMMER THE BROTH GENTLY FOR TWENTY");
        chunks.Add(prefix16 + " SIMMER THE BROTH GENTLY FOR TWENTY MINUTES");
        chunks.Add(prefix16 + " SIMMER THE BROTH GENTLY FOR TWENTY MINUTES SO");

        var punctuator = new CountingSentenceEndPunctuator(["soup"]);
        var recognizer = new ScriptedRawRecognizer([.. chunks]);
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        int previousCalls = 0;
        int maxCallsPerChunk = 0;
        for (int i = 0; i < chunks.Count; i++)
        {
            run.Play(milliseconds: 320);
            int delta = punctuator.Calls - previousCalls;
            maxCallsPerChunk = Math.Max(maxCallsPerChunk, delta);
            Assert.True(delta <= 1, $"Chunk {i} invoked punctuator {delta} times (expected <= 1).");
            previousCalls = punctuator.Calls;
        }

        Assert.Equal(1, maxCallsPerChunk);
        Assert.Equal(0, recognizer.Resets);
        Assert.NotEmpty(run.Finals);

        run.Engine.EndAudio();
        string[] expectedWords = (prefix16 + " SIMMER THE BROTH GENTLY FOR TWENTY MINUTES SO")
            .Split(' ')
            .Select(static w => w.ToLowerInvariant())
            .ToArray();
        string[] actualWords = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.', ',', '?', '!').ToLowerInvariant())
            .ToArray();
        Assert.Equal(expectedWords, actualWords);
    }

    [Fact]
    public void Next_word_dependent_punctuator_still_warm_splits_every_sentence_end_with_zero_shrink()
    {
        // A punctuator that only places '.' on word w once word w+1 is visible (like the real model) must still see
        // the boundary before w+1 is published, so every sentence end warm-splits and no live prefix spans two sentences.
        string[] sentences =
        [
            "Visitors may borrow up to five books using a standard valid new card.",
            "Good evening everyone.",
            "Tomorrow morning brings clear skies across the valley.",
            "Rinse the carrots and slice the ginger.",
            "The reading room opens at nine every morning.",
        ];
        string[] words = sentences
            .SelectMany(static s => s.TrimEnd('.').Split(' '))
            .Select(static w => w.ToUpperInvariant())
            .ToArray();
        var chunks = new string[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            chunks[i] = string.Join(' ', words.Take(i + 1));
        }

        var punctuator = new NextWordSentenceEndPunctuator(["card", "everyone", "valley", "ginger"]);
        var recognizer = new ScriptedRawRecognizer(chunks);
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        int previousCalls = 0;
        int maxCallsPerChunk = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            run.Play(milliseconds: 320);
            int delta = punctuator.Calls - previousCalls;
            maxCallsPerChunk = Math.Max(maxCallsPerChunk, delta);
            previousCalls = punctuator.Calls;
        }

        Assert.True(maxCallsPerChunk <= 1, $"Expected <= 1 punctuator call per chunk, saw {maxCallsPerChunk}.");
        Assert.Equal(0, recognizer.Resets);

        var innerBoundary = new System.Text.RegularExpressions.Regex(@"[.?!] \S");
        Assert.All(run.Partials, p =>
        {
            Assert.DoesNotMatch(innerBoundary, p.Committed);
            if (p.CommittedPrefix is not null)
            {
                Assert.DoesNotMatch(innerBoundary, p.CommittedPrefix);
            }
        });

        run.Engine.EndAudio();
        Assert.Equal(sentences, run.Finals.Select(static f => f.Text));
    }

    [Fact]
    public void Short_sentence_split_applies_only_at_sentence_start_not_after_a_mid_sentence_cap()
    {
        // After a mid-sentence 200-char cap, a short continuation such as "or starting the soup." must not become a
        // standalone final (it would wrap onto the previous segment's line and translate poorly); it waits for
        // SoftSplitContinuationSentenceMinChars. A short sentence-start opener still splits immediately.
        string capped = "SLICE THE ONIONS THINLY AND LET THEM COOK SLOWLY IN BUTTER UNTIL THEY TURN GOLDEN AND SWEET "
            + "WHILE YOU PREPARE THE STOCK WITH FRESH HERBS AND A PINCH OF SALT THEN ADD THE CARROTS AND CELERY "
            + "AND STIR EVERYTHING GENTLY BEFORE THE SUN GOES DOWN";
        string tail = "OR STARTING THE SOUP FRESH BREAD IS BAKED EVERY MORNING IN THE STONE OVEN NEAR THE MARKET SQUARE "
            + "AND THE STALLS OPEN";
        string[] words = $"{capped} {tail}".Split(' ');
        var chunks = new string[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            chunks[i] = string.Join(' ', words.Take(i + 1));
        }

        var punctuator = new CountingSentenceEndPunctuator(["soup", "square"]);
        var recognizer = new ScriptedRawRecognizer(chunks);
        using (var run = new EngineRun(recognizer, punctuator: punctuator))
        {
            int previousCalls = 0;
            for (int i = 0; i < chunks.Length; i++)
            {
                run.Play(milliseconds: 320);
                Assert.True(punctuator.Calls - previousCalls <= 1, $"Chunk {i} invoked the punctuator more than once.");
                previousCalls = punctuator.Calls;
            }

            Assert.Equal(0, recognizer.Resets);
            Assert.True(run.Finals.Count >= 2, string.Join(" | ", run.Events));
            Assert.True(
                run.Finals[0].Text.Length >= StreamingCaptionEngine.MaxCommittedSegmentChars,
                $"Expected the first final to be the mid-sentence cap, got '{run.Finals[0].Text}'.");
            Assert.DoesNotContain(run.Finals, static f => f.Text.EndsWith("soup.", StringComparison.Ordinal));
            FinalizedEvent continuation = run.Finals[1];
            Assert.Contains("soup. Fresh bread", continuation.Text, StringComparison.Ordinal);
            Assert.EndsWith("square.", continuation.Text, StringComparison.Ordinal);
            Assert.True(continuation.Text.Length >= StreamingCaptionEngine.SoftSplitContinuationSentenceMinChars);

            run.Engine.EndAudio();
            string[] emitted = run.Finals
                .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Select(static w => w.TrimEnd('.', ',', '?', '!').ToLowerInvariant())
                .ToArray();
            Assert.Equal(words.Select(static w => w.ToLowerInvariant()), emitted);
        }

        string[] openerWords = ["GOOD", "EVENING", "EVERYONE", "TOMORROW", "MORNING", "BRINGS", "CLEAR", "SKIES"];
        var openerChunks = new string[openerWords.Length];
        for (int i = 0; i < openerWords.Length; i++)
        {
            openerChunks[i] = string.Join(' ', openerWords.Take(i + 1));
        }

        var openerRecognizer = new ScriptedRawRecognizer(openerChunks);
        using var openerRun = new EngineRun(openerRecognizer, punctuator: new GreetingPunctuator());
        for (int i = 0; i < openerChunks.Length; i++)
        {
            openerRun.Play(milliseconds: 320);
        }

        Assert.Equal(0, openerRecognizer.Resets);
        FinalizedEvent opener = Assert.Single(openerRun.Finals);
        Assert.Equal("Good evening, everyone.", opener.Text);
    }

    [Fact]
    public void Noise_reset_after_hard_rollover_restores_short_sentence_splits()
    {
        string[] words = Words(75);
        string[] opener = "GOOD EVENING EVERYONE TOMORROW MORNING BRINGS CLEAR SKIES".Split(' ');
        string[] chunks = [
            .. Enumerable.Range(1, words.Length).Select(count => string.Join(' ', words.Take(count))),
            .. Enumerable.Repeat(string.Empty, 8),
            .. Enumerable.Range(1, opener.Length).Select(count => string.Join(' ', opener.Take(count))),
        ];
        var recognizer = new ScriptedRawRecognizer(chunks);
        using var run = new EngineRun(recognizer, punctuator: new GreetingPunctuator());

        run.Play(milliseconds: 24_000);
        Assert.Equal(1, recognizer.Resets);
        run.Play(milliseconds: 8 * 320);
        Assert.Equal(2, recognizer.Resets);

        int finalsBeforeSpeech = run.Finals.Count;
        run.Play(milliseconds: opener.Length * 320);
        Assert.Equal("Good evening, everyone.", Assert.Single(run.Finals.Skip(finalsBeforeSpeech)).Text);
    }

    [Fact]
    public void Punctuation_only_updates_do_not_retrigger_live_translation_and_finals_deliver_punctuated_text()
    {
        var recognizer = new FakeStreamingRecognizer("WE", "USE", "DOCKER", "AND", "GITHUB", "FOR", "BUILD", "SYSTEMS", string.Empty, string.Empty, string.Empty);
        var punctuator = new StubOnlinePunctuator();
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        int previousCalls = 0;
        PartialUpdatedEvent? prefixBeforePause = null;
        for (int i = 0; i < 11; i++)
        {
            run.Play(milliseconds: 320);
            Assert.True(punctuator.Calls - previousCalls <= 1, $"Chunk {i} invoked the punctuator more than once.");
            if (i == 7)
            {
                prefixBeforePause = run.Partials.Last(static p => p.CommittedPrefix is not null);
            }
            else if (i is 8 or 9)
            {
                Assert.True(punctuator.Calls == previousCalls, $"Unchanged chunk {i} invoked the punctuator.");
                Assert.NotNull(prefixBeforePause);
                int words = PunctuationGuard.CountWords(prefixBeforePause.CommittedPrefix!);
                Assert.Single(run.Partials, p => p.SegmentId == prefixBeforePause.SegmentId
                    && p.CommittedPrefix is not null && PunctuationGuard.CountWords(p.CommittedPrefix) == words);
            }

            previousCalls = punctuator.Calls;
        }

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal("We use Docker and GitHub for build systems.", final.Text);
        // At most one call per decoded chunk that adds a committed word plus the endpoint, never on unchanged chunks.
        Assert.True(punctuator.Calls <= 9, $"Expected bounded punctuation cadence, got {punctuator.Calls} calls.");
        Assert.True(punctuator.Calls >= 2);
    }

    [Fact]
    public void Punctuation_aware_prefix_commits_end_at_comma_or_period_before_word_cap_and_cap_calls_to_one_per_chunk()
    {
        // Realistic speech cadence (~2 words/320 ms chunk) so punctuation boundaries arrive before the 1.5 s dwell
        // and 6-word cap. Punctuator inserts ',' after "full" (word 5) and '.' after "down" (word 9).
        var recognizer = new ScriptedRawRecognizer(
            "WHEN THE",
            "WHEN THE GPU IS",
            "WHEN THE GPU IS FULL THE JOB",
            "WHEN THE GPU IS FULL THE JOB SLOWS DOWN RIGHT NOW",
            "WHEN THE GPU IS FULL THE JOB SLOWS DOWN RIGHT NOW TODAY PLEASE",
            "WHEN THE GPU IS FULL THE JOB SLOWS DOWN RIGHT NOW TODAY PLEASE",
            "WHEN THE GPU IS FULL THE JOB SLOWS DOWN RIGHT NOW TODAY PLEASE",
            "WHEN THE GPU IS FULL THE JOB SLOWS DOWN RIGHT NOW TODAY PLEASE");
        var punctuator = new ClausePunctuator();
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        int previousCalls = 0;
        for (int i = 0; i < 8; i++)
        {
            run.Play(milliseconds: 320);
            int delta = punctuator.Calls - previousCalls;
            Assert.True(delta <= 1, $"Expected at most 1 punctuator call per decoded chunk, saw {delta} on chunk {i}.");
            previousCalls = punctuator.Calls;
        }

        List<string> committedPrefixes = run.Partials
            .Where(static p => p.CommittedPrefix is not null)
            .Select(static p => p.CommittedPrefix!)
            .ToList();

        Assert.NotEmpty(committedPrefixes);
        Assert.Contains(committedPrefixes, static p => p.EndsWith(",", StringComparison.Ordinal));
        // Once the sentence ends at "down.", warm soft split immediately publishes it as a clean single-sentence final
        // without resetting the native stream, keeping subsequent words in the next segment.
        Assert.Contains(run.Finals, static f => f.Text.EndsWith("down.", StringComparison.Ordinal));

        // Without any punctuation, forced cut still happens at the 6-word cap.
        var plainRecognizer = new FakeStreamingRecognizer(
            "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE", "TEN");
        using var plainRun = new EngineRun(plainRecognizer);
        plainRun.Play(milliseconds: 320 * 10);
        Assert.Contains(plainRun.Partials, static p => p.CommittedPrefix is not null);
    }

    [Fact]
    public void HideFillers_drops_fillers_from_committed_and_finals_never_touches_tail_and_supports_toggle_off()
    {
        // HideFillers = true (default): standalone fillers drop from committed and finals, never from live tail,
        // and filler-only utterances publish no empty/punctuation-only final.
        var recognizer = new FakeStreamingRecognizer("UM", "WE", "UH", "USE", "UMBRELLA", "ER", "TODAY", string.Empty, string.Empty, string.Empty);
        using var filtered = new EngineRun(recognizer, hideFillers: true);
        filtered.Play(milliseconds: 320 * 10);

        Assert.All(filtered.Partials, static p =>
        {
            Assert.DoesNotContain("um ", p.Committed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" uh", p.Committed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(" er", p.Committed, StringComparison.OrdinalIgnoreCase);
            if (p.CommittedPrefix is not null)
            {
                Assert.DoesNotContain(" uh", p.CommittedPrefix, StringComparison.OrdinalIgnoreCase);
            }
        });
        // Live tail still shows changing filler before it commits.
        Assert.Contains(filtered.Partials, static p => p.Tail.Contains("uh", StringComparison.OrdinalIgnoreCase));

        FinalizedEvent filteredFinal = Assert.Single(filtered.Finals);
        Assert.Equal("We use umbrella today.", filteredFinal.Text);

        // Toggle off (hideFillers: false): passthrough preserves all fillers verbatim.
        var passthroughRecognizer = new FakeStreamingRecognizer("UM", "WE", "UH", "USE", "UMBRELLA", string.Empty, string.Empty, string.Empty);
        using var passthrough = new EngineRun(passthroughRecognizer, hideFillers: false);
        passthrough.Play(milliseconds: 320 * 8);

        FinalizedEvent rawFinal = Assert.Single(passthrough.Finals);
        Assert.Equal("Um we uh use umbrella.", rawFinal.Text);
    }

    [Fact]
    public void Provisional_terminal_period_from_punctuator_is_stripped_on_prefixes_and_preserved_on_endpoints()
    {
        var recognizer = new FakeStreamingRecognizer("WHEN", "THE", "GPU", "IS", "FULL", "THE", "JOB", "SLOWS", "DOWN", string.Empty, string.Empty, string.Empty);
        var punctuator = new TrailingPeriodPunctuator();
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        run.Play(milliseconds: 320 * 12);

        List<PartialUpdatedEvent> committedPartials = run.Partials.Where(static p => p.CommittedPrefix is not null).ToList();
        Assert.NotEmpty(committedPartials);
        // No non-endpoint prefix may carry a speculative trailing period/question/exclamation.
        Assert.All(committedPartials, static p =>
        {
            Assert.DoesNotMatch("[.?!]$", p.Committed);
            Assert.DoesNotMatch("[.?!]$", p.CommittedPrefix!);
        });

        // True endpoint preserves the punctuator's sentence-terminal period.
        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.EndsWith(".", final.Text, StringComparison.Ordinal);
        Assert.True(punctuator.Calls >= 2);
    }

    [Fact]
    public void Final_keeps_frozen_words_verbatim_and_punctuates_only_unfrozen_tail()
    {
        // 10 spoken words + 3 unchanged chunks -> endpoint.
        var recognizer = new FakeStreamingRecognizer(
            "ALPHA", "BRAVO", "CHARLIE", "DELTA", "ECHO", "FOXTROT", "GOLF", "HOTEL", "INDIA", "JULIET",
            string.Empty, string.Empty, string.Empty);
        var punctuator = new RecordingPunctuator();
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        run.Play(milliseconds: 320 * 13);

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.True(punctuator.Inputs.Count >= 2);

        // At finalization, committed words older than FormatWindow (4) were NOT sent again in committedText,
        // only passed via leftContext, and remain verbatim at the start of the final.
        (string finalInput, string? finalContext) = punctuator.Inputs[^1];
        Assert.DoesNotContain("alpha", finalInput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bravo", finalInput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Alpha", finalContext ?? string.Empty, StringComparison.Ordinal);
        Assert.StartsWith("Alpha bravo", final.Text, StringComparison.Ordinal);
        Assert.EndsWith(".", final.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Three_unchanged_chunks_after_text_end_the_utterance_with_a_sentence_final()
    {
        var recognizer = new FakeStreamingRecognizer("I", "THINK", "SO", string.Empty, string.Empty, string.Empty, "NEXT", "WORD");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 320 * 6);

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal(1, final.SegmentId);
        Assert.Equal("I think so.", final.Text);
        Assert.True(final.EndsSentence);
        Assert.Equal(TimeSpan.Zero, final.Start);

        run.Play(milliseconds: 320 * 2);
        Assert.Equal(new PartialUpdatedEvent(2, string.Empty, "Next", "en"), run.Partials[^1]);
    }

    [Fact]
    public void Soft_endpoints_publish_three_sentences_without_resetting_the_native_stream()
    {
        var recognizer = new FakeStreamingRecognizer(
            "FIRST", "SENTENCE", string.Empty, string.Empty, string.Empty,
            "SECOND", "SENTENCE", string.Empty, string.Empty, string.Empty,
            "THIRD", "SENTENCE", string.Empty, string.Empty, string.Empty);
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 320 * 15);

        Assert.Equal(3, run.Finals.Count);
        Assert.Equal(["First sentence.", "Second sentence.", "Third sentence."], run.Finals.Select(static f => f.Text));
        Assert.Equal([1, 2, 3], run.Finals.Select(static f => f.SegmentId));
        Assert.Equal(1, recognizer.Created);
        Assert.Equal(0, recognizer.Resets);
        Assert.Equal(0, recognizer.Flushes);
    }

    [Fact]
    public void Soft_endpoint_handles_beam_resegmentation_across_published_offset_without_dropping_or_duplicating()
    {
        // Scripted native raw text: utterance 1 ends at "THE A I" (3 words), then utterance 2 re-segments
        // "A I" -> "AI" and appends "WORKS", followed by a boundary merge "BUZZ" -> "BUZZWORD NEXT".
        var recognizer = new ScriptedRawRecognizer(
            "THE",
            "THE A",
            "THE A I",
            "THE A I",
            "THE A I",
            "THE A I", // 3rd unchanged -> soft endpoint #1: "The a i."
            "THE AI WORKS",
            "THE AI WORKS BUZZ",
            "THE AI WORKS BUZZ",
            "THE AI WORKS BUZZ",
            "THE AI WORKS BUZZ", // 3rd unchanged -> soft endpoint #2: "Works buzz."
            "THE AI WORKS BUZZWORD NEXT");

        using var run = new EngineRun(recognizer);
        run.Play(milliseconds: 320 * 12);
        run.Engine.EndAudio();

        Assert.Equal(3, run.Finals.Count);
        Assert.Equal("The AI.", run.Finals[0].Text);
        Assert.Equal("Works buzz.", run.Finals[1].Text);
        Assert.Equal("Word next.", run.Finals[2].Text);
        Assert.Equal(1, recognizer.Resets); // only on EndAudio
    }

    [Fact]
    public void Soft_endpoints_reset_cleanly_at_pauses_past_soft_reset_cap_and_enforce_session_bounds()
    {
        // Repeat 5-chunk sentences (2 words + 3 pause chunks = 1.6 s each) across 26 s -> short pauses stay warm,
        // and the first pause once samplesInSession >= SoftResetSamples (12 s) resets cleanly with zero continuations.
        string[] pattern = ["HELLO", "WORLD", string.Empty, string.Empty, string.Empty];
        var recognizer = new FakeStreamingRecognizer(pattern);
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 26_000);

        Assert.True(run.Finals.Count >= 15);
        Assert.InRange(recognizer.Resets, 1, 3);
        Assert.All(run.Finals, static f =>
        {
            Assert.True(f.SegmentId > 0, $"Unexpected continuation segment {f.SegmentId}: '{f.Text}'");
            Assert.EndsWith(".", f.Text, StringComparison.Ordinal);
        });
        Assert.True(recognizer.MaxSessionSamples < StreamingCaptionEngine.MaxUtteranceSamples);
    }

    [Fact]
    public void Soft_endpoints_over_sixty_seconds_of_paused_speech_produce_zero_false_continuations()
    {
        // 4-word sentences + 3-chunk pauses (2.24 s each) over 60 s: verifies pauses past SoftResetSamples (12 s)
        // reset cleanly so speech never accumulates into mid-sentence 20 s / 24 s rollovers.
        string[] pattern = ["THIS", "IS", "A", "SENTENCE", string.Empty, string.Empty, string.Empty];
        var recognizer = new FakeStreamingRecognizer(pattern);
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 60_000);
        run.Engine.EndAudio();

        Assert.True(run.Finals.Count >= 25);
        Assert.All(run.Finals, static f =>
        {
            Assert.True(f.SegmentId > 0, $"False continuation ID {f.SegmentId} for '{f.Text}'");
            Assert.EndsWith(".", f.Text, StringComparison.Ordinal);
        });
        Assert.InRange(recognizer.Resets, 4, 7);
        Assert.True(recognizer.MaxSessionSamples < StreamingCaptionEngine.MaxUtteranceSamples);
    }

    [Fact]
    public void Soft_endpoint_core_char_fallback_handles_beam_substitution_and_merge_inside_published_span()
    {
        // Utterance 1 publishes "THE A I WORKS" (4 tokens, 10 core chars). Utterance 2 revises "A I WORKS" ->
        // "AI WORKED" (both a merge and a substitution, breaking exact core-char prefix match) and adds "NEXT STEP".
        // Token-count fallback would start at token 4 ("STEP") and drop "NEXT"; core-char fallback lands before "NEXT".
        var recognizer = new ScriptedRawRecognizer(
            "THE",
            "THE A",
            "THE A I",
            "THE A I WORKS",
            "THE A I WORKS",
            "THE A I WORKS",
            "THE A I WORKS", // 3rd unchanged -> soft endpoint #1: "The AI works."
            "THE AI WORKED NEXT",
            "THE AI WORKED NEXT STEP");

        using var run = new EngineRun(recognizer);
        run.Play(milliseconds: 320 * 9);
        run.Engine.EndAudio();

        Assert.Equal(2, run.Finals.Count);
        Assert.Equal("The AI works.", run.Finals[0].Text);
        Assert.Equal("Next step.", run.Finals[1].Text);

        // Also verify shorter substitution ("WORKS" -> "WORK") lands before "LATER".
        var shorter = new ScriptedRawRecognizer(
            "THE A I WORKS",
            "THE A I WORKS",
            "THE A I WORKS",
            "THE A I WORKS",
            "THE AI WORK LATER");
        using var run2 = new EngineRun(shorter);
        run2.Play(milliseconds: 320 * 5);
        run2.Engine.EndAudio();

        Assert.Equal(2, run2.Finals.Count);
        Assert.Equal("The AI works.", run2.Finals[0].Text);
        Assert.Equal("Later.", run2.Finals[1].Text);
    }

    [Fact]
    public void Dwell_commit_punctuates_before_prefix_evaluation_and_caps_calls_at_one_per_chunk()
    {
        // Slow 1-word-per-chunk cadence so dwell (1.5 s) fires at chunk 5 (1,600 ms) when CommittedWordCount
        // increases by exactly +1 (2 -> 3: "When the gpu" -> "When the GPU"). Punctuation must run BEFORE
        // PrefixCommitTracker.Evaluate so emitted CommittedPrefix and PrefixCommitTracker.LastPrefix never diverge.
        var recognizer = new FakeStreamingRecognizer(
            "WHEN", "THE", "GPU", "IS", "FULL", "THE", "JOB", "SLOWS", "DOWN", "TODAY",
            string.Empty, string.Empty, string.Empty);
        var punctuator = new StubOnlinePunctuator();
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        var emittedWithTracker = new List<(string Emitted, string TrackerLastPrefix)>();
        run.Engine.PartialUpdated += p =>
        {
            if (p.CommittedPrefix is not null)
            {
                emittedWithTracker.Add((p.CommittedPrefix, run.Engine.LastCommittedPrefix));
            }
        };

        int previousCalls = 0;
        for (int i = 0; i < 13; i++)
        {
            run.Play(milliseconds: 320);
            int delta = punctuator.Calls - previousCalls;
            Assert.True(delta <= 1, $"Expected <= 1 punctuator call per chunk, saw {delta} on chunk {i}.");
            previousCalls = punctuator.Calls;
        }

        Assert.NotEmpty(emittedWithTracker);
        // On every commit (specifically the +1-word dwell commit "When the GPU"), tracker LastPrefix must match emitted prefix.
        Assert.Contains(emittedWithTracker, static r => r.Emitted == "When the GPU");
        Assert.All(emittedWithTracker, static r => Assert.Equal(r.Emitted, r.TrackerLastPrefix));

        // Every emitted prefix must be a strict word-count-increasing prefix of the corresponding Committed text.
        int prevWords = 0;
        foreach (PartialUpdatedEvent p in run.Partials.Where(static p => p.CommittedPrefix is not null))
        {
            Assert.StartsWith(p.CommittedPrefix!, p.Committed, StringComparison.Ordinal);
            int words = PunctuationGuard.CountWords(p.CommittedPrefix!);
            Assert.True(words > prevWords, $"Prefix word count regressed: '{p.CommittedPrefix}' after {prevWords} words.");
            prevWords = words;
        }
    }

    [Fact]
    public void Music_the_model_hears_as_nothing_is_reset_silently()
    {
        var recognizer = new FakeStreamingRecognizer(string.Empty);
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 320 * StreamingCaptionEngine.ResetChunks * 3);

        Assert.Equal(3, recognizer.Resets);
        Assert.Empty(run.Partials);
        Assert.Empty(run.Finals);
        Assert.Equal(0, recognizer.Flushes);
    }

    // P0-E 20/24 s rollover upgrade: 55 s triggers 2 hard-cap resets at 24 s.
    [Fact]
    public void Text_that_never_shows_anything_still_rolls_over_at_the_hard_cap()
    {
        // Raw text that grows but formats to nothing: never unchanged, never shown.
        var recognizer = new FakeStreamingRecognizer(" ");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 55_000);

        Assert.Equal(2, recognizer.Resets);
        Assert.Empty(run.Finals);
        Assert.True(recognizer.MaxSessionSamples <= StreamingCaptionEngine.HardCapSamples);
    }

    /// <summary>
    /// Acceptance 3: three seconds of digital silence flush the utterance once, stop feeding the model after two
    /// seconds, and the first audible frame resumes at once with the 320 ms before it.
    /// </summary>
    [Fact]
    public void Digital_silence_stops_the_model_and_the_next_sound_resumes_with_its_pre_roll()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO", "THERE", "AGAIN");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 640);
        run.Silence(milliseconds: 2_000);
        long acceptedAfterTwoSeconds = recognizer.Accepted;
        int callsAfterTwoSeconds = recognizer.AcceptCalls;
        Assert.False(run.Engine.Accepting);

        run.Silence(milliseconds: 1_000);
        Assert.Equal(acceptedAfterTwoSeconds, recognizer.Accepted);
        Assert.Equal(callsAfterTwoSeconds, recognizer.AcceptCalls);
        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal("Hello there.", final.Text);

        run.Play(milliseconds: 20);
        Assert.True(run.Engine.Accepting);
        Assert.Equal(acceptedAfterTwoSeconds + DigitalSilenceDetector.DefaultPreRollSamples + Frame, recognizer.Accepted);
        Assert.Single(run.Finals);
    }

    /// <summary>Acceptance 4: audio lost to a queue overflow commits what was heard and resets the session.</summary>
    [Fact]
    public void A_capture_gap_commits_the_utterance_and_continues_after_it()
    {
        var recognizer = new FakeStreamingRecognizer("ONE", "TWO", "THREE", "FOUR", "FIVE");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 960);
        run.Skip(milliseconds: 500);
        run.Play(milliseconds: 640);

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal("One two three", final.Text);
        Assert.Equal(1, recognizer.Resets);
        Assert.Equal(1, recognizer.Flushes);
        PartialUpdatedEvent next = run.Partials[^1];
        Assert.True(next.SegmentId < 0);
        Assert.Equal("four", next.Tail);
    }

    [Fact]
    public void Sound_after_a_capture_gap_carries_no_pre_roll_from_before_the_gap()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO", "THERE");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 640);
        run.Silence(milliseconds: 2_000);
        long accepted = recognizer.Accepted;

        run.Skip(milliseconds: 500);
        run.Play(milliseconds: 20);

        Assert.True(run.Engine.Accepting);
        Assert.Equal(accepted + Frame, recognizer.Accepted);
    }

    [Fact]
    public void End_of_input_flushes_and_publishes_a_sentence_final()
    {
        var recognizer = new FakeStreamingRecognizer("I", "THINK", "SO");
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 700);
        run.Engine.EndAudio();

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal("I think so.", final.Text);
        Assert.Equal(TimeSpan.FromMilliseconds(700), final.End);
        Assert.Equal("en", final.Language);
    }

    [Fact]
    public void A_failing_session_reports_an_error_and_recovers_after_a_short_delay()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO") { AcceptFailure = new InvalidOperationException("native") };
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 640);
        Assert.Equal(CaptionEngineState.Error, run.States[^1].State);
        Assert.Equal(0, recognizer.Open);
        Assert.Equal(1, recognizer.Created);

        // Retried after one second of audio, not on every frame.
        run.Play(milliseconds: 1_000);
        Assert.Equal(2, recognizer.Created);
        run.Play(milliseconds: 320);
        Assert.Equal(
            [CaptionEngineState.Listening, CaptionEngineState.Error, CaptionEngineState.Listening],
            run.States.Select(change => change.State));
        Assert.Equal("Hello", run.Partials[0].Tail);
    }

    [Fact]
    public void A_session_that_cannot_open_is_retried_after_a_delay()
    {
        var recognizer = new FakeStreamingRecognizer("HI") { CreateFailure = new ObjectDisposedException("model") };
        using var run = new EngineRun(recognizer);

        run.Play(milliseconds: 640);
        Assert.Single(run.States, static s => s.State == CaptionEngineState.Error);

        recognizer.CreateFailure = null;
        run.Play(milliseconds: 1_400);
        Assert.Equal(1, recognizer.Created);
        Assert.Equal("Hi", run.Partials[0].Tail);
    }

    [Fact]
    public void Slow_is_reported_when_decoding_falls_behind_and_clears_when_it_recovers()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer("A") { Clock = clock, DecodeCost = 0.9 };
        using var run = new EngineRun(recognizer, clock);

        run.Play(milliseconds: 320 * 10);
        Assert.Equal(CaptionEngineState.Slow, run.States[^1].State);
        Assert.True(run.Engine.DecodeStats.RecentRealTimeFactor > 0.8);

        recognizer.DecodeCost = 0.1;
        run.Play(milliseconds: 320 * StreamingCaptionEngine.RecentDecodes);
        Assert.Equal(CaptionEngineState.Listening, run.States[^1].State);
        Assert.True(run.Engine.DecodeStats.RecentRealTimeFactor < 0.7);
    }

    [Fact]
    public void Decode_stats_cover_the_audio_fed()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer("A") { Clock = clock, DecodeCost = 0.25 };
        using var run = new EngineRun(recognizer, clock);

        run.Play(milliseconds: 3_200);

        CaptionDecodeStats stats = run.Engine.DecodeStats;
        Assert.Equal(10, stats.Decodes);
        Assert.Equal(TimeSpan.FromMilliseconds(3_200), stats.Audio);
        Assert.Equal(0.25, stats.AverageRealTimeFactor, precision: 3);
    }

    [Fact]
    public void Flushes_do_not_overwrite_last_rtf_or_inflate_average_and_chunk_ring_reports_p95_and_max()
    {
        var clock = new PipelineClock();
        // 20 live chunks: 10 ms, 20 ms, ..., 200 ms on 320 ms chunks.
        // Nearest-rank p95 of 20 sorted values (ceil(20*0.95)-1 = 18) is 190 ms; max is 200 ms.
        var recognizer = new FakeStreamingRecognizer(Words(30))
        {
            Clock = clock,
            ChunkDecodeDuration = static idx => TimeSpan.FromMilliseconds((idx + 1) * 10),
            FlushCost = TimeSpan.FromMilliseconds(500),
        };
        using var run = new EngineRun(recognizer, clock);

        run.Play(milliseconds: 320 * 20);
        CaptionDecodeStats beforeFlush = run.Engine.DecodeStats;
        double expectedLastRtf = 200.0 / 320.0;
        double expectedAvgRtf = (20 * 21 / 2 * 10.0) / (20 * 320.0);

        Assert.Equal(20, beforeFlush.Decodes);
        Assert.Equal(0, beforeFlush.Flushes);
        Assert.Equal(expectedLastRtf, beforeFlush.LastRealTimeFactor, precision: 4);
        Assert.Equal(expectedAvgRtf, beforeFlush.AverageRealTimeFactor, precision: 4);
        Assert.Equal(190.0, beforeFlush.ChunkMsP95, precision: 2);
        Assert.Equal(200.0, beforeFlush.ChunkMsMax, precision: 2);

        // Feed 40 ms of partial audio then EndAudio() -> flush takes 500 ms (would have looked like RTF 12.5!).
        run.Play(milliseconds: 40);
        run.Engine.EndAudio();

        CaptionDecodeStats afterFlush = run.Engine.DecodeStats;
        Assert.Equal(20, afterFlush.Decodes);
        Assert.Equal(1, afterFlush.Flushes);
        Assert.Equal(TimeSpan.FromMilliseconds(500), afterFlush.FlushTime);
        Assert.Equal(expectedLastRtf, afterFlush.LastRealTimeFactor, precision: 4);
        Assert.Equal(expectedAvgRtf, afterFlush.AverageRealTimeFactor, precision: 4);
        Assert.Equal(190.0, afterFlush.ChunkMsP95, precision: 2);
        Assert.Equal(200.0, afterFlush.ChunkMsMax, precision: 2);
    }

    [Fact]
    public void Chunk_percentile_ring_is_bounded_to_64_live_chunks_and_drops_old_spikes()
    {
        var clock = new PipelineClock();
        // Chunk 0 is a huge 900 ms outlier; chunks 1..64 are steady 50 ms.
        var recognizer = new FakeStreamingRecognizer(Words(100))
        {
            Clock = clock,
            ChunkDecodeDuration = static idx => TimeSpan.FromMilliseconds(idx == 0 ? 900 : 50),
        };
        using var run = new EngineRun(recognizer, clock);

        // After 10 chunks, the 900 ms spike is still inside the 64-slot ring.
        run.Play(milliseconds: 320 * 10);
        Assert.Equal(900.0, run.Engine.DecodeStats.ChunkMsMax, precision: 2);

        // After 65+ live chunks (accounting for any rollover remainder), chunk 0 has been overwritten by the 64-slot ring.
        run.Play(milliseconds: 320 * 60);
        CaptionDecodeStats stats = run.Engine.DecodeStats;
        Assert.True(stats.Decodes > StreamingCaptionEngine.ChunkStatsWindow);
        Assert.Equal(50.0, stats.ChunkMsP95, precision: 2);
        Assert.Equal(50.0, stats.ChunkMsMax, precision: 2);
    }

    [Fact]
    public void Whole_session_histograms_retain_early_spikes_after_more_than_64_quiet_chunks()
    {
        var clock = new PipelineClock();
        // First 6 chunks are 240 ms spikes (RTF 0.75 on 320 ms audio); next 94 chunks are 40 ms (RTF 0.125).
        // Total 100 chunks: 6% are spikes -> whole-session p95 must still reflect the 240 ms / 0.75 RTF spike
        // even though the 64-slot rolling ring has completely evicted chunks 0..5.
        var recognizer = new FakeStreamingRecognizer(Words(200))
        {
            Clock = clock,
            ChunkDecodeDuration = static idx => TimeSpan.FromMilliseconds(idx < 6 ? 240 : 40),
        };
        using var run = new EngineRun(recognizer, clock);

        run.Play(milliseconds: 320 * 100);
        CaptionDecodeStats stats = run.Engine.DecodeStats;
        Assert.True(stats.Decodes >= 100);
        // Rolling 64-chunk window dropped early spikes.
        Assert.Equal(40.0, stats.ChunkMsMax, precision: 2);
        Assert.Equal(40.0, stats.ChunkMsP95, precision: 2);
        // Whole-session fixed-bin histograms retain the early spike in both max and p95.
        Assert.Equal(240.0, stats.SessionChunkMsMax, precision: 2);
        Assert.InRange(stats.SessionChunkMsP50, 39.5, 41.0);
        Assert.InRange(stats.SessionChunkMsP95, 239.0, 240.5);
        Assert.InRange(stats.SessionRtfP50, 0.120, 0.130);
        Assert.InRange(stats.SessionRtfP95, 0.745, 0.755);
    }

    [Fact]
    public void No_session_is_opened_before_sound_and_dispose_closes_it()
    {
        var recognizer = new FakeStreamingRecognizer("A");
        var run = new EngineRun(recognizer);
        run.Silence(milliseconds: 5_000);
        Assert.False(run.Engine.HasSession);
        Assert.Equal(0, recognizer.Created);

        run.Play(milliseconds: 320);
        Assert.Equal(1, recognizer.Open);

        run.Dispose();
        run.Dispose();
        Assert.Equal(0, recognizer.Open);
        Assert.Equal(CaptionEngineState.Stopped, run.States[^1].State);

        run.Play(milliseconds: 640);
        Assert.Equal(1, recognizer.Created);
    }

    [Fact]
    public void A_throwing_subscriber_does_not_stop_the_engine()
    {
        var recognizer = new FakeStreamingRecognizer("A", "B", "C");
        using var run = new EngineRun(recognizer);
        run.Engine.PartialUpdated += _ => throw new InvalidOperationException("subscriber");

        run.Play(milliseconds: 960);

        Assert.Equal(2, run.Partials.Count);
    }

    [Fact]
    public void Frames_between_model_chunks_and_silent_frames_allocate_nothing()
    {
        var recognizer = new FakeStreamingRecognizer("A");
        using var run = new EngineRun(recognizer);
        run.Play(milliseconds: 640);

        // 15 frames of 20 ms stay inside one 320 ms model chunk: no decode, so no text is read.
        long before = GC.GetAllocatedBytesForCurrentThread();
        run.Play(milliseconds: 300);
        run.Silence(milliseconds: 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        // Digital silence after the hold: nothing reaches the model and nothing is allocated.
        run.Silence(milliseconds: 2_500);
        before = GC.GetAllocatedBytesForCurrentThread();
        run.Silence(milliseconds: 2_000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Repeated_runs_produce_identical_captions()
    {
        static string Transcript()
        {
            string[] words = [.. Enumerable.Range(0, 300).Select(static i => i % 13 == 12 ? string.Empty : "W" + i.ToString(CultureInfo.InvariantCulture))];
            var recognizer = new FakeStreamingRecognizer(words);
            using var run = new EngineRun(recognizer);
            run.Play(milliseconds: 20_000);
            run.Silence(milliseconds: 3_000);
            run.Play(milliseconds: 10_000);
            run.Engine.EndAudio();
            return string.Join('|', run.Events);
        }

        Assert.Equal(Transcript(), Transcript());
    }

    [Theory]
    [InlineData("ENCE BECAUSE PEOPLE ARE EXPERIENCING IT TODAY")]
    [InlineData("ENCE INTELLIGENCE BECAUSE PEOPLE ARE EXPERIENCING IT TODAY")]
    public void Hard_cap_rollover_never_splits_mid_word_and_carries_artificial_intelligence_cleanly(string postRolloverRaw)
    {
        // Reproduces NASA Ep. 424 seg 8/9: 24 s hard-cap rollover lands mid-word on "artificial Intellig",
        // followed by either "ence ..." or "ence intelligence ..." in the fresh session.
        // Segment N must end cleanly at "artificial", segment N+1 must start cleanly with "intelligence"
        // (no "Intellig", no "Ence", no duplicate "intelligence"), and committed rewrites must remain 0.
        var session1Chunks = new List<string>(76);
        string prefix = string.Empty;
        for (int i = 0; i < 73; i++)
        {
            string word = i == 72 ? "ARTIFICIAL" : "WORD" + i.ToString(CultureInfo.InvariantCulture);
            prefix = prefix.Length == 0 ? word : string.Concat(prefix, " ", word);
            session1Chunks.Add(prefix);
        }

        // Chunk 74 (just before 24 s hard cap) and Flush() end mid-word at "ARTIFICIAL INTELLIG".
        string midWordRaw = string.Concat(prefix, " INTELLIG");
        session1Chunks.Add(midWordRaw);
        session1Chunks.Add(midWordRaw);

        string[] postWords = postRolloverRaw.Split(' ');
        var session2Chunks = new string[postWords.Length];
        for (int i = 0; i < postWords.Length; i++)
        {
            session2Chunks[i] = string.Join(' ', postWords.Take(i + 1));
        }

        var recognizer = new MultiSessionScriptedRecognizer([.. session1Chunks], session2Chunks);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        // 75 chunks = 24,000 ms hits HardCapSamples, then post-rollover chunks run in session 2.
        run.Play(milliseconds: 24_000 + (320 * (postWords.Length + 2)));
        run.Engine.EndAudio();

        Assert.True(recognizer.Resets >= 1);
        Assert.True(run.Finals.Count >= 2, string.Join(" | ", run.Finals.Select(static f => f.Text)));

        int rolloverIdx = run.Finals.FindIndex(static f => f.Text.EndsWith("artificial", StringComparison.OrdinalIgnoreCase));
        Assert.True(rolloverIdx >= 0 && rolloverIdx + 1 < run.Finals.Count,
            "Expected segment N to end cleanly at 'artificial': " + string.Join(" | ", run.Finals.Select(static f => f.Text)));
        Assert.DoesNotContain("intellig", run.Finals[rolloverIdx].Text, StringComparison.OrdinalIgnoreCase);

        string nextText = run.Finals[rolloverIdx + 1].Text;
        Assert.StartsWith("intelligence because", nextText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ence", nextText.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("intelligence intelligence", nextText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Hard_cap_rollover_resumes_from_a_recovered_word_behind_short_junk_without_duplicating_committed_words()
    {
        // Real Linux NASA replay trace at 8073537: after "... ARTIFICIAL INTELLIG" rolled over, the fresh session went
        // "ENCE" -> "ENCE INTELL" -> "ENCE INTELLIGENCE BECAUSE PEOPLE ARE" -> "ENCE AND INTELLIGENCE BECAUSE ...",
        // which published "intelligence because people because people are kind of experiencing it".
        var session1Chunks = new List<string>(76);
        string prefix = string.Empty;
        for (int i = 0; i < 73; i++)
        {
            string word = i == 72 ? "ARTIFICIAL" : "WORD" + i.ToString(CultureInfo.InvariantCulture);
            prefix = prefix.Length == 0 ? word : string.Concat(prefix, " ", word);
            session1Chunks.Add(prefix);
        }

        session1Chunks.Add(prefix + " INTELLIG");
        session1Chunks.Add(prefix + " INTELLIG");
        const string tail = " BECAUSE PEOPLE ARE KIND OF EXPERIENCING IT TODAY IN ONE REALM";
        string[] session2Chunks =
        [
            "ENCE",
            "ENCE INTELL",
            "ENCE INTELLIGENCE",
            "ENCE INTELLIGENCE BECAUSE",
            "ENCE INTELLIGENCE BECAUSE PEOPLE ARE",
            "ENCE INTELLIGENCE BECAUSE PEOPLE ARE KIND",
            "ENCE AND INTELLIGENCE BECAUSE PEOPLE ARE KIND OF EX",
            "ENCE AND INTELLIGENCE BECAUSE PEOPLE ARE KIND OF EXPERIENCING IT",
            "ENCE AND INTELLIGENCE BECAUSE PEOPLE ARE KIND OF EXPERIENCING IT TODAY",
            "ENCE AND INTELLIGENCE" + tail,
            "ENCE AND INTELLIGENCE" + tail,
            "ENCE AND INTELLIGENCE" + tail,
        ];

        var recognizer = new MultiSessionScriptedRecognizer([.. session1Chunks], session2Chunks);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        var partials = new List<string>();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            partials.Add(p.Committed);
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        run.Play(milliseconds: 24_000 + (320 * (session2Chunks.Length + 4)));
        run.Engine.EndAudio();

        string all = string.Join(" | ", run.Finals.Select(static f => f.Text));
        int rolloverIdx = run.Finals.FindIndex(static f => f.Text.EndsWith("artificial", StringComparison.OrdinalIgnoreCase));
        Assert.True(rolloverIdx >= 0 && rolloverIdx + 1 < run.Finals.Count, all);
        string next = string.Join(' ', run.Finals.Skip(rolloverIdx + 1).Select(static f => f.Text));
        Assert.StartsWith("intelligence because people are kind of experiencing it today", next, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("because people because people", next, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("and intelligence", next, StringComparison.OrdinalIgnoreCase);
        Assert.All(partials, static p => Assert.DoesNotContain("intelligence intell", p, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Theory]
    [InlineData("TODAY AND THAT'S WHAT A LOT OF PEOPLE ARE THINKING ABOUT")] // fresh session re-hears the carried word
    [InlineData("AND THAT'S WHAT A LOT OF PEOPLE ARE THINKING ABOUT")] // fresh session starts after it
    public void Hard_cap_rollover_carries_a_whole_trailing_word_exactly_once(string postRolloverRaw)
    {
        // Real Linux NASA replay at 8073537: "... power a large language models today" | "today and that's what ...".
        // The rollover holds back the whole trailing word "TODAY"; when the fresh session emits it again, the carry
        // must not duplicate it.
        var session1Chunks = new List<string>(76);
        string prefix = string.Empty;
        for (int i = 0; i < 74; i++)
        {
            string word = i == 73 ? "TODAY" : i == 72 ? "MODELS" : "WORD" + i.ToString(CultureInfo.InvariantCulture);
            prefix = prefix.Length == 0 ? word : string.Concat(prefix, " ", word);
            session1Chunks.Add(prefix);
        }

        session1Chunks.Add(prefix);

        string[] postWords = postRolloverRaw.Split(' ');
        var session2Chunks = new string[postWords.Length];
        for (int i = 0; i < postWords.Length; i++)
        {
            session2Chunks[i] = string.Join(' ', postWords.Take(i + 1));
        }

        var recognizer = new MultiSessionScriptedRecognizer([.. session1Chunks], session2Chunks);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        run.Play(milliseconds: 24_000 + (320 * (postWords.Length + 2)));
        run.Engine.EndAudio();

        string all = string.Join(" | ", run.Finals.Select(static f => f.Text));
        Assert.True(recognizer.Resets >= 1, all);
        string joined = string.Join(' ', run.Finals.Select(static f => f.Text.TrimEnd('.', ',')));
        Assert.Equal(1, joined.Split(' ').Count(static w => w.Equals("today", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains("models today and that's what", joined, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Warm_character_cap_never_splits_mid_word_when_boundary_merges_and_preserves_zero_rewrites()
    {
        // Build a long run-on utterance exceeding MaxCommittedSegmentChars (200 chars) where ASR emits a partial
        // token "INTELLIG" and then merges it into "INTELLIGENCE" right at the character cap.
        string[] baseWords =
        [
            "AND", "THERE", "ARE", "MANY", "DIFFERENT", "KINDS", "OF", "SYSTEMS", "IN", "MODERN",
            "COMPUTING", "THAT", "PROCESS", "VAST", "AMOUNTS", "OF", "SCIENTIFIC", "TELEMETRY", "DATA", "EVERY",
            "SINGLE", "DAY", "ACROSS", "MULTIPLE", "DISTRIBUTED", "CLUSTERS", "USING", "ADVANCED", "ARTIFICIAL",
        ];
        Assert.True(string.Join(' ', baseWords).Length >= StreamingCaptionEngine.MaxCommittedSegmentChars);

        var chunks = new List<string>();
        for (int i = 1; i <= baseWords.Length; i++)
        {
            chunks.Add(string.Join(' ', baseWords.Take(i)));
        }

        string basePrefix = string.Join(' ', baseWords);
        // Partial word "INTELLIG" appears, then merges into "INTELLIGENCE" while pushing past cap + 30.
        chunks.Add(basePrefix + " INTELLIG");
        chunks.Add(basePrefix + " INTELLIG MODELS");
        chunks.Add(basePrefix + " INTELLIG MODELS TODAY");
        chunks.Add(basePrefix + " INTELLIGENCE MODELS TODAY BECAUSE");
        chunks.Add(basePrefix + " INTELLIGENCE MODELS TODAY BECAUSE PEOPLE");
        chunks.Add(basePrefix + " INTELLIGENCE MODELS TODAY BECAUSE PEOPLE USE");
        chunks.Add(basePrefix + " INTELLIGENCE MODELS TODAY BECAUSE PEOPLE USE THEM");

        var recognizer = new ScriptedRawRecognizer([.. chunks]);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        for (int i = 0; i < chunks.Count; i++)
        {
            run.Play(milliseconds: 320);
        }

        run.Engine.EndAudio();

        Assert.True(run.Finals.Count >= 2);
        string[] allEmitted = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.').ToLowerInvariant())
            .ToArray();
        Assert.DoesNotContain("intellig", allEmitted);
        Assert.DoesNotContain("ence", allEmitted);
        Assert.Single(allEmitted, static w => w == "intelligence");
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Single_unbreakable_token_exceeding_character_cap_is_emitted_whole_without_mid_word_cut()
    {
        string hugeToken = new('A', StreamingCaptionEngine.MaxCommittedSegmentChars + 40);
        var recognizer = new ScriptedRawRecognizer(
            hugeToken,
            hugeToken + " NEXT",
            hugeToken + " NEXT WORD",
            hugeToken + " NEXT WORD HERE",
            hugeToken + " NEXT WORD HERE NOW");
        using var run = new EngineRun(recognizer);

        for (int i = 0; i < 5; i++)
        {
            run.Play(milliseconds: 320);
        }

        run.Engine.EndAudio();

        string[] emitted = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.'))
            .ToArray();
        Assert.Contains(emitted, w => w.Equals(hugeToken, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("next", emitted[^4].ToLowerInvariant());
        Assert.Equal("now", emitted[^1].ToLowerInvariant());
    }

    [Fact]
    public void Randomized_boundary_sweep_across_varied_word_lengths_produces_zero_mid_word_cuts_and_zero_rewrites()
    {
        // Fixed-seed sweep across varied word lengths, warm character caps, and 24 s hard rollovers.
        var rng = new Random(42_019);
        string[] stems = ["intellig", "architec", "comput", "recogni", "transform", "optimiz", "calibra", "communic"];
        string[] suffixes = ["ence", "ture", "ation", "tion", "ation", "ation", "tion", "ation"];

        for (int trial = 0; trial < 8; trial++)
        {
            var words = new List<string>(95);
            for (int w = 0; w < 95; w++)
            {
                if (w % 11 == 5)
                {
                    int pick = rng.Next(stems.Length);
                    words.Add((stems[pick] + suffixes[pick]).ToUpperInvariant());
                }
                else
                {
                    int len = rng.Next(2, 13);
                    char c = (char)('A' + rng.Next(26));
                    words.Add($"{c}{new string((char)('A' + rng.Next(26)), len - 1)}{w}");
                }
            }

            // Split around chunk 74 (24 s hard cap) with an intentional mid-word cut on a stem+suffix word.
            int cutStemIdx = rng.Next(stems.Length);
            string cutFull = (stems[cutStemIdx] + suffixes[cutStemIdx]).ToUpperInvariant();
            string cutHead = stems[cutStemIdx].ToUpperInvariant();
            string cutTail = suffixes[cutStemIdx].ToUpperInvariant();
            words[74] = cutFull;

            var session1 = new List<string>(75);
            for (int i = 0; i < 74; i++)
            {
                session1.Add(string.Join(' ', words.Take(i + 1)));
            }

            session1.Add(string.Join(' ', words.Take(74)) + " " + cutHead);

            var session2 = new List<string>(21);
            bool duplicateWholeWord = trial % 2 == 1;
            var s2Words = new List<string> { cutTail };
            if (duplicateWholeWord)
            {
                s2Words.Add(cutFull);
            }

            s2Words.AddRange(words.Skip(75));
            for (int i = 0; i < s2Words.Count; i++)
            {
                session2.Add(string.Join(' ', s2Words.Take(i + 1)));
            }

            var recognizer = new MultiSessionScriptedRecognizer([.. session1], [.. session2]);
            using var run = new EngineRun(recognizer);
            var tracker = new SessionSummaryTracker();
            long tick = 0;
            run.Engine.PartialUpdated += p =>
            {
                tick += 100;
                tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
            };
            run.Engine.Finalized += f =>
            {
                tick += 100;
                tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
            };

            run.Play(milliseconds: 24_000 + (320 * (session2.Count + 2)));
            run.Engine.EndAudio();

            string[] emitted = run.Finals
                .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Select(static w => w.TrimEnd('.').ToLowerInvariant())
                .ToArray();
            string[] expected = words.Select(static w => w.ToLowerInvariant()).ToArray();
            Assert.Equal(expected, emitted);
            Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
        }
    }

    [Theory]
    [InlineData(',')]
    [InlineData(';')]
    public void Long_run_on_speech_prefers_clause_boundary_split_before_hard_character_cap_with_zero_rewrites(char clauseMark)
    {
        // Reproduces NASA seg 10 style 205-char run-on speech with a clause boundary around ~130 chars and no
        // sentence punctuation: engine must warm-split cleanly at the clause boundary before reaching the 200-char
        // forced hard cut, with 0 committed rewrites and <= 1 punctuator call per chunk.
        string clause1 = "BUT IF YOU GO BACK TO THE EIGHTIES AND IN THE NINETIES WE HAD EXPERT SYSTEMS WHERE LIKE YOU HAND CODED ALL OF THE RULES BY HAND";
        string clause2 = "AND SAY THE MACHINE OR SOFTWARE WENT OUTSIDE OF THOSE CONTROLS IT WOULD SOMETIMES MISBEHAVE OR NOT DO WHAT YOU EXPECT";
        string[] words = $"{clause1} {clause2}".Split(' ');
        var chunks = new string[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            chunks[i] = string.Join(' ', words.Take(i + 1));
        }

        // "where" (~83 chars < 120) must NOT split early; "hand" (~127 chars in 120..200) MUST split before 200-char cap.
        var punctuator = new ClauseBoundaryPunctuator(["where", "hand"], clauseMark);
        var recognizer = new ScriptedRawRecognizer(chunks);
        using var run = new EngineRun(recognizer, punctuator: punctuator);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        int previousCalls = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            run.Play(milliseconds: 320);
            Assert.True(punctuator.Calls - previousCalls <= 1, $"Chunk {i} invoked punctuator more than once.");
            previousCalls = punctuator.Calls;
        }

        run.Engine.EndAudio();

        Assert.Equal(0, recognizer.Resets - 1); // only EndAudio resets
        Assert.True(run.Finals.Count >= 2, string.Join(" | ", run.Finals.Select(static f => f.Text)));

        FinalizedEvent first = run.Finals[0];
        Assert.EndsWith($"hand{clauseMark}", first.Text, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(first.Text.Length, StreamingCaptionEngine.SoftSplitClauseMinChars, StreamingCaptionEngine.MaxCommittedSegmentChars - 1);
        Assert.False(first.Forced, "clean clause-boundary split must not be flagged as a forced mid-phrase cap");
        Assert.False(first.EndsSentence, "clause-boundary split keeps the sentence open for refinement");

        string[] emitted = run.Finals
            .SelectMany(static f => f.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Select(static w => w.TrimEnd('.', ',', ';', '?', '!').ToLowerInvariant())
            .ToArray();
        Assert.Equal(words.Select(static w => w.ToLowerInvariant()), emitted);
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Streaming_engine_normalizes_spoken_decades_and_stutters_with_zero_committed_rewrites()
    {
        string[] chunks =
        [
            "BUT AT",
            "BUT AT AT",
            "BUT AT AT ITS BASIS",
            "BUT AT AT ITS BASIS BACK",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY S",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY S WE",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY S WE WE",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY S WE WE HAD",
            "BUT AT AT ITS BASIS BACK TO THE EIGHTY S AND NINETY S WE WE HAD SYSTEMS",
        ];

        var recognizer = new ScriptedRawRecognizer(chunks);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        for (int i = 0; i < chunks.Length; i++)
        {
            run.Play(milliseconds: 320);
        }

        run.Engine.EndAudio();

        string finalText = Assert.Single(run.Finals).Text;
        Assert.Equal("But at its basis back to the 80s and 90s we had systems.", finalText);
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Forced_word_gap_rollover_deduplicates_repeated_boundary_word_with_zero_rewrites()
    {
        // 63 chunks (~20.16 s) hit MaxUtteranceSamples, then 1 unchanged chunk triggers a forced word-gap rollover
        // ending with "TODAY"; the fresh session re-hears "TODAY AND MORE".
        var session1 = new List<string>(64);
        var words = new List<string>(63);
        for (int i = 0; i < 62; i++)
        {
            words.Add($"WORD{i}");
            session1.Add(string.Join(' ', words));
        }

        words.Add("TODAY");
        string finalS1 = string.Join(' ', words);
        session1.Add(finalS1);
        session1.Add(finalS1); // unchanged chunk at >= 20 s -> forced word-gap rollover

        string[] session2 =
        [
            "TODAY",
            "TODAY AND",
            "TODAY AND MORE",
            "TODAY AND MORE WORDS",
        ];

        var recognizer = new MultiSessionScriptedRecognizer([.. session1], session2);
        using var run = new EngineRun(recognizer);
        var tracker = new SessionSummaryTracker();
        long tick = 0;
        run.Engine.PartialUpdated += p =>
        {
            tick += 100;
            tracker.RecordPartial(p.SegmentId, p.Committed, tick, p.CommittedPrefix is not null);
        };
        run.Engine.Finalized += f =>
        {
            tick += 100;
            tracker.RecordFinal(f.SegmentId, f.Text, tick, f.Forced, expectsTranslation: false);
        };

        for (int i = 0; i < session1.Count + session2.Length; i++)
        {
            run.Play(milliseconds: 320);
        }

        run.Engine.EndAudio();

        string combined = string.Join(' ', run.Finals.Select(static f => f.Text));
        Assert.DoesNotContain("today today", combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("today and more words", combined, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Sentence_punctuation_takes_priority_over_clause_boundary_in_warm_splits()
    {
        string text = "THE EARLY EXPERT SYSTEMS REQUIRED ENGINEERS TO HAND CODE EVERY SINGLE RULE CAREFULLY BY HAND "
            + "THAT APPROACH WORKED FOR NARROW TASKS AND THEN MACHINE LEARNING CHANGED EVERYTHING FOR REAL WORLD SYSTEMS";
        string[] words = text.Split(' ');
        var chunks = new string[words.Length];
        for (int i = 0; i < words.Length; i++)
        {
            chunks[i] = string.Join(' ', words.Take(i + 1));
        }

        // Comma on "hand" (char ~93), period on "tasks" (char ~125) -> sentence terminal must win cleanly.
        var punctuator = new MixedPunctuator(sentenceEndWords: ["tasks"], clauseEndWords: ["hand", "everything"]);
        var recognizer = new ScriptedRawRecognizer(chunks);
        using var run = new EngineRun(recognizer, punctuator: punctuator);

        for (int i = 0; i < chunks.Length; i++)
        {
            run.Play(milliseconds: 320);
        }

        run.Engine.EndAudio();

        Assert.True(run.Finals.Count >= 2);
        Assert.EndsWith("tasks.", run.Finals[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(run.Finals[0].EndsSentence);
    }

    private sealed class ClauseBoundaryPunctuator(HashSet<string> clauseWords, char mark) : IOnlinePunctuator
    {
        public bool IsAvailable => true;

        public bool HasFailed => false;

        public int Calls { get; private set; }

        public string Restore(string text, string? leftContext, bool sentenceStart, SubFloat.Core.Translation.Primitives.Glossary? glossary = null)
        {
            Calls++;
            string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string core = tokens[i].TrimEnd('.', ',', ';', '?', '!');
                if (clauseWords.Contains(core))
                {
                    tokens[i] = core + mark;
                }
            }

            return string.Join(' ', tokens);
        }

        public void Dispose()
        {
        }
    }

    private sealed class MixedPunctuator(HashSet<string> sentenceEndWords, HashSet<string> clauseEndWords) : IOnlinePunctuator
    {
        public bool IsAvailable => true;

        public bool HasFailed => false;

        public string Restore(string text, string? leftContext, bool sentenceStart, SubFloat.Core.Translation.Primitives.Glossary? glossary = null)
        {
            string[] tokens = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string core = tokens[i].TrimEnd('.', ',', ';', '?', '!');
                if (sentenceEndWords.Contains(core))
                {
                    tokens[i] = core + ".";
                }
                else if (clauseEndWords.Contains(core))
                {
                    tokens[i] = core + ",";
                }
            }

            return string.Join(' ', tokens);
        }

        public void Dispose()
        {
        }
    }

    private sealed class MultiSessionScriptedRecognizer(params string[][] sessions) : IStreamingRecognizer
    {
        public string Language => "en";

        public int Resets { get; private set; }

        public IStreamingRecognizerSession CreateSession() => new Session(this, sessions);

        private sealed class Session(MultiSessionScriptedRecognizer owner, string[][] sessions) : IStreamingRecognizerSession
        {
            private int sessionIndex;
            private int chunkIndex;
            private int buffered;

            public bool Accept(ReadOnlySpan<float> samples)
            {
                buffered += samples.Length;
                if (buffered < Chunk)
                {
                    return false;
                }

                buffered -= Chunk;
                if (sessionIndex < sessions.Length && chunkIndex < sessions[sessionIndex].Length)
                {
                    chunkIndex++;
                }

                return true;
            }

            public string ReadText()
            {
                if (sessionIndex >= sessions.Length || chunkIndex == 0)
                {
                    return string.Empty;
                }

                string[] chunks = sessions[sessionIndex];
                return chunks[Math.Min(chunkIndex, chunks.Length) - 1];
            }

            public void Flush()
            {
                if (sessionIndex < sessions.Length && chunkIndex < sessions[sessionIndex].Length)
                {
                    chunkIndex = sessions[sessionIndex].Length;
                }
            }

            public void Reset()
            {
                owner.Resets++;
                sessionIndex++;
                chunkIndex = 0;
                buffered = 0;
            }

            public void Dispose()
            {
            }
        }
    }

    private static string[] Words(int count) =>
        [.. Enumerable.Range(0, count).Select(static i => "W" + i.ToString(CultureInfo.InvariantCulture))];

    /// <summary>Feeds one engine with 20 ms frames of a music-bed level signal and records its events by audio time.</summary>
    private sealed class EngineRun : IDisposable
    {
        private readonly float[] bed = new float[Frame];
        private readonly float[] silence = new float[Frame];
        private long sample;

        public EngineRun(
            IStreamingRecognizer recognizer,
            PipelineClock? clock = null,
            IOnlinePunctuator? punctuator = null,
            bool hideFillers = true,
            int prefixWordCadenceUnits = SimultaneousPrefixPolicy.WordCadenceUnits,
            int prefixSubsequentDwellMinUnits = PrefixCommitTracker.MinNewWords,
            int prefixCommitIntervalSamples = StreamingCaptionEngine.PrefixCommitIntervalSamples,
            bool allowAgreedTailOnFirstCommit = false)
        {
            var noise = new Random(7);
            for (int i = 0; i < bed.Length; i++)
            {
                bed[i] = (float)((noise.NextDouble() * 2) - 1) * 0.08f;
            }

            Engine = new StreamingCaptionEngine(
                recognizer,
                clock ?? new PipelineClock(),
                punctuator,
                hideFillers: hideFillers,
                prefixWordCadenceUnits: prefixWordCadenceUnits,
                prefixSubsequentDwellMinUnits: prefixSubsequentDwellMinUnits,
                prefixCommitIntervalSamples: prefixCommitIntervalSamples,
                allowAgreedTailOnFirstCommit: allowAgreedTailOnFirstCommit);
            Engine.PartialUpdated += value =>
            {
                Partials.Add(value);
                long at = sample * 1_000 / AudioFormat.CaptionSampleRate;
                PartialAudioMs.Add(at);
                DisplayAudioMs.Add(at);
                if (value.CommittedPrefix is not null)
                {
                    TranslationTriggerAudioMs.Add(at);
                }

                Events.Add($"P{value.SegmentId}:{value.Committed}/{value.Tail}/{value.CommittedPrefix}@{at}");
            };
            Engine.Finalized += value =>
            {
                Finals.Add(value);
                long at = sample * 1_000 / AudioFormat.CaptionSampleRate;
                DisplayAudioMs.Add(at);
                TranslationTriggerAudioMs.Add(at);
                Events.Add($"F{value.SegmentId}:{value.Text}@{value.Start.Ticks}-{value.End.Ticks}");
            };
            Engine.StateChanged += States.Add;
            Engine.Start();
        }

        public StreamingCaptionEngine Engine { get; }

        public List<PartialUpdatedEvent> Partials { get; } = [];

        public List<long> PartialAudioMs { get; } = [];

        public List<long> DisplayAudioMs { get; } = [];

        public List<long> TranslationTriggerAudioMs { get; } = [];

        public List<FinalizedEvent> Finals { get; } = [];

        public List<CaptionEngineStateChange> States { get; } = [];

        public List<string> Events { get; } = [];

        /// <summary>Speech or music: audible to the silence detector and to the model.</summary>
        public void Play(int milliseconds) => Feed(bed, milliseconds);

        /// <summary>Digital silence (zeros).</summary>
        public void Silence(int milliseconds) => Feed(silence, milliseconds);

        public void Skip(int milliseconds)
        {
            long samples = milliseconds * (long)AudioFormat.CaptionSampleRate / 1_000;
            Engine.SkipAudio(samples);
            sample += samples;
        }

        public void Dispose() => Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();

        private void Feed(float[] frame, int milliseconds)
        {
            long frames = milliseconds * (long)AudioFormat.CaptionSampleRate / 1_000 / Frame;
            for (long i = 0; i < frames; i++)
            {
                TimeSpan start = TimeSpan.FromTicks(sample * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
                sample += Frame;
                Engine.FeedAudio(frame, start);
            }
        }
    }

    private sealed class StubOnlinePunctuator : IOnlinePunctuator
    {
        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            return PunctuationGuard.FallbackFormat(committedText, sentenceStart, glossary);
        }

        public void Dispose()
        {
        }
    }

    private sealed class TrailingPeriodPunctuator : IOnlinePunctuator
    {
        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            string formatted = PunctuationGuard.FallbackFormat(committedText, sentenceStart, glossary);
            return formatted.Length > 0 && !char.IsPunctuation(formatted[^1])
                ? string.Concat(formatted, ".")
                : formatted;
        }

        public void Dispose()
        {
        }
    }

    private sealed class ClausePunctuator : IOnlinePunctuator
    {
        public int Calls { get; private set; }

        public bool IsAvailable => true;

        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            string[] words = committedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < words.Length; i++)
            {
                string core = words[i].TrimEnd(',', '.', '?', '!');
                if (i == 0 && sentenceStart && core.Length > 0)
                {
                    core = char.ToUpperInvariant(core[0]) + core[1..];
                }

                if (string.Equals(core, "full", StringComparison.OrdinalIgnoreCase))
                {
                    words[i] = core + ",";
                }
                else if (string.Equals(core, "down", StringComparison.OrdinalIgnoreCase))
                {
                    words[i] = core + ".";
                }
                else
                {
                    words[i] = core;
                }
            }

            return string.Join(' ', words);
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingPunctuator : IOnlinePunctuator
    {
        public List<(string Input, string? LeftContext)> Inputs { get; } = [];
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Inputs.Add((committedText, leftContext));
            return PunctuationGuard.FallbackFormat(committedText, sentenceStart, glossary);
        }

        public void Dispose()
        {
        }
    }

    private sealed class SentenceEndPunctuator(HashSet<string> terminalWords) : IOnlinePunctuator
    {
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            string[] words = committedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool capNext = sentenceStart;
            for (int i = 0; i < words.Length; i++)
            {
                string bare = words[i].TrimEnd('.', ',', '?', '!');
                string formatted = capNext && bare.Length > 0
                    ? char.ToUpperInvariant(bare[0]) + bare[1..].ToLowerInvariant()
                    : bare.ToLowerInvariant();
                if (terminalWords.Contains(bare))
                {
                    words[i] = formatted + ".";
                    capNext = true;
                }
                else
                {
                    words[i] = formatted;
                    capNext = false;
                }
            }

            return string.Join(' ', words);
        }

        public void Dispose()
        {
        }
    }

    private sealed class GreetingPunctuator : IOnlinePunctuator
    {
        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            string[] words = committedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool capNext = sentenceStart;
            for (int i = 0; i < words.Length; i++)
            {
                string bare = words[i].TrimEnd('.', ',', '?', '!');
                string formatted = capNext && bare.Length > 0
                    ? char.ToUpperInvariant(bare[0]) + bare[1..].ToLowerInvariant()
                    : bare.ToLowerInvariant();
                if (string.Equals(bare, "evening", StringComparison.OrdinalIgnoreCase))
                {
                    words[i] = formatted + ",";
                    capNext = false;
                }
                else if (string.Equals(bare, "everyone", StringComparison.OrdinalIgnoreCase))
                {
                    words[i] = formatted + ".";
                    capNext = true;
                }
                else
                {
                    words[i] = formatted;
                    capNext = false;
                }
            }

            return string.Join(' ', words);
        }

        public void Dispose()
        {
        }
    }

    private sealed class CountingSentenceEndPunctuator(IEnumerable<string> terminalWords) : IOnlinePunctuator
    {
        private readonly HashSet<string> terminals = new(terminalWords, StringComparer.OrdinalIgnoreCase);

        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            string[] words = committedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool capNext = sentenceStart;
            for (int i = 0; i < words.Length; i++)
            {
                string bare = words[i].TrimEnd('.', ',', '?', '!');
                string formatted = capNext && bare.Length > 0
                    ? char.ToUpperInvariant(bare[0]) + bare[1..].ToLowerInvariant()
                    : bare.ToLowerInvariant();
                if (terminals.Contains(bare))
                {
                    words[i] = formatted + ".";
                    capNext = true;
                }
                else
                {
                    words[i] = formatted;
                    capNext = false;
                }
            }

            return string.Join(' ', words);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NextWordSentenceEndPunctuator(IEnumerable<string> terminalWords) : IOnlinePunctuator
    {
        private readonly HashSet<string> terminals = new(terminalWords, StringComparer.OrdinalIgnoreCase);

        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public bool HasFailed => false;

        public string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null)
        {
            Calls++;
            string[] words = committedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool capNext = sentenceStart;
            for (int i = 0; i < words.Length; i++)
            {
                string bare = words[i].TrimEnd('.', ',', '?', '!');
                string formatted = capNext && bare.Length > 0
                    ? char.ToUpperInvariant(bare[0]) + bare[1..].ToLowerInvariant()
                    : bare.ToLowerInvariant();

                // Only a visible next word confirms the sentence end.
                if (terminals.Contains(bare) && i + 1 < words.Length)
                {
                    words[i] = formatted + ".";
                    capNext = true;
                }
                else
                {
                    words[i] = formatted;
                    capNext = false;
                }
            }

            return string.Join(' ', words);
        }

        public void Dispose()
        {
        }
    }

    private sealed class ScriptedRawRecognizer(params string[] chunks) : IStreamingRecognizer
    {
        public string Language => "en";

        public int Resets { get; private set; }

        public IStreamingRecognizerSession CreateSession() => new Session(this, chunks);

        private sealed class Session(ScriptedRawRecognizer owner, string[] chunks) : IStreamingRecognizerSession
        {
            private int buffered;
            private int index = -1;

            public bool Accept(ReadOnlySpan<float> samples)
            {
                buffered += samples.Length;
                bool decoded = false;
                while (buffered >= Chunk)
                {
                    buffered -= Chunk;
                    decoded = true;
                    if (index + 1 < chunks.Length)
                    {
                        index++;
                    }
                }

                return decoded;
            }

            public void Flush()
            {
            }

            public string ReadText() => index >= 0 ? chunks[index] : string.Empty;

            public void Reset()
            {
                owner.Resets++;
                buffered = 0;
            }

            public void Dispose()
            {
            }
        }
    }
}
