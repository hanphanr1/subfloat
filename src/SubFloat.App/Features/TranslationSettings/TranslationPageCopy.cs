using SubFloat.Core.Localization;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>
/// Fixed labels of the Translation page for the current UI culture. Replaced as a whole on a culture change, so one
/// property-changed notification refreshes every label binding.
/// </summary>
public sealed record TranslationPageCopy
{
    public const string Area = "Translation";

    public required string PageHeading { get; init; }

    public required string PageDescription { get; init; }

    public required string LanguagesHeading { get; init; }

    public required string LanguagesSource { get; init; }

    public required string LanguagesTarget { get; init; }

    public required string LanguagesSameNote { get; init; }

    public required string ProviderHeading { get; init; }

    public required string ProviderLocal { get; init; }

    public required string ProviderLocalDescription { get; init; }

    public required string ProviderRemote { get; init; }

    public required string ProviderRemoteDescription { get; init; }

    public required string BadgeRecommendedRealtime { get; init; }

    public required string BadgeSlowNotRealtime { get; init; }

    public required string PresetHeading { get; init; }

    public required string PresetMiniMax { get; init; }

    public required string PresetMiniMaxDescription { get; init; }

    public required string PresetCustom { get; init; }

    public required string PresetCustomDescription { get; init; }

    public required string MiniMaxRegionLabel { get; init; }

    public required string MiniMaxModelLabel { get; init; }

    public required string MiniMaxModelCustomOption { get; init; }

    public required string MiniMaxUrlHint { get; init; }

    public required string EndpointUrl { get; init; }

    public required string EndpointUrlExample { get; init; }

    public required string EndpointModel { get; init; }

    public required string EndpointModelExample { get; init; }

    public required string EndpointSave { get; init; }

    public required string EndpointUnsaved { get; init; }

    public required string KeyLabel { get; init; }

    public required string KeySave { get; init; }

    public required string KeyReplace { get; init; }

    public required string KeyRemove { get; init; }

    public required string KeyHint { get; init; }

    public required string TestButton { get; init; }

    public required string TestCancel { get; init; }

    public required string ConsentBody { get; init; }

    public required string ConsentAccept { get; init; }

    public required string ConsentDecline { get; init; }

    public required string GlossaryHeading { get; init; }

    public required string GlossaryDescription { get; init; }

    public required string GlossarySource { get; init; }

    public required string GlossaryTarget { get; init; }

    public required string GlossaryAdd { get; init; }

    public required string GlossaryEdit { get; init; }

    public required string GlossarySave { get; init; }

    public required string GlossaryCancel { get; init; }

    public required string GlossaryRemove { get; init; }

    public required string GlossaryEmpty { get; init; }

    public static TranslationPageCopy Create(Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        string T(string key) => localizer[Area, key];
        bool isVi = string.Equals(localizer.CurrentCulture.TwoLetterISOLanguageName, "vi", StringComparison.OrdinalIgnoreCase);

        return new TranslationPageCopy
        {
            PageHeading = T("Page_Heading"),
            PageDescription = T("Page_Description"),
            LanguagesHeading = T("Languages_Heading"),
            LanguagesSource = T("Languages_Source"),
            LanguagesTarget = T("Languages_Target"),
            LanguagesSameNote = T("Languages_SameNote"),
            ProviderHeading = T("Provider_Heading"),
            ProviderLocal = T("Provider_Local"),
            ProviderLocalDescription = T("Provider_LocalDescription"),
            ProviderRemote = T("Provider_Remote"),
            ProviderRemoteDescription = T("Provider_RemoteDescription"),
            BadgeRecommendedRealtime = T("Badge_RecommendedRealtime"),
            BadgeSlowNotRealtime = T("Badge_SlowNotRealtime"),
            PresetHeading = isVi ? "Cấu hình nhà cung cấp" : "Provider preset",
            PresetMiniMax = T("Preset_MiniMax"),
            PresetMiniMaxDescription = isVi
                ? "Tùy chọn phụ chất lượng cao nhưng chậm, không realtime. Tự động chuyển về dịch trên máy nếu quá 1,8 giây (khi đã cài gói ngôn ngữ ngoại tuyến)."
                : "Secondary high-quality option, but slow and not realtime. Falls back offline if slower than 1.8 s (when an offline language pack is installed).",
            PresetCustom = isVi ? "OpenAI-compatible tùy chỉnh" : "Custom OpenAI-compatible",
            PresetCustomDescription = isVi
                ? "Dùng máy chủ cục bộ (như Ollama, LM Studio) hoặc địa chỉ API tương thích OpenAI khác."
                : "Use a local server (such as Ollama or LM Studio) or any other OpenAI-compatible endpoint.",
            MiniMaxRegionLabel = T("MiniMax_RegionLabel"),
            MiniMaxModelLabel = isVi ? "Chọn mô hình MiniMax" : "MiniMax model",
            MiniMaxModelCustomOption = isVi ? "Mã mô hình tùy chỉnh…" : "Custom model ID…",
            MiniMaxUrlHint = isVi
                ? "Chế độ Tự động (Auto) tự dò cả Quốc tế (https://api.minimax.io/v1) và Trung Quốc (https://api.minimaxi.com/v1)."
                : "Auto probes both International (https://api.minimax.io/v1) and China (https://api.minimaxi.com/v1) automatically.",
            EndpointUrl = T("Endpoint_Url"),
            EndpointUrlExample = T("Endpoint_UrlExample"),
            EndpointModel = T("Endpoint_Model"),
            EndpointModelExample = T("Endpoint_ModelExample"),
            EndpointSave = T("Endpoint_Save"),
            EndpointUnsaved = T("Endpoint_Unsaved"),
            KeyLabel = T("Key_Label"),
            KeySave = T("Key_Save"),
            KeyReplace = T("Key_Replace"),
            KeyRemove = T("Key_Remove"),
            KeyHint = T("Key_Hint"),
            TestButton = T("Test_Button"),
            TestCancel = T("Test_Cancel"),
            ConsentBody = T("Consent_Body"),
            ConsentAccept = T("Consent_Accept"),
            ConsentDecline = T("Consent_Decline"),
            GlossaryHeading = T("Glossary_Heading"),
            GlossaryDescription = T("Glossary_Description"),
            GlossarySource = T("Glossary_Source"),
            GlossaryTarget = T("Glossary_Target"),
            GlossaryAdd = T("Glossary_Add"),
            GlossaryEdit = T("Glossary_Edit"),
            GlossarySave = T("Glossary_Save"),
            GlossaryCancel = T("Glossary_Cancel"),
            GlossaryRemove = T("Glossary_Remove"),
            GlossaryEmpty = T("Glossary_Empty"),
        };
    }
}
