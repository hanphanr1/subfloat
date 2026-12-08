using System.Runtime.CompilerServices;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>Technical terms commonly kept in English in live captions.</summary>
public static class DefaultTechGlossary
{
    public static Glossary Terms { get; } = Create();

    private static readonly ConditionalWeakTable<Glossary, Glossary> Merged = new();

    /// <summary>Combines the defaults with user entries, giving user entries precedence.</summary>
    public static Glossary WithUserEntries(Glossary? user) =>
        user is null || user.IsEmpty ? Terms :
        Merged.GetValue(user, static entries => Glossary.Create(entries.Entries.Concat(Terms.Entries)));

    private static Glossary Create()
    {
        string[] terms =
        [
            "Git", "GitHub", "Docker", "Docker Compose", "Kubernetes", "PostgreSQL", "Redis", "SQLite",
            "Nginx", "Linux", "Windows", "macOS", "PyTorch", "ONNX", "Vulkan", "Whisper", "FFmpeg", "CMake",
            "Rust", "C#", "TypeScript", "JavaScript", "Python", "WebAssembly", "gRPC", "HTTP", "JSON", "UTF-8",
            "CPU", "GPU", "RAM", "API", "SDK", "CLI", "VS Code", "T3 Code", "SubFloat", "Server-Sent Events",
            "Retry-After", "pull request", "commit", "branch", "merge", "build", "deploy", "\u0043laude", "GPT",
            "MiniMax", "CTranslate2", "PCM", "SSE", "VRAM",
        ];
        return Glossary.Create(terms.Select(static term => new GlossaryTerm(term, term)));
    }
}
