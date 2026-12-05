using System.IO;
using Microsoft.Extensions.Logging;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class RedactingLoggerTests
{
    private const string Spoken = "the quick fox said hello";

    private readonly ListLogSink _sink = new();
    private readonly LogPrivacy _privacy = new();

    private ILogger CreateLogger(LogLevel minimum = LogLevel.Information)
    {
        var provider = new RedactingLoggerProvider(_sink, _privacy, new LogRedactor(), minimum, TimeProvider.System);
        return provider.CreateLogger("SubFloat.Tests");
    }

    private string Single() => Assert.Single(_sink.Lines);

    [Fact]
    public void A_line_has_time_level_category_and_rendered_message()
    {
        CreateLogger().LogInformation("Model {ModelId} loaded in {ElapsedMs} ms", "whisper-small-q5_1", 412);

        string line = Single();
        Assert.Contains(" INF ", line, StringComparison.Ordinal);
        Assert.Contains("SubFloat.Tests", line, StringComparison.Ordinal);
        Assert.Contains("Model whisper-small-q5_1 loaded in 412 ms", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Segment final: {TranscriptText}")]
    [InlineData("Segment final: {transcript}")]
    [InlineData("Segment final: {@TranscriptLine}")]
    [InlineData("Segment final: {TranscriptText,-20}")]
    public void Transcript_tagged_fields_are_omitted_by_default(string template)
    {
#pragma warning disable CA2254 // The template varies on purpose.
        CreateLogger().LogInformation(template, Spoken);
#pragma warning restore CA2254

        string line = Single();
        Assert.DoesNotContain("quick fox", line, StringComparison.Ordinal);
        Assert.Contains(LogPrivacy.TranscriptOmitted, line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_transcript_text_value_is_omitted_whatever_the_field_is_called()
    {
        CreateLogger().LogInformation("Partial {Value}", new TranscriptText(Spoken));

        Assert.DoesNotContain("quick fox", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Transcript_text_never_renders_its_content_through_to_string()
    {
        Assert.DoesNotContain("quick fox", new TranscriptText(Spoken).ToString(), StringComparison.Ordinal);
        Assert.Equal(Spoken, new TranscriptText(Spoken).Value);
    }

    [Fact]
    public void Transcripts_are_written_only_when_the_user_switched_logging_them_on()
    {
        _privacy.IncludeTranscripts = true;

        CreateLogger().LogInformation("Final {TranscriptText} / {Other}", Spoken, new TranscriptText("second line"));

        string line = Single();
        Assert.Contains(Spoken, line, StringComparison.Ordinal);
        Assert.Contains("second line", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Secrets_stay_redacted_even_when_transcripts_are_switched_on()
    {
        _privacy.IncludeTranscripts = true;

        CreateLogger().LogInformation("Final {TranscriptText}", $"spoken {LogRedactorTests.FakeKey}");

        Assert.DoesNotContain(LogRedactorTests.FakeKey, Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_field_named_like_a_credential_is_masked_whatever_its_value()
    {
        CreateLogger().LogWarning("Endpoint rejected {ApiKey} for {Model}", "short-but-secret", "gpt-like-model");

        string line = Single();
        Assert.DoesNotContain("short-but-secret", line, StringComparison.Ordinal);
        Assert.Contains("gpt-like-model", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_inside_an_ordinary_field_or_exception_is_redacted()
    {
        var error = new InvalidOperationException($"server echoed Authorization: Bearer {LogRedactorTests.FakeKey}");

        CreateLogger().LogError(error, "Call failed: {Detail}", $"key was {LogRedactorTests.FakeKey}");

        string line = Single();
        Assert.DoesNotContain(LogRedactorTests.FakeKey, line, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_secret_value_object_is_never_revealed()
    {
        CreateLogger().LogInformation("Stored {Value}", new Secret("very-private-value"));

        Assert.DoesNotContain("very-private-value", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Exception_data_is_left_out_because_it_can_carry_any_payload()
    {
        var error = new InvalidOperationException("decode failed");
        error.Data["segment"] = Spoken;

        CreateLogger().LogError(error, "Decode failed");

        string line = Single();
        Assert.Contains("decode failed", line, StringComparison.Ordinal);
        Assert.DoesNotContain("quick fox", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Scopes_are_not_written()
    {
        ILogger logger = CreateLogger();

        using (logger.BeginScope("scope {TranscriptText}", Spoken))
        {
            logger.LogInformation("inside");
        }

        Assert.DoesNotContain("quick fox", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Levels_below_the_minimum_are_dropped()
    {
        ILogger logger = CreateLogger(LogLevel.Information);

        logger.LogDebug("debug detail");
        logger.LogTrace("trace detail");

        Assert.False(logger.IsEnabled(LogLevel.Debug));
        Assert.Empty(_sink.Lines);
    }

    [Fact]
    public void Escaped_braces_and_format_specifiers_render_like_the_framework()
    {
        CreateLogger().LogInformation("{{literal}} {Ratio:0.00} {Count,4}", 0.5, 7);

        Assert.Contains("{literal} 0.50    7", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Repeated_field_names_bind_by_position()
    {
        CreateLogger().LogInformation("{Name} then {Name}", "first", "second");

        Assert.Contains("first then second", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Collections_are_rendered_as_comma_separated_values()
    {
        CreateLogger().LogInformation("Languages {Languages}", (object)new[] { "en", "vi" });

        Assert.Contains("Languages en, vi", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void Line_breaks_in_values_cannot_forge_extra_log_lines()
    {
        CreateLogger().LogInformation("Device {Name}", "Speakers\r\n2026-01-01 ERR forged");

        string line = Single();
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
    }

    [Fact]
    public void Line_breaks_in_the_template_itself_cannot_forge_extra_log_lines()
    {
        CreateLogger().LogInformation("Device {Name}\r\n2026-01-01 ERR forged", "Speakers");

        string line = Single();
        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.Contains("Device Speakers", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Fewer_arguments_than_template_holes_still_writes_the_line()
    {
#pragma warning disable CA2017 // The mismatch is the point of the test.
        CreateLogger().LogInformation("Loaded {Model} in {ElapsedMs} ms", "whisper-small");
#pragma warning restore CA2017

        Assert.Contains("Loaded whisper-small in (?) ms", Single(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_template_without_arguments_does_not_render_its_own_text_into_a_hole()
    {
#pragma warning disable CA2017 // The mismatch is the point of the test.
        CreateLogger().LogInformation("Loaded {Model}");
#pragma warning restore CA2017

        string line = Single();
        Assert.Contains("Loaded (?)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Loaded Loaded", line, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sink_that_throws_never_breaks_the_caller()
    {
        var provider = new RedactingLoggerProvider(new ThrowingSink(), _privacy, new LogRedactor(), LogLevel.Information, TimeProvider.System);

        provider.CreateLogger("x").LogInformation("hello");
    }

    private sealed class ThrowingSink : ILogSink
    {
        public void Write(string line) => throw new IOException("disk full");

        public void Dispose()
        {
        }
    }
}
