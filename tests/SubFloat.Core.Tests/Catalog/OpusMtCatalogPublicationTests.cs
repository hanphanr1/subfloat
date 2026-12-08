using System.Text.RegularExpressions;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Offline guards for the Opus-MT CTranslate2 int8 packs published as immutable GitHub Release assets on
/// <c>hanphanr1/subfloat-models</c>: the five light packs of release <c>models-opus-mt-v1</c> and the enhanced
/// <c>opus-mt-tc-big-en-vi</c> pack of release <c>models-opus-mt-v2</c>. Expected sizes and digests mirror the
/// release <c>MANIFEST.json</c> files so an accidental catalog edit fails here instead of at a user's download.
/// </summary>
public sealed partial class OpusMtCatalogPublicationTests
{
    internal const string ReleaseDownloadPrefix =
        "https://github.com/hanphanr1/subfloat-models/releases/download/models-opus-mt-v1/";

    internal const string EnhancedReleaseDownloadPrefix =
        "https://github.com/hanphanr1/subfloat-models/releases/download/models-opus-mt-v2/";

    internal static readonly string[] RequiredPackFiles =
    [
        "config.json",
        "model.bin",
        "shared_vocabulary.json",
        "source.spm",
        "target.spm",
    ];

    private static readonly (string PackId, string Name, long Bytes, string Sha256)[] ExpectedReleaseAssets =
    [
        // opus-mt-en-vi @ 989c9fb9ec63987901022baf0182dcec3e149be6
        ("opus-mt-en-vi", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-en-vi", "model.bin", 73_683_315L, "1d18bc1c4fa11ac7535cf62e9e4cf2fc437666368e9c2e15263fee0dea101b26"),
        ("opus-mt-en-vi", "shared_vocabulary.json", 935_068L, "5f2a279e57b170f567fb605bd44fb40f8ed22f73a06648eefa9b877831e95a3e"),
        ("opus-mt-en-vi", "source.spm", 808_612L, "fdd9ab486ca8ea060967105e30db7d8928729c78a67448711d2dd7c3153b37cd"),
        ("opus-mt-en-vi", "target.spm", 756_198L, "fb8ad63c818f073c246952c91b2cb1f16aa30728bf51b5c179b8481bc0e20bb5"),

        // opus-mt-tc-big-en-vi @ Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav aec137963e3ab577a43692b5f0ebbefa285898c3
        ("opus-mt-tc-big-en-vi", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-tc-big-en-vi", "model.bin", 241_076_707L, "08aead1e2cb5ef7bf638d7cd652fa9d87555b69928acc16081ff484c61d8281d"),
        ("opus-mt-tc-big-en-vi", "shared_vocabulary.json", 1_330_901L, "300956372650967f42f1d77fb4b8d5ebfd768735f583ae2e0c37407299a21862"),
        ("opus-mt-tc-big-en-vi", "source.spm", 803_648L, "42cc250d301ef587fcb7af9c7c5d4651ccb4f9a69deb0ebcc29f9e55e3bb8ca6"),
        ("opus-mt-tc-big-en-vi", "target.spm", 888_156L, "cb53816a56d71f4a8b3ccf5f3e6ada62b1107acae9c90b7b4c792108a9bc520e"),

        // opus-mt-vi-en @ c8d2853e77f5fae31124d993e0b35176b1c8914e
        ("opus-mt-vi-en", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-vi-en", "model.bin", 73_711_395L, "5e2c12db02a70df47266bda2bec237a05cbbadc02e636d59603647d05b5ec379"),
        ("opus-mt-vi-en", "shared_vocabulary.json", 936_003L, "1a261fb75cbe05d3f184b74199aecb8c764859d1324dd3203f080f3c181b4db5"),
        ("opus-mt-vi-en", "source.spm", 756_168L, "9deb4f9e7bebd3876f4bf238a9eb52f2f95a1fba2210a4a8239167c55c15e67d"),
        ("opus-mt-vi-en", "target.spm", 808_853L, "629182070d11db929990c603779345a11743b749f6586f224829303fa979c138"),

        // opus-mt-ja-en @ 0770961a39ba6bd66305b149c3f4110bcafca2e6
        ("opus-mt-ja-en", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-ja-en", "model.bin", 77_339_435L, "94ea549b9aaca8b4899d8406f8323c1c558874534ba629659af9874c63bbdf63"),
        ("opus-mt-ja-en", "shared_vocabulary.json", 1_208_862L, "c6e7f9988e5fe15c59ed331ce2d7c3dd551e70add8efc09f839f5a48168da4d6"),
        ("opus-mt-ja-en", "source.spm", 781_853L, "d0b5c3b10b5959f056ff2c86e2f2356129242ff1fc72d3a4a34d6a8c0eee4e57"),
        ("opus-mt-ja-en", "target.spm", 801_883L, "35d89c704e270d441fade716a3931d49c43179400682edcca7f180694982a2f6"),

        // opus-mt-ko-en @ e42d1f41b66194e6d10512f8a27bebc1f4f5097e
        ("opus-mt-ko-en", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-ko-en", "model.bin", 79_567_635L, "777822da53524112be3b198dfbe59026d4de04f68175d1ba1ddfd9d0361c4cca"),
        ("opus-mt-ko-en", "shared_vocabulary.json", 1_405_962L, "598510ee69f4cbdaeed42f5a583f0a1260b175199a277ef79b2504ffac1565de"),
        ("opus-mt-ko-en", "source.spm", 841_805L, "c9496f7c2be9aecb84c751ae9f35a875915dde8e3892f652a5c76811ab2a0f49"),
        ("opus-mt-ko-en", "target.spm", 813_126L, "f1531ac8576fe64267dfca0dc33950a6e9a2d3fd9e05346558ad7ea5ee0e65bf"),

        // opus-mt-zh-en @ cf109095479db38d6df799875e34039d4938aaa6
        ("opus-mt-zh-en", "config.json", 223L, "8f6496adfc930cbfecbe8281112197705c488fab47d34b4829b06d7f478909af"),
        ("opus-mt-zh-en", "model.bin", 79_567_635L, "e4955858cae9542bef37424a9b79720e3db2f32501fe62264c0cd3eac6319777"),
        ("opus-mt-zh-en", "shared_vocabulary.json", 1_303_998L, "acbf13516c56af2bb78ebdb770c2e4648fd8232ddd17af75298119cbfa7ee33d"),
        ("opus-mt-zh-en", "source.spm", 804_677L, "e27a3a1b539f4959ec72ea60e453f49156289f95d4e6000b29332efc45616203"),
        ("opus-mt-zh-en", "target.spm", 806_530L, "6a881f4717cd7265f53fea54fd3dc689c767c05338fac7a4590f3088cb2d7855"),
    ];

    public static TheoryData<string, string, string, string> OpusMtPacks => new()
    {
        { "opus-mt-en-vi", "en-vi", "Apache-2.0", "989c9fb9ec63987901022baf0182dcec3e149be6" },
        { "opus-mt-vi-en", "vi-en", "Apache-2.0", "c8d2853e77f5fae31124d993e0b35176b1c8914e" },
        { "opus-mt-ja-en", "ja-en", "Apache-2.0", "0770961a39ba6bd66305b149c3f4110bcafca2e6" },
        { "opus-mt-ko-en", "ko-en", "Apache-2.0", "e42d1f41b66194e6d10512f8a27bebc1f4f5097e" },
        { "opus-mt-zh-en", "zh-en", "CC-BY-4.0", "cf109095479db38d6df799875e34039d4938aaa6" },
    };

    [Theory]
    [MemberData(nameof(OpusMtPacks))]
    public void Embedded_opus_mt_pack_is_published_with_pinned_models_opus_mt_v1_release_assets(
        string packId,
        string pair,
        string licence,
        string upstreamRevision)
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired(packId);

        Assert.Equal(ModelRole.Translation, entry.Role);
        Assert.Equal(ModelPublicationState.Published, entry.PublicationState);
        Assert.True(entry.IsPublished);
        Assert.True(entry.IsMultiFile);
        Assert.Empty(ModelCatalogValidator.ValidateEntry(entry));

        // Multi-file packs never carry legacy single-file fields.
        Assert.Equal(string.Empty, entry.FileName);
        Assert.Equal(string.Empty, entry.DownloadUrl);
        Assert.Equal(string.Empty, entry.Sha256);
        Assert.Equal(0L, entry.Bytes);

        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        Assert.Equal(RequiredPackFiles, files.Select(f => f.Name).ToArray());

        long expectedTotal = 0;
        foreach (ModelCatalogFile file in files)
        {
            Assert.Equal($"{ReleaseDownloadPrefix}{packId}--{file.Name}", file.DownloadUrl);
            Assert.True(Uri.TryCreate(file.DownloadUrl, UriKind.Absolute, out Uri? uri));
            Assert.Equal(Uri.UriSchemeHttps, uri.Scheme);
            Assert.Equal("github.com", uri.Host);
            Assert.Empty(uri.Query);
            Assert.Empty(uri.Fragment);
            Assert.DoesNotContain("/releases/latest/", file.DownloadUrl, StringComparison.OrdinalIgnoreCase);
            Assert.Matches(LowerHexSha256Regex(), file.Sha256);
            Assert.True(file.Bytes > 0);
            expectedTotal += file.Bytes;
        }

        Assert.True(entry.TotalBytes > 0);
        Assert.Equal(expectedTotal, entry.TotalBytes);

        Assert.Equal(licence, entry.Licence);
        Assert.Equal($"https://spdx.org/licenses/{licence}.html", entry.LicenceUrl);
        Assert.Equal(
            $"Helsinki-NLP OPUS-MT {pair} ({licence}), Language Technology Research Group at the University of Helsinki",
            entry.Attribution);

        Assert.Equal($"Helsinki-NLP/opus-mt-{pair}@{upstreamRevision}", entry.UpstreamSource);
        Assert.NotNull(entry.ConversionNote);
        Assert.Contains("CTranslate2 4.9.2", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains("int8", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains("models-opus-mt-v1", entry.ConversionNote, StringComparison.Ordinal);
        Assert.DoesNotContain("awaiting", entry.ConversionNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Embedded_opus_mt_pack_files_match_hosted_release_manifest_exactly()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        (string PackId, string Name, long Bytes, string Sha256)[] actual = catalog.Entries
            .Where(e => e.Id.StartsWith("opus-mt-", StringComparison.Ordinal))
            .SelectMany(e => e.GetFiles().Select(f => (e.Id, f.Name, f.Bytes, f.Sha256)))
            .ToArray();

        Assert.Equal(30, ExpectedReleaseAssets.Length);
        Assert.Equal(ExpectedReleaseAssets, actual);
    }

    [Fact]
    public void Enhanced_en_vi_pack_is_published_unpruned_from_upstream_tc_bible_big_on_models_opus_mt_v2()
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired("opus-mt-tc-big-en-vi");

        Assert.Equal(ModelRole.Translation, entry.Role);
        Assert.Equal(ModelPublicationState.Published, entry.PublicationState);
        Assert.True(entry.IsMultiFile);
        Assert.False(entry.IsDefault);
        Assert.Empty(ModelCatalogValidator.ValidateEntry(entry));

        IReadOnlyList<ModelCatalogFile> files = entry.GetFiles();
        Assert.Equal(RequiredPackFiles, files.Select(f => f.Name).ToArray());
        foreach (ModelCatalogFile file in files)
        {
            Assert.Equal($"{EnhancedReleaseDownloadPrefix}opus-mt-tc-big-en-vi--{file.Name}", file.DownloadUrl);
            Assert.Matches(LowerHexSha256Regex(), file.Sha256);
        }

        Assert.Equal(244_099_635L, entry.TotalBytes);
        Assert.Equal("Apache-2.0", entry.Licence);
        Assert.Equal("https://spdx.org/licenses/Apache-2.0.html", entry.LicenceUrl);
        Assert.Contains("University of Helsinki", entry.Attribution, StringComparison.Ordinal);
        Assert.Contains("HPLT", entry.Attribution, StringComparison.Ordinal);

        // Upstream Helsinki-NLP checkpoint at a pinned commit, never a third-party repack.
        Assert.Equal(
            "Helsinki-NLP/opus-mt-tc-bible-big-deu_eng_fra_por_spa-aav@aec137963e3ab577a43692b5f0ebbefa285898c3",
            entry.UpstreamSource);
        Assert.NotNull(entry.ConversionNote);
        Assert.Contains("CTranslate2 4.9.2", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains("int8", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains("unpruned", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains(">>vie<<", entry.ConversionNote, StringComparison.Ordinal);
        Assert.Contains("models-opus-mt-v2", entry.ConversionNote, StringComparison.Ordinal);
    }

    [Fact]
    public void Opus_mt_en_vi_is_the_only_default_translation_pack()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        ModelCatalogEntry? defaultTranslation = catalog.GetDefault(ModelRole.Translation);
        Assert.NotNull(defaultTranslation);
        Assert.Equal("opus-mt-en-vi", defaultTranslation.Id);

        string[] translationDefaults = catalog.GetByRole(ModelRole.Translation)
            .Where(e => e.IsDefault)
            .Select(e => e.Id)
            .ToArray();
        Assert.Equal(["opus-mt-en-vi"], translationDefaults);
    }

    [GeneratedRegex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex LowerHexSha256Regex();
}
