using SubFloat.App.Infrastructure.Logging;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure;

public sealed class LogRedactorTests
{
    // Built at run time so no key-shaped literal is committed.
    internal static readonly string FakeKey = "sk-" + new string('Q', 20) + "7f3a9c";

    [Fact]
    public void Plain_text_is_unchanged()
    {
        const string text = "Model opus-mt-ct2-int8 loaded in 412 ms from the cache.";

        Assert.Equal(text, new LogRedactor().Redact(text));
    }

    [Fact]
    public void A_provider_style_key_is_redacted()
    {
        string redacted = new LogRedactor().Redact($"request failed for key {FakeKey} at endpoint");

        Assert.DoesNotContain(FakeKey, redacted, StringComparison.Ordinal);
        Assert.Contains("request failed for key", redacted, StringComparison.Ordinal);
        Assert.Contains(LogRedactor.Mask, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Authorization: Bearer abc.DEF-123_xyz", "abc.DEF-123_xyz")]
    [InlineData("authorization=Basic dXNlcjpwYXNz", "dXNlcjpwYXNz")]
    [InlineData("api_key=hunter2hunter2", "hunter2hunter2")]
    [InlineData("apiKey: \"value-with-dash\"", "value-with-dash")]
    [InlineData("{\"api-key\":\"json-secret-1\"}", "json-secret-1")]
    [InlineData("access_token=tok123456", "tok123456")]
    [InlineData("password = 'pw-pw-pw'", "pw-pw-pw")]
    [InlineData("client_secret=cs_abcdef", "cs_abcdef")]
    [InlineData("https://host.example/v1?key=urlsecret99&x=1", "urlsecret99")]
    public void Named_credentials_are_redacted(string text, string secret)
    {
        string redacted = new LogRedactor().Redact(text);

        Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains(LogRedactor.Mask, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void A_registered_secret_of_any_shape_is_redacted()
    {
        var redactor = new LogRedactor();
        redactor.RegisterSecret("plainword42");

        Assert.Equal($"value {LogRedactor.Mask} end", redactor.Redact("value plainword42 end"));
    }

    [Fact]
    public void A_registered_secret_that_contains_a_shorter_registered_one_is_redacted_whole()
    {
        var redactor = new LogRedactor();
        redactor.RegisterSecret("plainword42");
        redactor.RegisterSecret("plainword42-and-more");

        Assert.Equal($"value {LogRedactor.Mask} end", redactor.Redact("value plainword42-and-more end"));
        Assert.Equal($"value {LogRedactor.Mask} end", redactor.Redact("value plainword42 end"));
    }

    [Fact]
    public void Eviction_still_drops_the_oldest_registered_secret_whatever_its_length()
    {
        var redactor = new LogRedactor();
        redactor.RegisterSecret("oldest-and-much-longer-than-the-rest");
        for (int i = 0; i < LogRedactor.MaxRegisteredSecrets; i++)
        {
            redactor.RegisterSecret($"newer{i:D3}");
        }

        Assert.Equal(LogRedactor.MaxRegisteredSecrets, redactor.RegisteredCount);
        Assert.Equal("oldest-and-much-longer-than-the-rest", redactor.Redact("oldest-and-much-longer-than-the-rest"));
        Assert.Equal(LogRedactor.Mask, redactor.Redact("newer000"));
    }

    [Fact]
    public void Very_short_registered_values_are_ignored_to_avoid_masking_ordinary_words()
    {
        var redactor = new LogRedactor();
        redactor.RegisterSecret("abc");

        Assert.Equal("abc", redactor.Redact("abc"));
    }

    [Fact]
    public void The_registered_secret_list_is_bounded()
    {
        var redactor = new LogRedactor();
        for (int i = 0; i < LogRedactor.MaxRegisteredSecrets + 10; i++)
        {
            redactor.RegisterSecret($"registered-secret-{i:D3}");
        }

        Assert.Equal(LogRedactor.MaxRegisteredSecrets, redactor.RegisteredCount);
        // The newest ones are kept.
        string last = $"registered-secret-{LogRedactor.MaxRegisteredSecrets + 9:D3}";
        Assert.DoesNotContain(last, redactor.Redact(last), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ApiKey", true)]
    [InlineData("apiKey", true)]
    [InlineData("Token", true)]
    [InlineData("AccessToken", true)]
    [InlineData("Password", true)]
    [InlineData("Secret", true)]
    [InlineData("Authorization", true)]
    [InlineData("Model", false)]
    [InlineData("ElapsedMs", false)]
    [InlineData("Keyboard", false)]
    [InlineData("TokenCount", false)]
    public void Field_names_that_hold_credentials_are_recognised(string name, bool expected) =>
        Assert.Equal(expected, LogRedactor.IsSecretFieldName(name));

    [Fact]
    public void Null_and_empty_input_return_empty()
    {
        Assert.Equal(string.Empty, new LogRedactor().Redact(null));
        Assert.Equal(string.Empty, new LogRedactor().Redact(string.Empty));
    }
}
