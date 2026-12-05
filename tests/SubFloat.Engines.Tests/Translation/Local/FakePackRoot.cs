namespace SubFloat.Engines.Tests.Translation.Local;

/// <summary>Temporary pack root with placeholder pack directories (file names only; no weights).</summary>
internal sealed class FakePackRoot : IDisposable
{
    public FakePackRoot(params string[] packIds)
    {
        Root = Path.Combine(Path.GetTempPath(), "subfloat-opusmt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        foreach (string packId in packIds)
        {
            Add(packId);
        }
    }

    public string Root { get; }

    public static FakePackRoot All() =>
        new("opus-mt-en-vi", "opus-mt-vi-en", "opus-mt-ja-en", "opus-mt-ko-en", "opus-mt-zh-en");

    public void Add(string packId)
    {
        string dir = Path.Combine(Root, packId);
        Directory.CreateDirectory(dir);
        foreach (string file in new[] { "model.bin", "config.json", "shared_vocabulary.json", "source.spm", "target.spm" })
        {
            File.WriteAllText(Path.Combine(dir, file), "placeholder");
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
