using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class AppPathsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string AppDirectory => _temp.Combine("app");

    private string FakeFolder(Environment.SpecialFolder folder) => folder switch
    {
        Environment.SpecialFolder.ApplicationData => _temp.Combine("profile", "Roaming"),
        Environment.SpecialFolder.LocalApplicationData => _temp.Combine("profile", "Local"),
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    };

    [Fact]
    public void Standard_layout_uses_the_roaming_and_local_profile_folders()
    {
        Directory.CreateDirectory(AppDirectory);

        AppPaths paths = AppPaths.Resolve(AppDirectory, specialFolder: FakeFolder);

        Assert.Equal(AppDataMode.Standard, paths.Mode);
        Assert.Equal(_temp.Combine("profile", "Roaming", "SubFloat"), paths.SettingsDirectory);
        Assert.Equal(_temp.Combine("profile", "Roaming", "SubFloat", "settings.json"), paths.SettingsFile);
        Assert.Equal(_temp.Combine("profile", "Roaming", "SubFloat", "secrets.dat"), paths.SecretsFile);
        Assert.Equal(_temp.Combine("profile", "Local", "SubFloat", "models"), paths.ModelsDirectory);
        Assert.Equal(_temp.Combine("profile", "Local", "SubFloat", "history"), paths.HistoryDirectory);
        Assert.Equal(_temp.Combine("profile", "Local", "SubFloat", "logs"), paths.LogsDirectory);
    }

    [Fact]
    public void A_portable_flag_next_to_the_exe_moves_everything_into_data()
    {
        Directory.CreateDirectory(AppDirectory);
        File.WriteAllText(Path.Combine(AppDirectory, "portable.flag"), "");

        AppPaths paths = AppPaths.Resolve(AppDirectory, specialFolder: FakeFolder);

        string data = Path.Combine(AppDirectory, "data");
        Assert.Equal(AppDataMode.Portable, paths.Mode);
        Assert.Equal(data, paths.SettingsDirectory);
        Assert.Equal(Path.Combine(data, "settings.json"), paths.SettingsFile);
        Assert.Equal(Path.Combine(data, "secrets.dat"), paths.SecretsFile);
        Assert.Equal(Path.Combine(data, "models"), paths.ModelsDirectory);
        Assert.Equal(Path.Combine(data, "history"), paths.HistoryDirectory);
        Assert.Equal(Path.Combine(data, "logs"), paths.LogsDirectory);
    }

    [Fact]
    public void A_directory_named_like_the_flag_does_not_enable_portable_mode()
    {
        Directory.CreateDirectory(Path.Combine(AppDirectory, "portable.flag"));

        Assert.Equal(AppDataMode.Standard, AppPaths.Resolve(AppDirectory, specialFolder: FakeFolder).Mode);
    }

    [Fact]
    public void Data_dir_overrides_portable_and_standard()
    {
        Directory.CreateDirectory(AppDirectory);
        File.WriteAllText(Path.Combine(AppDirectory, "portable.flag"), "");
        string custom = _temp.Combine("custom");

        AppPaths paths = AppPaths.Resolve(AppDirectory, custom, FakeFolder);

        Assert.Equal(AppDataMode.Custom, paths.Mode);
        Assert.Equal(Path.Combine(custom, "settings.json"), paths.SettingsFile);
        Assert.Equal(Path.Combine(custom, "models"), paths.ModelsDirectory);
    }

    [Fact]
    public void A_relative_data_dir_is_made_absolute()
    {
        AppPaths paths = AppPaths.Resolve(AppDirectory, "relative-data", FakeFolder);

        Assert.True(Path.IsPathFullyQualified(paths.SettingsFile));
        Assert.Equal(Path.GetFullPath("relative-data"), paths.SettingsDirectory);
    }

    [Fact]
    public void Ensure_directories_creates_every_folder()
    {
        AppPaths paths = AppPaths.Resolve(AppDirectory, _temp.Combine("fresh"), FakeFolder);

        paths.EnsureDirectories();

        Assert.All(
            [paths.SettingsDirectory, paths.ModelsDirectory, paths.HistoryDirectory, paths.LogsDirectory],
            directory => Assert.True(Directory.Exists(directory), directory));
    }

    [Fact]
    public void An_unavailable_profile_folder_is_a_clear_error()
    {
        Directory.CreateDirectory(AppDirectory);

        var error = Assert.Throws<InvalidOperationException>(() => AppPaths.Resolve(AppDirectory, specialFolder: _ => ""));

        Assert.Contains("--data-dir", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(new[] { "--data-dir", "one" }, "one")]
    [InlineData(new[] { "--data-dir=two" }, "two")]
    [InlineData(new[] { "--demo", "fixture.wav", "--DATA-DIR", "three" }, "three")]
    [InlineData(new[] { "--data-dir", "first", "--data-dir", "last" }, "last")]
    [InlineData(new[] { "--demo", "fixture.wav" }, null)]
    [InlineData(new string[0], null)]
    public void Finds_the_data_dir_argument(string[] args, string? expected)
    {
        Assert.Equal(expected, AppPaths.FindDataDirArgument(args));
    }

    public static TheoryData<string[]> ArgumentsWithoutValue { get; } = new()
    {
        new[] { "--data-dir" },
        new[] { "--data-dir=" },
        new[] { "--data-dir", " " },
        new[] { "--data-dir", "--demo" },
    };

    [Theory]
    [MemberData(nameof(ArgumentsWithoutValue))]
    public void A_data_dir_argument_without_a_value_is_rejected(string[] args)
    {
        Assert.Throws<ArgumentException>(() => AppPaths.FindDataDirArgument(args));
    }
}
