using System.Collections.Immutable;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Tray;

/// <summary>
/// Formats the system-tray tooltip within Windows' 127-character <c>NOTIFYICONDATAW.szTip</c> limit, always
/// preserving the AC11 remote-endpoint indicator when a non-loopback endpoint is active.
/// </summary>
public static class TrayTooltipFormatter
{
    public const int MaxTooltipLength = 127;
    public const string Area = "Tray";

    public static string Format(
        StateText stateText,
        HotkeyRegistrationSnapshot hotkeys,
        bool remoteEndpointActive,
        Localizer localizer)
    {
        ArgumentNullException.ThrowIfNull(stateText);
        ArgumentNullException.ThrowIfNull(hotkeys);
        ArgumentNullException.ThrowIfNull(localizer);

        string appName = localizer["Common", "AppName"];
        if (string.IsNullOrWhiteSpace(appName))
        {
            appName = "SubFloat";
        }

        string header = string.IsNullOrWhiteSpace(stateText.Status)
            ? appName
            : $"{appName} — {stateText.Status}";

        string? conflictLine = FormatConflictLine(hotkeys, localizer);
        string? remoteLine = remoteEndpointActive ? localizer[Area, "Tooltip_RemoteIndicator"] : null;

        if (!string.IsNullOrWhiteSpace(remoteLine))
        {
            return AssembleWithPriorityTail(header, conflictLine, remoteLine);
        }

        if (!string.IsNullOrWhiteSpace(conflictLine))
        {
            string combined = $"{header}\n{conflictLine}";
            return combined.Length <= MaxTooltipLength
                ? combined
                : Truncate(combined, MaxTooltipLength);
        }

        return Truncate(header, MaxTooltipLength);
    }

    private static string? FormatConflictLine(HotkeyRegistrationSnapshot hotkeys, Localizer localizer)
    {
        ImmutableArray<HotkeyRegistrationEntry> conflicts = hotkeys.Conflicts;
        if (conflicts.IsEmpty)
        {
            return null;
        }

        if (conflicts.Length == 1)
        {
            return conflicts[0].Status == HotkeyRegistrationStatus.ConflictTaken
                ? localizer.Format(Area, "Tooltip_HotkeyConflict_Single", conflicts[0].DisplayGesture)
                : HotkeyCopy.FormatConflict(conflicts[0], localizer);
        }

        return localizer.Format(Area, "Tooltip_HotkeyConflict_Multiple", conflicts.Length);
    }

    private static string AssembleWithPriorityTail(string header, string? middle, string tail)
    {
        string safeTail = Truncate(tail, MaxTooltipLength);
        if (!string.IsNullOrWhiteSpace(middle))
        {
            string full = $"{header}\n{middle}\n{safeTail}";
            if (full.Length <= MaxTooltipLength)
            {
                return full;
            }

            // Try keeping header + truncated middle + full remote indicator.
            int remainingForMiddle = MaxTooltipLength - header.Length - safeTail.Length - 2;
            if (remainingForMiddle >= 16)
            {
                return $"{header}\n{Truncate(middle, remainingForMiddle)}\n{safeTail}";
            }
        }

        string twoLine = $"{header}\n{safeTail}";
        if (twoLine.Length <= MaxTooltipLength)
        {
            return twoLine;
        }

        int remainingForHeader = MaxTooltipLength - safeTail.Length - 1;
        return remainingForHeader >= 4
            ? $"{Truncate(header, remainingForHeader)}\n{safeTail}"
            : safeTail;
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        if (maxLength <= 1)
        {
            return maxLength == 1 && !char.IsHighSurrogate(value[0]) ? value[..1] : string.Empty;
        }

        int cut = maxLength - 1;
        // Avoid leaving an unpaired UTF-16 high surrogate before the ellipsis.
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1]))
        {
            cut--;
        }

        return string.Concat(value.AsSpan(0, cut), "…");
    }
}
