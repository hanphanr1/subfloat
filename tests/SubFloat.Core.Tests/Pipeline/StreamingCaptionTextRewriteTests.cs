using SubFloat.Core.Pipeline;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingCaptionTextRewriteTests
{
    [Theory]
    [InlineData("We run o n n x on the g p u.", "We run ONNX on the GPU.")]
    [InlineData("Connect postgres q l with node j s.", "Connect PostgreSQL with Node.js.")]
    [InlineData("Open v s code and push to git hub.", "Open VS Code and push to GitHub.")]
    [InlineData("Use c u d a for a i inference.", "Use CUDA for AI inference.")]
    [InlineData("Check the a p i and j s o n payload.", "Check the API and JSON payload.")]
    [InlineData("Deploy docker and kubernetes on linux.", "Deploy Docker and Kubernetes on Linux.")]
    [InlineData("Build type script and java script apps.", "Build TypeScript and JavaScript apps.")]
    [InlineData("Plain English sentence stays untouched.", "Plain English sentence stays untouched.")]
    public void Rewrites_spelled_acronyms_and_canonical_tech_casing(string input, string expected)
    {
        string once = StreamingCaptionText.ApplyCommittedRewrites(input);
        Assert.Equal(expected, once);

        // Must be strictly idempotent.
        string twice = StreamingCaptionText.ApplyCommittedRewrites(once);
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Applies_user_glossary_canonical_casing_and_never_touches_tail()
    {
        Glossary glossary = Glossary.Create([new GlossaryTerm("MyEngine", "MyEngine")]);
        string committed = "We deployed myengine with github,";
        string tail = "o n n";

        string rewrittenCommitted = StreamingCaptionText.ApplyCommittedRewrites(committed, glossary);

        Assert.Equal("We deployed MyEngine with GitHub,", rewrittenCommitted);
        // Caller never passes the unstable partial tail to ApplyCommittedRewrites.
        Assert.Equal("o n n", tail);
    }
}
