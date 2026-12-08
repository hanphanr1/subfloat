namespace SubFloat.Core.Catalog;

/// <summary>Functional role of a downloadable model in the catalog.</summary>
public enum ModelRole
{
    /// <summary>Automatic speech recognition (speech-to-text).</summary>
    Asr,

    /// <summary>Offline text translation.</summary>
    Translation,

    /// <summary>Online punctuation and true-casing restoration.</summary>
    Punctuation,
}
