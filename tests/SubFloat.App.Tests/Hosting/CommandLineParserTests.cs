using SubFloat.App.Hosting;
using Xunit;

namespace SubFloat.App.Tests.Hosting;

public sealed class CommandLineParserTests
{
    [Fact]
    public void No_arguments_runs_the_app_with_defaults()
    {
        CommandLineParseResult result = CommandLineParser.Parse([]);

        Assert.True(result.Succeeded);
        CommandLineOptions options = result.Options!;
        Assert.Equal(ShellCommand.Run, options.Command);
        Assert.Null(options.DataDir);
        Assert.False(options.Demo);
        Assert.Null(options.DemoSource);
        Assert.Empty(options.Unrecognized);
    }

    [Theory]
    [InlineData("--version", ShellCommand.Version)]
    [InlineData("--self-test", ShellCommand.SelfTest)]
    [InlineData("--probe-gpu", ShellCommand.ProbeGpu)]
    [InlineData("--SELF-TEST", ShellCommand.SelfTest)]
    public void Each_command_flag_selects_its_command(string flag, ShellCommand expected)
    {
        CommandLineParseResult result = CommandLineParser.Parse([flag]);

        Assert.True(result.Succeeded);
        Assert.Equal(expected, result.Options!.Command);
    }

    [Fact]
    public void Two_commands_at_once_are_rejected()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--version", "--self-test"]);

        Assert.False(result.Succeeded);
        Assert.Contains("--version", result.Error, StringComparison.Ordinal);
        Assert.Contains("--self-test", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Repeating_the_same_command_is_allowed()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--self-test", "--self-test"]);

        Assert.True(result.Succeeded);
        Assert.Equal(ShellCommand.SelfTest, result.Options!.Command);
    }

    [Theory]
    [InlineData("--version=yes")]
    [InlineData("--self-test=1")]
    [InlineData("--probe-gpu=")]
    public void A_command_flag_does_not_take_a_value(string arg)
    {
        CommandLineParseResult result = CommandLineParser.Parse([arg]);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void Data_dir_accepts_a_separate_value()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--data-dir", "sandbox"]);

        Assert.True(result.Succeeded);
        Assert.Equal("sandbox", result.Options!.DataDir);
    }

    [Fact]
    public void Data_dir_accepts_an_equals_value_and_the_last_one_wins()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--data-dir=first", "--Data-Dir", "second"]);

        Assert.True(result.Succeeded);
        Assert.Equal("second", result.Options!.DataDir);
    }

    [Theory]
    [InlineData("--data-dir")]
    [InlineData("--data-dir=")]
    [InlineData("--data-dir=  ")]
    public void Data_dir_without_a_value_is_an_error(string arg)
    {
        CommandLineParseResult result = CommandLineParser.Parse([arg]);

        Assert.False(result.Succeeded);
        Assert.Contains("--data-dir", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Data_dir_does_not_swallow_the_next_option()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--data-dir", "--self-test"]);

        Assert.False(result.Succeeded);
        Assert.Contains("--data-dir", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Demo_without_a_source_uses_the_built_in_one()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--demo"]);

        Assert.True(result.Succeeded);
        Assert.True(result.Options!.Demo);
        Assert.Null(result.Options.DemoSource);
        Assert.Equal(ShellCommand.Run, result.Options.Command);
    }

    [Fact]
    public void Demo_takes_the_following_non_option_argument_as_its_source()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--demo", "clip.wav", "--data-dir", "d"]);

        Assert.True(result.Succeeded);
        Assert.True(result.Options!.Demo);
        Assert.Equal("clip.wav", result.Options.DemoSource);
        Assert.Equal("d", result.Options.DataDir);
    }

    [Fact]
    public void Demo_followed_by_an_option_has_no_source()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--demo", "--data-dir", "d"]);

        Assert.True(result.Succeeded);
        Assert.True(result.Options!.Demo);
        Assert.Null(result.Options.DemoSource);
        Assert.Equal("d", result.Options.DataDir);
    }

    [Fact]
    public void Demo_accepts_an_equals_source()
    {
        CommandLineParseResult result = CommandLineParser.Parse(["--demo=clip.wav"]);

        Assert.True(result.Succeeded);
        Assert.Equal("clip.wav", result.Options!.DemoSource);
    }

    [Fact]
    public void Unknown_arguments_are_kept_for_the_log_and_do_not_fail_startup()
    {
        // Installer hooks and the OS can pass arguments the shell does not own.
        CommandLineParseResult result = CommandLineParser.Parse(["--some-installer-hook", "stray", "--self-test"]);

        Assert.True(result.Succeeded);
        Assert.Equal(ShellCommand.SelfTest, result.Options!.Command);
        Assert.Equal(["--some-installer-hook", "stray"], result.Options.Unrecognized);
    }

    [Fact]
    public void Options_do_not_render_argument_values_in_their_string_form()
    {
        CommandLineOptions options = CommandLineParser.Parse(["--data-dir", "private-folder", "--demo", "clip.wav"]).Options!;

        string text = options.ToString();

        Assert.DoesNotContain("private-folder", text, StringComparison.Ordinal);
        Assert.DoesNotContain("clip.wav", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Null_argument_list_is_rejected() =>
        Assert.Throws<ArgumentNullException>(() => CommandLineParser.Parse(null!));
}
