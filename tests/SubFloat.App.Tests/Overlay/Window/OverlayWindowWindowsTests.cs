using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Hosting;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Windowing;

/// <summary>
/// AC10 on a real window: exact extended styles locked and unlocked, never the foreground window, position restored
/// per monitor with fallback, sized to the caption block. Each test runs on its own STA thread with a bounded wait.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(OverlayWindowWindowsTests))]
public sealed class OverlayWindowWindowsTests
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public void Locked_overlay_has_the_exact_extended_styles_and_is_topmost()
    {
        RunOnSta(() =>
        {
            OverlayWindow window = ShowOverlay(new OverlaySettings { Locked = true });

            long style = Native.GetExtendedStyle(window.Handle);
            Assert.True(OverlayExtendedStyles.IsExact(style, locked: true), $"ex style 0x{style:X}");
            Assert.NotEqual(0, style & OverlayExtendedStyles.Topmost);
            Assert.Equal(Visibility.Hidden, Find<Border>(window, "UnlockedBar").Visibility);
        });
    }

    [Fact]
    public void Unlocking_and_relocking_round_trips_the_extended_styles_and_the_settings()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings { Locked = true };
            OverlayWindow window = ShowOverlay(settings);
            long lockedStyle = Native.GetExtendedStyle(window.Handle);
            List<bool> events = [];
            window.LockChanged += (_, locked) => events.Add(locked);

            Assert.False(window.ToggleLock());
            Pump();
            long unlockedStyle = Native.GetExtendedStyle(window.Handle);
            Assert.True(OverlayExtendedStyles.IsExact(unlockedStyle, locked: false), $"ex style 0x{unlockedStyle:X}");
            Assert.False(settings.Locked);
            Assert.Equal(Visibility.Visible, Find<Border>(window, "UnlockedBar").Visibility);

            Find<Button>(window, "LockButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();

            Assert.Equal(lockedStyle, Native.GetExtendedStyle(window.Handle));
            Assert.True(settings.Locked);
            Assert.Equal([false, true], events);
        });
    }

    [Fact]
    public void Hover_controls_stay_hidden_at_rest_reveal_on_hover_and_raise_mini_control_events()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings { Locked = false };
            OverlayWindow window = ShowOverlay(settings);
            window.ReducedMotion = true;

            Border bar = Find<Border>(window, "UnlockedBar");
            Assert.Equal(Visibility.Visible, bar.Visibility);
            Assert.Equal(0.0, bar.Opacity);
            Assert.False(window.IsHoverControlsVisible);

            window.SetHoverControlsPreview(true);
            Assert.True(window.IsHoverControlsVisible);
            Assert.Equal(1.0, bar.Opacity);

            int bgCycles = 0;
            int pauseToggles = 0;
            int settingsOpens = 0;
            window.BackgroundModeCycleRequested += (_, _) => bgCycles++;
            window.PauseResumeRequested += (_, _) => pauseToggles++;
            window.OpenSettingsRequested += (_, _) => settingsOpens++;

            Find<Button>(window, "BackgroundModeButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Find<Button>(window, "PauseResumeButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Find<Button>(window, "SettingsButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Pump();

            Assert.Equal(1, bgCycles);
            Assert.Equal(1, pauseToggles);
            Assert.Equal(1, settingsOpens);

            // Locking hides hover controls completely and restores click-through.
            window.SetLocked(true);
            Pump();
            Assert.Equal(Visibility.Hidden, bar.Visibility);
            Assert.Equal(0.0, bar.Opacity);
            Assert.False(window.IsHoverControlsVisible);
            Assert.True(OverlayExtendedStyles.IsExact(Native.GetExtendedStyle(window.Handle), locked: true));
        });
    }

    [Fact]
    public void Unlocked_hit_backing_and_corner_grips_show_only_while_unlocked()
    {
        RunOnSta(() =>
        {
            var window = new OverlayWindow(new OverlaySettings { Locked = true })
            {
                CaptionContent = new Border { Width = 600, Height = 80 },
            };
            window.Resources["Brush.Background"] = Brushes.Black;
            window.Resources["Brush.Accent"] = Brushes.Orange;
            window.Resources["Brush.Transparent"] = Brushes.Transparent;
            window.Resources["Layout.MinHitTarget"] = 24.0;
            window.Resources["Layout.FocusRingThickness"] = 2.0;
            window.Resources["Radius.Card"] = new CornerRadius(10);
            window.ShowOverlay();
            Pump();
            Rectangle backing = Find<Rectangle>(window, "UnlockedHitBacking");
            string[] grips = ["GripTopLeft", "GripTopRight", "GripBottomLeft", "GripBottomRight"];

            Assert.Equal(Visibility.Collapsed, backing.Visibility);
            Assert.All(grips, name => Assert.Equal(Visibility.Hidden, Find<Grid>(window, name).Visibility));

            window.SetLocked(false);
            Pump();

            Assert.Equal(Visibility.Visible, backing.Visibility);
            Assert.True(backing.Opacity > 0, $"opacity {backing.Opacity}");
            Assert.True(backing.ActualWidth > 0 && backing.ActualHeight > 0);
            Assert.IsType<SolidColorBrush>(backing.Fill);
            Assert.Equal(10, backing.RadiusX);
            Assert.Equal(Find<Rectangle>(window, "UnlockedFrame").RadiusX, backing.RadiusX);
            foreach (string name in grips)
            {
                Grid grip = Find<Grid>(window, name);
                Assert.Equal(Visibility.Visible, grip.Visibility);
                Rectangle hit = Assert.Single(grip.Children.OfType<Rectangle>());
                Assert.True(hit.Opacity > 0 && hit.ActualWidth >= grip.ActualWidth && hit.ActualHeight >= grip.ActualHeight, name);
                System.Windows.Shapes.Path mark = Assert.Single(grip.Children.OfType<System.Windows.Shapes.Path>());
                Assert.Equal(1.0, mark.Opacity);
                Assert.True(mark.StrokeThickness > 0, name);
                SolidColorBrush stroke = Assert.IsType<SolidColorBrush>(mark.Stroke);
                Assert.NotEqual(0, stroke.Color.A);
            }

            window.SetLocked(true);
            Pump();

            Assert.Equal(Visibility.Collapsed, backing.Visibility);
        });
    }

    [Fact]
    public void Service_recreates_the_window_after_it_was_closed_elsewhere()
    {
        RunOnSta(() =>
        {
            var service = new OverlayWindowService();
            var settings = new OverlaySettings();
            OverlayWindow first = service.Show(settings);
            Pump();

            first.Close();
            Pump();

            Assert.False(service.IsCreated);
            OverlayWindow second = service.Show(settings);
            Pump();
            Assert.NotSame(first, second);
            Assert.True(second.IsVisible);
            Assert.NotEqual(0, second.Handle);
            service.Dispose();
            Pump();
        });
    }

    [Fact]
    public void Showing_the_overlay_does_not_change_the_foreground_window()
    {
        RunOnSta(() =>
        {
            nint before = Native.GetForegroundWindow();

            OverlayWindow window = ShowOverlay(new OverlaySettings());
            window.SetLocked(false);
            window.HideOverlay();
            window.ShowOverlay();
            Pump();

            Assert.Equal(before, Native.GetForegroundWindow());
            Assert.NotEqual(window.Handle, Native.GetForegroundWindow());
            Assert.False(window.IsActive);
        });
    }

    [Fact]
    public void Clicking_the_unlocked_overlay_never_activates_it_or_moves_it()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings { Locked = false };
            OverlayWindow window = ShowOverlay(settings);
            nint before = Native.GetForegroundWindow();
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect start));
            int placementEvents = 0;
            window.PlacementChanged += (_, _) => placementEvents++;

            nint answer = Native.SendMessage(window.Handle, OverlayWindowMessages.MouseActivate, before, 0x0201_0001);
            nint client = (nint)((20 << 16) | 20);
            _ = Native.SendMessage(window.Handle, 0x0201, 0x0001, client); // WM_LBUTTONDOWN
            _ = Native.SendMessage(window.Handle, 0x0202, 0, client); // WM_LBUTTONUP
            Pump();

            Assert.Equal(OverlayWindowMessages.MouseActivateNoActivate, (int)answer);
            Assert.Equal(before, Native.GetForegroundWindow());
            Assert.False(window.IsActive);
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect after));
            Assert.Equal(start, after);
            Assert.Equal(0, placementEvents);
            Assert.Equal(OverlayPreset.BottomCenter, settings.Preset);
        });
    }

    [Fact]
    public void Window_is_sized_to_the_caption_block_not_the_screen()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings();
            var window = new OverlayWindow(settings)
            {
                CaptionContent = new Border { Width = 600, Height = 96 },
            };
            window.ShowOverlay();
            Pump();

            OverlayPlacementResult placement = Assert.NotNull(window.LastPlacement);
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect rect));
            PixelRect actual = rect.ToPixelRect();
            PixelRect screen = placement.Monitor.Bounds;
            Assert.InRange(actual.Height, DpiMath.ToPixels(96, placement.Monitor.Dpi), screen.Height / 2);
            int expectedWidth = Math.Min(
                DpiMath.ToPixels(OverlayWindow.DefaultCaptionWidthDips, placement.Monitor.Dpi), placement.Monitor.WorkArea.Width);
            Assert.InRange(actual.Width, expectedWidth - 1, expectedWidth + 1);
            Assert.True(actual.Left >= placement.Monitor.WorkArea.Left && actual.Right <= placement.Monitor.WorkArea.Right, actual.ToString());
            Assert.True(actual.Bottom <= placement.Monitor.WorkArea.Bottom, actual.ToString());
            window.Close();
        });
    }

    [Fact]
    public void Saved_position_is_restored_on_its_monitor()
    {
        RunOnSta(() =>
        {
            OverlayMonitor primary = OverlayMonitors.Primary(OverlayMonitorSource.Snapshot());
            var settings = new OverlaySettings();
            PixelRect area = primary.WorkArea;
            var target = new PixelRect(area.Left + (area.Width / 2) - 200 + 16, area.Top + (area.Height / 3) - 50, 400, 100);
            new OverlayPlacementStore(settings).Save(primary, target);

            OverlayWindow window = ShowOverlay(settings);

            OverlayPlacementResult placement = Assert.NotNull(window.LastPlacement);
            Assert.Equal(primary.Id, placement.Monitor.Id);
            Assert.False(placement.FellBack);
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect rect));
            AssertNear(placement.Rect, rect.ToPixelRect());
            Assert.InRange(rect.ToPixelRect().CenterX, target.CenterX - 1, target.CenterX + 1);
            Assert.InRange(rect.ToPixelRect().CenterY, target.CenterY - 1, target.CenterY + 1);
        });
    }

    [Fact]
    public void Missing_monitor_falls_back_to_bottom_centre_of_the_primary_monitor()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings { MonitorId = @"\\.\DISPLAY-GONE", Preset = OverlayPreset.Custom };
            settings.Placements[@"\\.\DISPLAY-GONE"] = new OverlayPlacement { X = 0.1, Y = 0.1 };

            OverlayWindow window = ShowOverlay(settings);

            OverlayPlacementResult placement = Assert.NotNull(window.LastPlacement);
            Assert.True(placement.FellBack);
            Assert.True(placement.Monitor.IsPrimary);
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect rect));
            PixelRect actual = rect.ToPixelRect();
            PixelRect expected = OverlayPresets.Place(
                OverlayPreset.BottomCenter, placement.Monitor.WorkArea, actual.Width, actual.Height,
                OverlayPresets.EdgeMarginPixels(placement.Monitor.Dpi));
            AssertNear(expected, actual);
            Assert.Equal(@"\\.\DISPLAY-GONE", settings.MonitorId);
        });
    }

    [Fact]
    public void Presets_move_the_window_without_dragging()
    {
        RunOnSta(() =>
        {
            var settings = new OverlaySettings();
            OverlayWindow window = ShowOverlay(settings);

            window.ApplyPreset(OverlayPreset.TopCenter);
            Pump();

            OverlayPlacementResult placement = Assert.NotNull(window.LastPlacement);
            Assert.Equal(OverlayPreset.TopCenter, settings.Preset);
            Assert.True(Native.GetWindowRect(window.Handle, out Native.Rect rect));
            Assert.Equal(placement.Monitor.WorkArea.Top + OverlayPresets.EdgeMarginPixels(placement.Monitor.Dpi), rect.Top);
        });
    }

    [Fact]
    public void Registering_the_module_creates_no_window_until_the_overlay_is_shown()
    {
        RunOnSta(() =>
        {
            var services = new ServiceCollection();
            new OverlayWindowModule().ConfigureServices(services, context: null!);
            using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);

            OverlayWindowService service = provider.GetRequiredService<OverlayWindowService>();
            Assert.False(service.IsCreated);
            Assert.Null(service.Window);

            OverlayWindow window = service.Show(new OverlaySettings());
            Pump();
            Assert.True(service.IsCreated);
            Assert.True(window.IsVisible);
            Assert.Throws<InvalidOperationException>(() => service.Show(new OverlaySettings()));

            service.Hide();
            Assert.False(window.IsVisible);
            service.Dispose();
            Pump();
            Assert.Equal(0, window.Handle);
            Assert.False(service.IsCreated);
        });
    }

    private static OverlayWindow ShowOverlay(OverlaySettings settings)
    {
        var window = new OverlayWindow(settings)
        {
            CaptionContent = new Border { Width = 600, Height = 80 },
        };
        window.ShowOverlay();
        Pump();
        Assert.NotEqual(0, window.Handle);
        return window;
    }

    private static T Find<T>(FrameworkElement root, string name)
        where T : class => Assert.IsType<T>(root.FindName(name));

    private static void AssertNear(PixelRect expected, PixelRect actual)
    {
        Assert.True(
            Math.Abs(expected.Left - actual.Left) <= 1 && Math.Abs(expected.Top - actual.Top) <= 1
            && Math.Abs(expected.Width - actual.Width) <= 1 && Math.Abs(expected.Height - actual.Height) <= 1,
            $"expected {expected}, actual {actual}");
    }

    /// <summary>Runs queued dispatcher work, including the background-priority reposition.</summary>
    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                foreach (System.Windows.Window open in OpenWindows())
                {
                    open.Close();
                }

                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(StaTimeout), "WPF STA test thread timed out.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private static IEnumerable<System.Windows.Window> OpenWindows() =>
        [.. System.Windows.Interop.HwndSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>()
            .Where(static s => s.Dispatcher.CheckAccess())
            .Select(static s => s.RootVisual).OfType<System.Windows.Window>()];

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Rect : IEquatable<Rect>
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public readonly PixelRect ToPixelRect() => new(Left, Top, Right - Left, Bottom - Top);

            public readonly bool Equals(Rect other) =>
                Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;

            public override readonly bool Equals(object? obj) => obj is Rect other && Equals(other);

            public override readonly int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);
        }

        public static long GetExtendedStyle(nint hwnd) => IntPtr.Size == 8
            ? GetWindowLongPtr(hwnd, OverlayWindowMessages.GwlExStyle)
            : GetWindowLong(hwnd, OverlayWindowMessages.GwlExStyle);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern long GetWindowLongPtr(nint hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int GetWindowLong(nint hwnd, int index);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(nint hwnd, out Rect rect);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);
    }
}
