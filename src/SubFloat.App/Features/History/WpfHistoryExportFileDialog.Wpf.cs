using Microsoft.Win32;
using SubFloat.Core.History;

namespace SubFloat.App.Features.History;

/// <summary>WPF <see cref="SaveFileDialog"/> adapter for choosing a user-selected transcript export path.</summary>
internal sealed class WpfHistoryExportFileDialog : IHistoryExportFileDialog
{
    public string? PromptSavePath(HistoryExportFilePrompt prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        string extension = HistoryFileName.GetExtension(prompt.Format);
        string pattern = "*" + extension;
        string filterLabel = string.IsNullOrWhiteSpace(prompt.FilterLabel)
            ? extension.TrimStart('.').ToUpperInvariant()
            : prompt.FilterLabel.Replace("|", string.Empty, StringComparison.Ordinal);

        var dialog = new SaveFileDialog
        {
            FileName = prompt.SuggestedFileName,
            DefaultExt = extension,
            AddExtension = true,
            OverwritePrompt = true,
            ValidateNames = true,
            Filter = $"{filterLabel}|{pattern}",
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
