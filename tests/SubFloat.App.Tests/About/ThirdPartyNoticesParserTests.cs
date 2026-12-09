using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using SubFloat.App.Features.About;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.App.Tests.About;

public sealed class ThirdPartyNoticesParserTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "subfloat-about-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Real_notices_file_parses_packages_native_libs_fonts_datasets_and_full_licences()
    {
        string noticesPath = FindRepoNoticesFile();
        var provider = new FileThirdPartyNoticesProvider(Path.GetDirectoryName(noticesPath)!);

        NoticesLoadResult result = provider.Load();

        Assert.Equal(NoticesLoadState.Loaded, result.State);
        Assert.NotNull(result.Document);
        ThirdPartyNoticesDocument doc = result.Document!;

        Assert.Contains(doc.Packages, p => p.Name == "CommunityToolkit.Mvvm" && p.Licence == "MIT" && !string.IsNullOrWhiteSpace(p.Url));
        Assert.Contains(doc.Packages, p => p.Name == "WPF-UI" && p.Licence == "MIT");
        Assert.Contains(doc.Packages, p => p.Name == "H.NotifyIcon.Wpf" && p.Licence == "MIT");
        Assert.Contains(doc.Packages, p => p.Name == "NAudio" && p.Licence == "MIT");
        Assert.Contains(doc.Packages, p => p.Name == "Whisper.net" && p.Licence == "MIT");
        Assert.Contains(doc.Packages, p => p.Name == "Velopack" && p.Licence == "MIT");
        Assert.Contains(doc.Packages, p => p.Name == "Microsoft.Extensions.Hosting" && p.Licence == "MIT");
        Assert.DoesNotContain(doc.Packages, p => p.Category == NoticeCategory.ToolingPackage);
        Assert.DoesNotContain(doc.Packages, p => p.Name == "xunit.v3");
        Assert.DoesNotContain(doc.Packages, p => p.Name == "FlaUI.Core");

        Assert.Contains(doc.ToolingPackages, p => p.Name == "xunit.v3" && p.Licence == "Apache-2.0");
        Assert.Contains(doc.ToolingPackages, p => p.Name == "FlaUI.Core" && p.Licence == "MIT");

        Assert.Contains(doc.NativeLibraries, n => n.Name == "CTranslate2" && n.Licence == "MIT");
        Assert.Contains(doc.NativeLibraries, n => n.Name == "SentencePiece" && n.Licence == "Apache-2.0");
        Assert.Contains(doc.NativeLibraries, n => n.Name.StartsWith("oneDNN", StringComparison.Ordinal) && n.Licence == "Apache-2.0");
        Assert.Contains(doc.NativeLibraries, n => n.Name.StartsWith("Xbyak", StringComparison.Ordinal) && n.Licence == "BSD-3-Clause");
        Assert.Contains(doc.NativeLibraries, n => n.Name.StartsWith("cpu_features", StringComparison.Ordinal) && n.Licence == "Apache-2.0");
        Assert.DoesNotContain(doc.NativeLibraries, n => n.Name.StartsWith("cpuinfo", StringComparison.Ordinal));
        Assert.Contains(doc.NativeLibraries, n => n.Name.Contains("Protocol Buffers", StringComparison.Ordinal) && n.Licence == "BSD-3-Clause");

        Assert.Contains(doc.Fonts, f => f.Name == "Be Vietnam Pro" && f.Licence.Contains("OFL", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(doc.Datasets, d => d.Name == "VAIS-1000" && d.Licence.Contains("CC BY 4.0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(doc.Datasets, d => d.Name == "Hi-Fi TTS" && d.Licence.Contains("CC BY 4.0", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(doc.Datasets, d => d.Name == "LJ Speech Dataset" && d.Licence.Contains("Public Domain", StringComparison.OrdinalIgnoreCase));

        Assert.Contains("Permission is hereby granted, free of charge", doc.FullLicenceTexts, StringComparison.Ordinal);
        Assert.Contains("Version 2.0, January 2004", doc.FullLicenceTexts, StringComparison.Ordinal);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", doc.FullLicenceTexts, StringComparison.Ordinal);
        Assert.Contains("BSD 2-Clause License", doc.FullLicenceTexts, StringComparison.Ordinal);
        Assert.Contains("BSD 3-Clause License", doc.FullLicenceTexts, StringComparison.Ordinal);

        // Every catalog model must also be referenced in THIRD_PARTY_NOTICES.md.
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        foreach (ModelCatalogEntry model in catalog.Entries)
        {
            Assert.Contains(model.Id, doc.RawText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(model.Licence, doc.RawText, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Missing_notices_file_returns_missing_state_without_throwing()
    {
        Directory.CreateDirectory(_tempDir);
        var provider = new FileThirdPartyNoticesProvider(_tempDir, searchParentDirectories: false);

        NoticesLoadResult result = provider.Load();

        Assert.Equal(NoticesLoadState.Missing, result.State);
        Assert.Null(result.Document);
    }

    [Fact]
    public void Oversized_notices_file_is_rejected_by_byte_bound()
    {
        Directory.CreateDirectory(_tempDir);
        string path = Path.Combine(_tempDir, FileThirdPartyNoticesProvider.NoticesFileName);
        byte[] oversized = new byte[ThirdPartyNoticesParser.MaxNoticesBytes + 128];
        Array.Fill(oversized, (byte)'a');
        File.WriteAllBytes(path, oversized);

        var provider = new FileThirdPartyNoticesProvider(_tempDir, searchParentDirectories: false);
        NoticesLoadResult result = provider.Load();

        Assert.Equal(NoticesLoadState.Error, result.State);
        Assert.Null(result.Document);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void Parser_handles_markdown_links_and_ignores_malformed_rows()
    {
        const string sample = """
            # Third-party notices

            ## Shipped NuGet packages
            | Package | Version | Licence | Copyright / Authors | Source |
            |---|---|---|---|---|
            | `Sample.Pkg` | 1.2.3 | MIT | Copyright Sample | https://example.com/pkg |
            | broken row without enough columns |
            | `EmptyLicence.Pkg` | 1.0.0 |  | Someone | https://example.com/none |

            ## Native library `subfloat_ct2`
            | Project | Version | Licence | Copyright |
            |---|---|---|---|
            | [NativeLib](https://example.com/native) | 2.0.0 | BSD-2-Clause | Copyright Native |

            ## Bundled fonts
            | Font | Version | Licence | Copyright / Provenance | Source |
            |---|---|---|---|---|
            | `TestFont` | 1.0 | SIL OFL 1.1 | Copyright Font Authors | https://example.com/font |

            ## Voice dataset attributions
            | Dataset | Voice / Scope | Licence | Attribution | Source |
            |---|---|---|---|---|
            | `SampleVoice` | test | CC BY 4.0 | Sample Attribution | https://example.com/voice |

            ## Full licence texts
            MIT License text here.
            """;

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(sample));
        ThirdPartyNoticesDocument doc = ThirdPartyNoticesParser.ParseStream(ms);

        ThirdPartyNoticeEntry pkg = Assert.Single(doc.Packages);
        Assert.Equal("Sample.Pkg", pkg.Name);
        Assert.Equal("1.2.3", pkg.Version);
        Assert.Equal("MIT", pkg.Licence);
        Assert.Equal("https://example.com/pkg", pkg.Url);

        ThirdPartyNoticeEntry native = Assert.Single(doc.NativeLibraries);
        Assert.Equal("NativeLib", native.Name);
        Assert.Equal("https://example.com/native", native.Url);
        Assert.Equal("BSD-2-Clause", native.Licence);

        ThirdPartyNoticeEntry font = Assert.Single(doc.Fonts);
        Assert.Equal("TestFont", font.Name);

        ThirdPartyNoticeEntry dataset = Assert.Single(doc.Datasets);
        Assert.Equal("SampleVoice", dataset.Name);

        Assert.Contains("MIT License text here.", doc.FullLicenceTexts, StringComparison.Ordinal);
    }

    [Fact]
    public void Parser_caps_columns_on_pathological_pipe_heavy_line()
    {
        string header = "## Shipped NuGet packages\n";
        string pipes = new('|', ThirdPartyNoticesParser.MaxNoticesBytes - header.Length);
        ThirdPartyNoticesDocument doc = ThirdPartyNoticesParser.Parse(header + pipes);

        Assert.Empty(doc.Packages);
    }

    private static string FindRepoNoticesFile([CallerFilePath] string callerPath = "")
    {
        foreach (string? root in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory(),
                     Path.GetDirectoryName(callerPath),
                 })
        {
            string? dir = root;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, FileThirdPartyNoticesProvider.NoticesFileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                string? parent = Directory.GetParent(dir)?.FullName;
                if (string.Equals(parent, dir, StringComparison.Ordinal))
                {
                    break;
                }

                dir = parent;
            }
        }

        throw new FileNotFoundException("Could not locate THIRD_PARTY_NOTICES.md from test directory.");
    }
}
