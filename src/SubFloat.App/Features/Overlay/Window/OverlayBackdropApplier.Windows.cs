using System.Runtime.InteropServices;

namespace SubFloat.App.Features.Overlay.Windowing;

/// <summary>
/// Exception-safe Win32 DWM and composition backdrop interop for Windows 11 Acrylic and rounded corners.
/// Never throws on unsupported OS versions (Windows 10, headless/CI runners, missing entry points).
/// </summary>
internal sealed class Win32OverlayBackdropNative : IOverlayBackdropNative
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int WcaAccentPolicy = 19;
    private const int AccentDisabled = 0;
    private const int AccentEnableAcrylicBlurBehind = 4;

    public static Win32OverlayBackdropNative Instance { get; } = new();

    public bool TrySetCornerPreference(nint hwnd, int preference)
    {
        if (hwnd == 0)
        {
            return false;
        }

        try
        {
            int value = preference;
            return DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref value, sizeof(int)) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    public bool TrySetSystemBackdrop(nint hwnd, int backdropType)
    {
        if (hwnd == 0)
        {
            return false;
        }

        try
        {
            int value = backdropType;
            return DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref value, sizeof(int)) == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    public bool TrySetAcrylicAccent(nint hwnd, bool enable, uint gradientColor)
    {
        if (hwnd == 0)
        {
            return false;
        }

        try
        {
            var policy = new AccentPolicy
            {
                AccentState = enable ? AccentEnableAcrylicBlurBehind : AccentDisabled,
                AccentFlags = enable ? 2 : 0,
                GradientColor = enable ? gradientColor : 0,
                AnimationId = 0,
            };

            int size = Marshal.SizeOf<AccentPolicy>();
            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(policy, buffer, fDeleteOld: false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WcaAccentPolicy,
                    Data = buffer,
                    SizeOfData = size,
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException)
        {
            return false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);
}
