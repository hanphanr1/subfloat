namespace SubFloat.Core.Settings;

public enum AppDataMode
{
    /// <summary>Settings in the roaming profile, models/history/logs in the local profile.</summary>
    Standard,

    /// <summary><c>portable.flag</c> next to the executable: everything under <c>.\data\</c>.</summary>
    Portable,

    /// <summary><c>--data-dir</c> given: everything under that folder.</summary>
    Custom,
}

/// <summary>
/// Where SubFloat keeps its files (SPEC §4.8). Standard: <c>%AppData%\SubFloat\settings.json</c> and
/// <c>%LocalAppData%\SubFloat\{models,history,logs}</c>. A portable flag or <c>--data-dir</c> puts all of it in one folder.
/// </summary>
public sealed record AppPaths
{
    public const string AppFolderName = "SubFloat";
    public const string PortableFlagFileName = "portable.flag";
    public const string PortableDataFolderName = "data";
    public const string DataDirArgument = "--data-dir";

    private AppPaths(AppDataMode mode, string settingsDirectory, string localDirectory)
    {
        Mode = mode;
        SettingsDirectory = settingsDirectory;
        SettingsFile = Path.Combine(settingsDirectory, "settings.json");
        SecretsFile = Path.Combine(settingsDirectory, "secrets.dat");
        ModelsDirectory = Path.Combine(localDirectory, "models");
        HistoryDirectory = Path.Combine(localDirectory, "history");
        LogsDirectory = Path.Combine(localDirectory, "logs");
    }

    public AppDataMode Mode { get; }

    public string SettingsDirectory { get; }

    public string SettingsFile { get; }

    /// <summary>Encrypted secret store file, kept apart from <see cref="SettingsFile"/>.</summary>
    public string SecretsFile { get; }

    public string ModelsDirectory { get; }

    public string HistoryDirectory { get; }

    public string LogsDirectory { get; }

    /// <param name="applicationDirectory">Folder of the executable (where <c>portable.flag</c> is looked for).</param>
    /// <param name="dataDirOverride">Value of <c>--data-dir</c>; relative paths resolve against the current directory.</param>
    /// <param name="specialFolder">Profile folder lookup; tests replace it.</param>
    /// <exception cref="InvalidOperationException">Standard mode and the profile folders are unavailable.</exception>
    public static AppPaths Resolve(
        string applicationDirectory,
        string? dataDirOverride = null,
        Func<Environment.SpecialFolder, string>? specialFolder = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);

        if (!string.IsNullOrWhiteSpace(dataDirOverride))
        {
            string root = Path.GetFullPath(dataDirOverride);
            return new AppPaths(AppDataMode.Custom, root, root);
        }

        string appDirectory = Path.GetFullPath(applicationDirectory);
        if (File.Exists(Path.Combine(appDirectory, PortableFlagFileName)))
        {
            string root = Path.Combine(appDirectory, PortableDataFolderName);
            return new AppPaths(AppDataMode.Portable, root, root);
        }

        specialFolder ??= Environment.GetFolderPath;
        string roaming = ProfileFolder(specialFolder, Environment.SpecialFolder.ApplicationData);
        string local = ProfileFolder(specialFolder, Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(AppDataMode.Standard, Path.Combine(roaming, AppFolderName), Path.Combine(local, AppFolderName));
    }

    /// <summary>
    /// The value of the last <c>--data-dir &lt;path&gt;</c> or <c>--data-dir=&lt;path&gt;</c> (name compared ignoring case), or <c>null</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The option is present without a value.</exception>
    public static string? FindDataDirArgument(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? found = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            string? value;
            if (string.Equals(arg, DataDirArgument, StringComparison.OrdinalIgnoreCase))
            {
                value = i + 1 < args.Count ? args[++i] : null;
            }
            else if (arg.StartsWith(DataDirArgument + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = arg[(DataDirArgument.Length + 1)..];
            }
            else
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"{DataDirArgument} needs a folder path.", nameof(args));
            }

            found = value;
        }

        return found;
    }

    /// <summary>Creates every folder that does not exist yet.</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(SettingsDirectory);
        Directory.CreateDirectory(ModelsDirectory);
        Directory.CreateDirectory(HistoryDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }

    private static string ProfileFolder(Func<Environment.SpecialFolder, string> specialFolder, Environment.SpecialFolder folder)
    {
        string path = specialFolder(folder);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException(
                $"The user profile folder '{folder}' is not available. Start with {DataDirArgument} <folder> or use the portable build.");
        }

        return path;
    }
}
