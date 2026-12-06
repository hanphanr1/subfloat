using System.IO.Packaging;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>STA thread, dispatcher pumping and a real overlay window with the design dictionaries, for caption tests.</summary>
[SupportedOSPlatform("windows")]
internal static class CaptionWindowsTestKit
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(60);

    [ThreadStatic]
    private static List<Window>? t_windows;

    internal static (OverlayWindow Window, CaptionOverlayView View) ShowCaptionOverlay()
    {
        EnsurePackScheme();
        var vm = new CaptionOverlayViewModel(new Localizer());
        var view = new CaptionOverlayView(vm, reducedMotion: null);
        var window = new OverlayWindow(new OverlaySettings { Locked = true });
        window.Resources.MergedDictionaries.Add(DesignResources());
        window.CaptionContent = view;
        Track(window);
        window.ShowOverlay();
        Pump();
        Assert.True(view.ActualWidth > 0);
        return (window, view);
    }

    internal static ResourceDictionary DesignResources()
    {
        var root = new ResourceDictionary();
        root.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        root.MergedDictionaries.Add(new ControlsDictionary());
        foreach (string path in new[] { "Tokens.Dark", "Typography", "Layout", "Motion", "Icons", "Controls" })
        {
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri($"Design/{path}.xaml") });
        }

        return root;
    }

    internal static void EnsurePackScheme()
    {
        if (!UriParser.IsKnownScheme("pack"))
        {
            _ = PackUriHelper.UriSchemePack;
        }

        _ = Application.Current;
        if (Application.ResourceAssembly is null)
        {
            try
            {
                Application.ResourceAssembly = typeof(App).Assembly;
            }
            catch (InvalidOperationException)
            {
                // Already set by another test in the same process.
            }
        }
    }

    internal static void Track(Window window) => (t_windows ??= []).Add(window);

    internal static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    internal static void PumpUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            Pump();
            Thread.Sleep(10);
        }
    }

    internal static void RunOnSta(Action action)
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
                foreach (Window open in t_windows ?? [])
                {
                    open.Close();
                }

                t_windows = null;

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
}
