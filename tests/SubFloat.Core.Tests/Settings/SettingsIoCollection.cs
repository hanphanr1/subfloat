using Xunit;

namespace SubFloat.Core.Tests.Settings;

/// <summary>
/// The settings store tests do heavy, fsync-bound file I/O and race several threads on purpose. Running them on their
/// own, after the parallel tests, keeps them from disturbing timing- and allocation-sensitive tests elsewhere.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SettingsIoCollection
{
    public const string Name = "Settings file I/O";
}
