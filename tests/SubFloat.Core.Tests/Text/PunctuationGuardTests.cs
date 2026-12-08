using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Text;

public sealed class PunctuationGuardTests
{
    [Fact]
    public void Bounds_left_context_to_at_most_2_sentences_and_400_chars()
    {
        string threeSentences = "First sentence here. Second sentence here! Third sentence is the newest.";
        string bounded = PunctuationGuard.BoundLeftContext(threeSentences);
        Assert.Equal("Second sentence here! Third sentence is the newest.", bounded);

        string longSentence = string.Join(' ', Enumerable.Range(0, 120).Select(static i => $"word{i:D3}"));
        string capped = PunctuationGuard.BoundLeftContext(longSentence);
        Assert.True(capped.Length <= PunctuationGuard.MaxContextChars);
        Assert.False(capped.StartsWith(' '));
        Assert.EndsWith("word119", capped, StringComparison.Ordinal);
    }

    [Fact]
    public void Accepts_valid_case_and_punctuation_and_rejects_word_changes()
    {
        // Valid: identical lowercase words, only case + attached punctuation changed.
        string? ok = PunctuationGuard.ValidateAndExtract(
            input: "hello world how are you",
            rawModelOutput: "Previous context. Hello, world! How are you?",
            contextWordCount: 2,
            boundedContext: "Previous context.",
            sentenceStart: true);
        Assert.Equal("Hello, world! How are you?", ok);

        // Rejected: word dropped.
        Assert.Null(PunctuationGuard.ValidateAndExtract(
            "hello world today", "Hello today.", 0, string.Empty, sentenceStart: true));

        // Rejected: word added.
        Assert.Null(PunctuationGuard.ValidateAndExtract(
            "hello world", "Hello wonderful world.", 0, string.Empty, sentenceStart: true));

        // Rejected: word altered.
        Assert.Null(PunctuationGuard.ValidateAndExtract(
            "hello world", "Hello earth.", 0, string.Empty, sentenceStart: true));
    }

    [Fact]
    public void Prevents_spurious_capitalization_after_non_terminal_word_while_keeping_I_and_acronyms()
    {
        string? continuation = PunctuationGuard.ValidateAndExtract(
            input: "and intelligent adaptation",
            rawModelOutput: "learning, And intelligent adaptation.",
            contextWordCount: 1,
            boundedContext: "learning,",
            sentenceStart: false);
        Assert.Equal("and intelligent adaptation.", continuation);

        string? pronoun = PunctuationGuard.ValidateAndExtract(
            input: "i think so",
            rawModelOutput: "learning, I think so.",
            contextWordCount: 1,
            boundedContext: "learning,",
            sentenceStart: false);
        Assert.Equal("I think so.", pronoun);

        string? acronym = PunctuationGuard.ValidateAndExtract(
            input: "ai models work",
            rawModelOutput: "learning, AI models work.",
            contextWordCount: 1,
            boundedContext: "learning,",
            sentenceStart: false);
        Assert.Equal("AI models work.", acronym);
    }

    [Fact]
    public void Fallback_format_applies_sentence_case_and_tech_glossary_casing()
    {
        Glossary glossary = Glossary.Create([new GlossaryTerm("MyTool", "MyTool")]);
        string formatted = PunctuationGuard.FallbackFormat("WE USE GITHUB AND MYTOOL WITH O N N X", sentenceStart: true, glossary);
        Assert.Equal("We use GitHub and MyTool with ONNX", formatted);
    }

    [Fact]
    public void StripTrailingTerminalPunctuation_removes_final_terminal_only_and_keeps_interior_sentences()
    {
        Assert.Equal("When the GPU is full", PunctuationGuard.StripTrailingTerminalPunctuation("When the GPU is full."));
        Assert.Equal("Hello world. How are you", PunctuationGuard.StripTrailingTerminalPunctuation("Hello world. How are you?"));
        Assert.Equal("Watch out", PunctuationGuard.StripTrailingTerminalPunctuation("Watch out!"));
        Assert.Equal("We use Docker, and", PunctuationGuard.StripTrailingTerminalPunctuation("We use Docker, and"));
    }
}
