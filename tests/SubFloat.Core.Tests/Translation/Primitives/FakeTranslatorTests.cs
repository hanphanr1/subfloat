using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class FakeTranslatorTests
{
    [Fact]
    public async Task TranslateAsync_ScriptsSourceRulesQueueAndSameLanguageSkip_AndRecordsCalls()
    {
        var clock = new ManualTimeProvider();
        var capabilities = new TranslatorCapabilities(
            TranslatorKind.Local,
            canAffordPartials: true,
            maxConcurrency: 1,
            measuredTokensPerSecond: 42.5);

        var translator = new FakeTranslator(capabilities, clock)
            .WhenSource("Hello", "Xin chào")
            .EnqueueResult(TranslationResult.Unavailable("Model busy."));

        Assert.Equal(capabilities, translator.Capabilities);

        TranslationResult r1 = await translator.TranslateAsync(new TranslationRequest("Hello", "en", "vi"), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        TranslationResult r2 = await translator.TranslateAsync(new TranslationRequest("Other", "en", "vi"), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromSeconds(1));
        TranslationResult r3 = await translator.TranslateAsync(new TranslationRequest("Xin chào", "vi", "vi"), TestContext.Current.CancellationToken);

        Assert.True(r1.IsSuccess);
        Assert.Equal("Xin chào", r1.Text);

        Assert.Equal(TranslationStatus.Unavailable, r2.Status);
        Assert.Equal("Model busy.", r2.Reason);

        Assert.Equal(TranslationStatus.SkippedSameLanguage, r3.Status);

        Assert.Equal(3, translator.CallCount);
        Assert.Equal(1, translator.Calls[0].SequenceNumber);
        Assert.Equal(2, translator.Calls[1].SequenceNumber);
        Assert.Equal(3, translator.Calls[2].SequenceNumber);
        Assert.Equal(TimeSpan.FromSeconds(1), translator.Calls[1].TimestampUtc - translator.Calls[0].TimestampUtc);
    }

    [Fact]
    public async Task TranslateAsync_WithTimeProviderDelay_CompletesOnlyWhenFakeClockAdvances()
    {
        var clock = new ManualTimeProvider();
        var translator = new FakeTranslator(timeProvider: clock)
            .WhenSource("Wait", "Chờ")
            .SetDelay(TimeSpan.FromMilliseconds(500));

        Task<TranslationResult> pending = translator.TranslateAsync(
            new TranslationRequest("Wait", "en", "vi"),
            TestContext.Current.CancellationToken).AsTask();

        Assert.False(pending.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(499));
        Assert.False(pending.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        TranslationResult result = await pending;

        Assert.True(result.IsSuccess);
        Assert.Equal("Chờ", result.Text);
    }

    [Fact]
    public async Task TranslateAsync_WithDelayGate_SupportsDeterministicPauseAndCancellation()
    {
        var enteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var translator = new FakeTranslator()
            .WhenSource("Partial line", "Dòng tạm")
            .SetDelayGate(async (_, ct) =>
            {
                enteredGate.TrySetResult();
                await releaseGate.Task.WaitAsync(ct);
            });

        using var cts = new CancellationTokenSource();
        Task<TranslationResult> pending = translator.TranslateAsync(
            new TranslationRequest("Partial line", "en", "vi", isPartial: true),
            cts.Token).AsTask();

        await enteredGate.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);

        Assert.Equal(1, translator.CallCount);
        Assert.True(translator.Calls[0].WasCancelled);
        Assert.Equal(TranslationStatus.Cancelled, translator.Calls[0].OutcomeStatus);
    }

    [Fact]
    public async Task TranslateAsync_ScriptedExceptionAndQueuedException_ThrowAndRecordUnavailable()
    {
        var translator = new FakeTranslator()
            .WhenSource("Boom", new InvalidOperationException("Simulated backend error."))
            .WhenSource("TransientFail", TranslationResult.FailedValidation("Bad output."))
            .EnqueueException(new TimeoutException("Simulated timeout."))
            .EnqueueResult(TranslationResult.Succeeded("Recovered."));

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await translator.TranslateAsync(new TranslationRequest("Boom", "en", "vi"), TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<TimeoutException>(
            async () => await translator.TranslateAsync(new TranslationRequest("Queued", "en", "vi"), TestContext.Current.CancellationToken));

        TranslationResult recovered = await translator.TranslateAsync(new TranslationRequest("Queued", "en", "vi"), TestContext.Current.CancellationToken);
        TranslationResult failedVal = await translator.TranslateAsync(new TranslationRequest("TransientFail", "en", "vi"), TestContext.Current.CancellationToken);

        Assert.True(recovered.IsSuccess);
        Assert.Equal("Recovered.", recovered.Text);
        Assert.Equal(TranslationStatus.ValidationFailed, failedVal.Status);

        Assert.Equal(4, translator.CallCount);
        Assert.Equal(TranslationStatus.Unavailable, translator.Calls[0].OutcomeStatus);
        Assert.Equal(TranslationStatus.Unavailable, translator.Calls[1].OutcomeStatus);
        Assert.Equal(TranslationStatus.Success, translator.Calls[2].OutcomeStatus);
        Assert.Equal(TranslationStatus.ValidationFailed, translator.Calls[3].OutcomeStatus);
    }

    [Fact]
    public async Task RecordedCalls_AreBoundedToMaxRecordedCalls()
    {
        var translator = new FakeTranslator(maxRecordedCalls: 3);
        Assert.Equal(3, translator.MaxRecordedCalls);
        for (int i = 1; i <= 5; i++)
        {
            await translator.TranslateAsync(new TranslationRequest($"Line {i}", "en", "vi"), TestContext.Current.CancellationToken);
        }

        Assert.Equal(5, translator.CallCount);
        Assert.Equal(3, translator.Calls.Count);
        Assert.Equal(3, translator.Calls[0].SequenceNumber);
        Assert.Equal(5, translator.Calls[2].SequenceNumber);
    }

    [Fact]
    public void RequestAndResult_ToString_NeverLeakTranscriptOrTranslationText()
    {
        var request = new TranslationRequest(
            "Sensitive spoken sentence 777",
            "en",
            "vi",
            contextFinals: ["Sensitive previous line 888"]);

        TranslationResult result = TranslationResult.Succeeded("Bản dịch nhạy cảm 999");

        Assert.DoesNotContain("777", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("888", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Sensitive", request.ToString(), StringComparison.Ordinal);

        Assert.DoesNotContain("999", result.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("nhạy cảm", result.ToString(), StringComparison.Ordinal);

        TranslationResult cancelled = TranslationResult.Cancelled();
        Assert.Equal(TranslationStatus.Cancelled, cancelled.Status);
        Assert.False(cancelled.IsSuccess);
        Assert.NotNull(cancelled.Reason);
    }

    [Fact]
    public void Capabilities_ValidatesBounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslatorCapabilities(TranslatorKind.Local, false, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslatorCapabilities(TranslatorKind.Remote, true, TranslatorCapabilities.MaxSupportedConcurrency + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslatorCapabilities(TranslatorKind.Local, false, 1, -1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslatorCapabilities(TranslatorKind.Local, false, 1, double.NaN));
    }
}
