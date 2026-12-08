using System.Text.RegularExpressions;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed partial class ModelCatalogTests
{
    private const string ValidSha256 = "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21";

    [Fact]
    public void Embedded_catalog_loads_and_validates_all_entries()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        Assert.NotEmpty(catalog.Entries);
        Assert.Equal(19, catalog.Entries.Count);

        ModelCatalogEntry? defaultAsr = catalog.GetDefault(ModelRole.Asr);
        Assert.NotNull(defaultAsr);
        Assert.Equal("whisper-small-q5_1", defaultAsr.Id);

        // Default translation pack is the published opus-mt-en-vi CTranslate2 int8 pack.
        ModelCatalogEntry? defaultTranslation = catalog.GetDefault(ModelRole.Translation);
        Assert.NotNull(defaultTranslation);
        Assert.Equal("opus-mt-en-vi", defaultTranslation.Id);
        Assert.True(defaultTranslation.IsMultiFile);

        Assert.NotNull(catalog.FindById("whisper-tiny"));
        Assert.NotNull(catalog.FindById("whisper-base"));
        Assert.NotNull(catalog.FindById("whisper-small-q5_1"));
        Assert.NotNull(catalog.FindById("whisper-small-q8_0"));
        Assert.NotNull(catalog.FindById("whisper-small"));
        Assert.NotNull(catalog.FindById("whisper-large-v3-turbo-q5"));
        Assert.NotNull(catalog.FindById("whisper-tiny.en-q5_1"));
        Assert.NotNull(catalog.FindById("whisper-base.en-q5_1"));
        Assert.NotNull(catalog.FindById("whisper-small.en-q5_1"));
        Assert.NotNull(catalog.FindById("sherpa-zipformer-en-giga-int8"));
        Assert.NotNull(catalog.FindById("sherpa-zipformer-en-int8"));
        Assert.NotNull(catalog.FindById("sherpa-online-punct-en"));
        Assert.NotNull(catalog.FindById("opus-mt-en-vi"));
        Assert.NotNull(catalog.FindById("opus-mt-vi-en"));
        Assert.NotNull(catalog.FindById("opus-mt-ja-en"));
        Assert.NotNull(catalog.FindById("opus-mt-ko-en"));
        Assert.NotNull(catalog.FindById("opus-mt-zh-en"));
        Assert.NotNull(catalog.FindById("qwen2.5-1.5b-instruct-q4km"));
        Assert.NotNull(catalog.FindById("qwen3-4b-q4km"));

        foreach (ModelCatalogEntry entry in catalog.Entries)
        {
            IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);
            Assert.Empty(errors);
            Assert.StartsWith("https://", entry.LicenceUrl, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(entry.Attribution));

            if (!entry.IsPublished)
            {
                Assert.Empty(entry.GetFiles());
                Assert.False(string.IsNullOrWhiteSpace(entry.UpstreamSource));
                Assert.False(string.IsNullOrWhiteSpace(entry.ConversionNote));
                continue;
            }

            if (entry.IsArchivePack)
            {
                ModelCatalogArchive archive = entry.Archive!;
                Assert.StartsWith("https://", archive.DownloadUrl, StringComparison.Ordinal);
                Assert.True(archive.Bytes > 0);
                Assert.Equal(64, archive.Sha256.Length);
                Assert.Matches(PinnedRevisionRegex(), archive.DownloadUrl);
                Assert.NotEmpty(entry.GetFiles());
                foreach (ModelCatalogFile file in entry.GetFiles())
                {
                    Assert.True(string.IsNullOrEmpty(file.DownloadUrl));
                    Assert.True(ModelCatalogValidator.IsValidArchiveEntryPath(file.ArchiveEntryPath, out _));
                    Assert.True(file.Bytes > 0);
                    Assert.Equal(64, file.Sha256.Length);
                }

                continue;
            }

            foreach (ModelCatalogFile file in entry.GetFiles())
            {
                Assert.StartsWith("https://", file.DownloadUrl, StringComparison.Ordinal);
                Assert.True(file.Bytes > 0);
                Assert.Equal(64, file.Sha256.Length);
                Assert.Matches(PinnedRevisionRegex(), file.DownloadUrl);
            }
        }
    }

    [Fact]
    public void Embedded_catalog_entries_match_spec_hashes_and_sizes()
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();

        ModelCatalogEntry tiny = catalog.GetRequired("whisper-tiny");
        Assert.Equal(ModelRole.Asr, tiny.Role);
        Assert.Equal("ggml-tiny.bin", tiny.FileName);
        Assert.Equal(77_691_713L, tiny.Bytes);
        Assert.Equal("be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21", tiny.Sha256);
        Assert.Equal("MIT", tiny.Licence);

        ModelCatalogEntry baseModel = catalog.GetRequired("whisper-base");
        Assert.Equal("ggml-base.bin", baseModel.FileName);
        Assert.Equal(147_951_465L, baseModel.Bytes);
        Assert.Equal("60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", baseModel.Sha256);

        ModelCatalogEntry smallQ5 = catalog.GetRequired("whisper-small-q5_1");
        Assert.Equal(190_085_487L, smallQ5.Bytes);
        Assert.Equal("ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb", smallQ5.Sha256);
        Assert.True(smallQ5.IsDefault);

        ModelCatalogEntry qwen15 = catalog.GetRequired("qwen2.5-1.5b-instruct-q4km");
        Assert.Equal(ModelRole.Translation, qwen15.Role);
        Assert.Equal(1_117_320_736L, qwen15.Bytes);
        Assert.Equal("6a1a2eb6d15622bf3c96857206351ba97e1af16c30d7a74ee38970e434e9407e", qwen15.Sha256);
        Assert.Equal("Apache-2.0", qwen15.Licence);
    }

    [Theory]
    [InlineData("http://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-tiny.bin")]
    [InlineData("file:///tmp/model.bin")]
    [InlineData("ftp://example.com/model.bin")]
    [InlineData("/relative/path/model.bin")]
    [InlineData("//example.com/model.bin")]
    [InlineData("https://user:pass@example.com/model.bin")]
    [InlineData("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin")]
    [InlineData("https://huggingface.co/ggerganov/whisper.cpp/resolve/master/ggml-tiny.bin")]
    [InlineData("")]
    public void Validator_rejects_non_https_or_unpinned_download_urls(string url)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { DownloadUrl = url };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc123")]
    [InlineData("be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b2")]
    [InlineData("be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b210")]
    [InlineData("zz07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21")]
    [InlineData("be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b2 ")]
    public void Validator_rejects_invalid_sha256_hashes(string badHash)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { Sha256 = badHash };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("CC-BY-NC")]
    [InlineData("CC-BY-NC-4.0")]
    [InlineData("CC-BY-NC-SA-4.0")]
    [InlineData("CC-BY-NC-ND-4.0")]
    [InlineData("NonCommercial-1.0")]
    [InlineData("Qwen-Research")]
    [InlineData("Hunyuan-Community")]
    [InlineData("Gemma-Terms")]
    [InlineData("GPL-3.0-only")]
    [InlineData("NOASSERTION")]
    public void Validator_rejects_missing_non_commercial_or_unapproved_licences(string licence)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { Licence = licence };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData("MIT")]
    [InlineData("Apache-2.0")]
    [InlineData("CC-BY-4.0")]
    [InlineData("BSD-3-Clause")]
    public void Validator_accepts_approved_permissive_spdx_licences(string licence)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { Licence = licence };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("model..escape")]
    [InlineData("sub/model")]
    [InlineData("sub\\model")]
    [InlineData(".leading-dot")]
    [InlineData("trailing-dot.")]
    [InlineData("UpperCase")]
    [InlineData("has space")]
    [InlineData("con")]
    [InlineData("nul.bin")]
    [InlineData("com1")]
    [InlineData("whisper\n")]
    [InlineData("whisper\r\n")]
    public void Validator_rejects_path_traversal_and_unsafe_model_ids(string badId)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { Id = badId };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.NotEmpty(errors);
    }

    [Theory]
    [InlineData("../escape.bin")]
    [InlineData("dir/file.bin")]
    [InlineData("dir\\file.bin")]
    [InlineData("model.bin.part")]
    [InlineData("model.bin.PART")]
    [InlineData(".hidden.bin")]
    [InlineData("trailing.")]
    [InlineData("aux.bin")]
    [InlineData("")]
    [InlineData("model.bin\n")]
    [InlineData("model.bin\r\n")]
    public void Validator_rejects_unsafe_file_names(string badFileName)
    {
        ModelCatalogEntry entry = CreateValidEntry() with { FileName = badFileName };
        IReadOnlyList<string> errors = ModelCatalogValidator.ValidateEntry(entry);

        Assert.NotEmpty(errors);
    }

    [Fact]
    public void Validator_rejects_http_licence_url_zero_bytes_and_missing_attribution()
    {
        ModelCatalogEntry badLicenceUrl = CreateValidEntry() with { LicenceUrl = "http://spdx.org/licenses/MIT.html" };
        ModelCatalogEntry zeroBytes = CreateValidEntry() with { Bytes = 0 };
        ModelCatalogEntry emptyAttribution = CreateValidEntry() with { Attribution = "   " };

        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(badLicenceUrl));
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(zeroBytes));
        Assert.NotEmpty(ModelCatalogValidator.ValidateEntry(emptyAttribution));
    }

    [Fact]
    public void LoadFromJson_rejects_duplicate_ids_and_multiple_defaults_for_same_role()
    {
        string duplicateIdJson = """
        {
          "entries": [
            {
              "id": "demo-model",
              "role": "Asr",
              "fileName": "demo.bin",
              "downloadUrl": "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/demo.bin",
              "bytes": 1024,
              "sha256": "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21",
              "licence": "MIT",
              "licenceUrl": "https://spdx.org/licenses/MIT.html",
              "attribution": "Example Authors",
              "isDefault": true
            },
            {
              "id": "demo-model",
              "role": "Asr",
              "fileName": "demo2.bin",
              "downloadUrl": "https://example.com/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/demo2.bin",
              "bytes": 2048,
              "sha256": "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe",
              "licence": "MIT",
              "licenceUrl": "https://spdx.org/licenses/MIT.html",
              "attribution": "Example Authors",
              "isDefault": true
            }
          ]
        }
        """;

        var ex = Assert.Throws<ModelCatalogValidationException>(() => ModelCatalog.LoadFromJson(duplicateIdJson));
        Assert.True(ex.Errors.Count >= 2);
    }

    private static ModelCatalogEntry CreateValidEntry() => new(
        Id: "whisper-tiny",
        Role: ModelRole.Asr,
        FileName: "ggml-tiny.bin",
        DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-tiny.bin",
        Bytes: 1024,
        Sha256: ValidSha256,
        Licence: "MIT",
        LicenceUrl: "https://spdx.org/licenses/MIT.html",
        Attribution: "OpenAI Whisper / whisper.cpp contributors");

    [GeneratedRegex(
        @"(/resolve/[0-9a-f]{40}/|\Ahttps://github\.com/hanphanr1/subfloat-models/releases/download/models-opus-mt-v1/|\Ahttps://github\.com/k2-fsa/sherpa-onnx/releases/download/punctuation-models/sherpa-onnx-online-punct-en-2024-08-06\.tar\.bz2\z)",
        RegexOptions.CultureInvariant)]
    private static partial Regex PinnedRevisionRegex();

    [Theory]
    // Sizes and SHA-256 read from the host API at the pinned revision and re-verified by downloading each file.
    [InlineData("whisper-tiny.en-q5_1", "ggml-tiny.en-q5_1.bin", 32_166_155L, "c77c5766f1cef09b6b7d47f21b546cbddd4157886b3b5d6d4f709e91e66c7c2b")]
    [InlineData("whisper-base.en-q5_1", "ggml-base.en-q5_1.bin", 59_721_011L, "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f")]
    [InlineData("whisper-small.en-q5_1", "ggml-small.en-q5_1.bin", 190_098_681L, "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30")]
    public void English_only_quantised_models_are_pinned_to_the_verified_revision(
        string id, string fileName, long bytes, string sha256)
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired(id);

        Assert.Equal(ModelRole.Asr, entry.Role);
        Assert.True(entry.IsPublished);
        Assert.False(entry.IsDefault);
        Assert.Equal(fileName, entry.FileName);
        Assert.Equal(bytes, entry.TotalBytes);
        Assert.Equal(sha256, entry.Sha256);
        Assert.Equal("MIT", entry.Licence);
        Assert.Equal(
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/" + fileName,
            entry.DownloadUrl);
    }

    [Theory]
    // Sizes and SHA-256 read from the Hugging Face LFS metadata at the pinned revision and re-verified against the files.
    [InlineData("encoder-epoch-99-avg-1.int8.onnx", 187_823_992L, "32c98281c7bd8b63e3e142d007251b37f120572e8fdea9a4f5a79ce22b10ec4f", "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/encoder-epoch-99-avg-1.int8.onnx")]
    [InlineData("decoder-epoch-99-avg-1.int8.onnx", 539_246L, "093e23c90869898f761f60aa3363f96d43b9c6e5c06a57860c3a5b3407ab8320", "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/decoder-epoch-99-avg-1.int8.onnx")]
    [InlineData("joiner-epoch-99-avg-1.int8.onnx", 259_335L, "831477d390e59a61f1b6a6f763b9903e6c6366ff6034f1ddba613be82637122f", "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/joiner-epoch-99-avg-1.int8.onnx")]
    [InlineData("tokens.txt", 5_048L, "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb", "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/9a65b6ea94c311ca770c2bf895b30f456a22d703/tokens.txt")]
    [InlineData("bpe.model", 244_865L, "c53433de083c4a6ad12d034550ef22de68cec62c4f58932a7b6b8b2f1e743fa5", "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-26/resolve/672fbf1b30579d6585301139bb363f42a0ad4a24/bpe.model")]
    public void Streaming_english_giga_pack_files_are_pinned_to_the_verified_revision(string name, long bytes, string sha256, string url)
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired(AsrModelAdvisor.StreamingEnglish);

        Assert.Equal(ModelRole.Asr, entry.Role);
        Assert.True(entry.IsMultiFile);
        Assert.False(entry.IsDefault);
        Assert.Equal("Apache-2.0", entry.Licence);
        Assert.Equal(5, entry.GetFiles().Count);
        Assert.Equal(188_872_486L, entry.TotalBytes);
        ModelCatalogFile file = Assert.Single(entry.GetFiles(), f => f.Name == name);
        Assert.Equal(bytes, file.Bytes);
        Assert.Equal(sha256, file.Sha256);
        Assert.Equal(url, file.DownloadUrl);
    }

    [Theory]
    [InlineData("encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 71_083_163L, "563fde436d16cf7607cf408cd6b30909819d03162652ef389c2450ced3f45ac1")]
    [InlineData("decoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 1_307_236L, "98da299f471e38bb4e1a8df579b8cc9122d6039576a77e357b3c60f17dd83b02")]
    [InlineData("joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx", 259_335L, "d944208d660d67c8d72cd2acaeac971fa5ceb8c80e76c1968148846fedd6e297")]
    [InlineData("tokens.txt", 5_048L, "49e3c2646595fd907228b3c6787069658f67b17377c60aeb8619c4551b2316fb")]
    [InlineData("bpe.model", 244_865L, "c53433de083c4a6ad12d034550ef22de68cec62c4f58932a7b6b8b2f1e743fa5")]
    public void Streaming_english_light_pack_files_are_pinned_to_the_verified_revision(string name, long bytes, string sha256)
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired(AsrModelAdvisor.StreamingEnglishLight);

        Assert.Equal(ModelRole.Asr, entry.Role);
        Assert.True(entry.IsMultiFile);
        Assert.False(entry.IsDefault);
        Assert.Equal("Apache-2.0", entry.Licence);
        Assert.Equal(5, entry.GetFiles().Count);
        Assert.Equal(72_899_647L, entry.TotalBytes);
        ModelCatalogFile file = Assert.Single(entry.GetFiles(), f => f.Name == name);
        Assert.Equal(bytes, file.Bytes);
        Assert.Equal(sha256, file.Sha256);
        Assert.Equal(
            "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-26/resolve/672fbf1b30579d6585301139bb363f42a0ad4a24/" + name,
            file.DownloadUrl);
    }

    [Fact]
    public void Online_punctuation_pack_is_pinned_archive_with_verified_extracted_hashes()
    {
        ModelCatalogEntry entry = ModelCatalog.LoadDefault().GetRequired(AsrModelAdvisor.OnlinePunctuationEnglish);

        Assert.Equal(ModelRole.Punctuation, entry.Role);
        Assert.True(entry.IsPublished);
        Assert.True(entry.IsArchivePack);
        Assert.True(entry.IsMultiFile);
        Assert.True(entry.IsDefault);
        Assert.Equal("Apache-2.0", entry.Licence);
        Assert.NotNull(entry.Archive);
        Assert.Equal("tar.bz2", entry.Archive.Format);
        Assert.Equal(30_667_839L, entry.Archive.Bytes);
        Assert.Equal("9f5e5a72c7d2829635bd074fce92b6bbd5b78da8a52e7ad8ed1be933f366b99d", entry.Archive.Sha256);
        Assert.Equal(2, entry.GetFiles().Count);

        ModelCatalogFile model = Assert.Single(entry.GetFiles(), static f => f.Name == "model.int8.onnx");
        Assert.Equal(7_490_500L, model.Bytes);
        Assert.Equal("9d611f445fe4a46186080fe161be6059d87d72eb88d3a8cb00c1a06e83a6067e", model.Sha256);
        Assert.Equal("sherpa-onnx-online-punct-en-2024-08-06/model.int8.onnx", model.ArchiveEntryPath);

        ModelCatalogFile vocab = Assert.Single(entry.GetFiles(), static f => f.Name == "bpe.vocab");
        Assert.Equal(149_430L, vocab.Bytes);
        Assert.Equal("e118b7ad88c54db562517df49e1cffd4836d166c34fb190fd311d7f34eb238f5", vocab.Sha256);
        Assert.Equal("sherpa-onnx-online-punct-en-2024-08-06/bpe.vocab", vocab.ArchiveEntryPath);
    }
}
