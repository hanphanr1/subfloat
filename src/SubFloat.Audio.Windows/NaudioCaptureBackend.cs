using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace SubFloat.Audio.Windows;

/// <summary>
/// Optional capture backend capability allowing loopback sessions to reopen with WASAPI polling sync
/// when event-driven loopback sees sustained <c>AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY</c> timeouts.
/// </summary>
internal interface IPollingFallbackCaptureBackend
{
    IAudioCaptureClient OpenLoopbackPolling(string? deviceId = null);
}

/// <summary>
/// Optional capture backend capability allowing <see cref="WindowsAudioSourceBase"/> to retry once with
/// the endpoint's native <c>MixFormat</c> when <c>IAudioClient::Initialize</c> (invoked during
/// <see cref="IAudioCaptureClient.StartCapture"/>) rejects a converted stereo float32 format request.
/// </summary>
internal interface INativeFormatFallbackCaptureBackend
{
    IAudioCaptureClient OpenLoopbackNativeFormat(string? deviceId = null, bool usePollingSync = false);

    IAudioCaptureClient OpenMicrophoneNativeFormat(string? deviceId = null);
}

/// <summary>
/// Optional metadata interface exposed by capture clients so <see cref="WindowsAudioSourceBase"/> knows
/// whether a client requested WASAPI format conversion (<c>AUTOCONVERTPCM</c>) rather than native <c>MixFormat</c>.
/// </summary>
internal interface IFormatConversionAwareCaptureClient
{
    bool UsesConvertedFormat { get; }
}

/// <summary>
/// Production NAudio WASAPI backend using <see cref="WasapiRecorder"/>. Every <see cref="MMDeviceEnumerator"/>,
/// <see cref="MMDeviceCollection"/>, <see cref="MMDevice"/>, <see cref="WasapiRecorder"/> and
/// <see cref="MMDeviceNotificationClient"/> COM wrapper is deterministically disposed on normal exit, error,
/// device removal and source disposal.
/// </summary>
internal sealed class NaudioCaptureBackend : IAudioCaptureBackend, IPollingFallbackCaptureBackend, INativeFormatFallbackCaptureBackend
{
    internal const int LoopbackBufferMilliseconds = 100;
    internal const int LoopbackPollingBufferMilliseconds = 40;
    private const int MicrophoneBufferMilliseconds = 40;
    private const string MmcssAudioTask = "Audio";

    public static NaudioCaptureBackend Instance { get; } = new();

    private NaudioCaptureBackend()
    {
    }

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow)
    {
        DataFlow naudioFlow = ToNaudioFlow(flow);
        Role role = DefaultRoleFor(flow);

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            if (enumerator.TryGetDefaultAudioEndpoint(naudioFlow, role, out MMDevice? defaultDevice)
                && defaultDevice is not null)
            {
                using (defaultDevice)
                {
                    defaultId = defaultDevice.ID;
                }
            }

            using var collection = enumerator.EnumerateAudioEndPoints(naudioFlow, DeviceState.Active);
            var devices = new List<AudioDeviceInfo>(collection.Count);
            for (int i = 0; i < collection.Count; i++)
            {
                using var device = collection[i];
                string id = device.ID;
                string name = SafeFriendlyName(device, id);
                bool isDefault = defaultId is not null
                    && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                devices.Add(new AudioDeviceInfo(id, name, flow, isDefault));
            }

            return devices;
        }
        catch (COMException ex) when (ex.HResult == WindowsAudioErrorMapper.ENotFound)
        {
            return [];
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            throw WindowsAudioErrorMapper.Map(ex, $"Enumerate Windows {flow} audio devices");
        }
    }

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow)
    {
        DataFlow naudioFlow = ToNaudioFlow(flow);
        Role role = DefaultRoleFor(flow);

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.TryGetDefaultAudioEndpoint(naudioFlow, role, out MMDevice? device) || device is null)
            {
                return null;
            }

            using (device)
            {
                if (device.State != DeviceState.Active)
                {
                    return null;
                }

                string id = device.ID;
                return new AudioDeviceInfo(id, SafeFriendlyName(device, id), flow, IsDefault: true);
            }
        }
        catch (COMException ex) when (ex.HResult == WindowsAudioErrorMapper.ENotFound)
        {
            return null;
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            throw WindowsAudioErrorMapper.Map(ex, $"Query default Windows {flow} audio device");
        }
    }

    public AudioDeviceInfo? GetDevice(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice device = enumerator.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
            {
                return null;
            }

            AudioDeviceFlow flow = device.DataFlow == DataFlow.Render
                ? AudioDeviceFlow.Render
                : AudioDeviceFlow.Capture;

            bool isDefault = false;
            if (enumerator.TryGetDefaultAudioEndpoint(device.DataFlow, DefaultRoleFor(flow), out MMDevice? defaultDevice)
                && defaultDevice is not null)
            {
                using (defaultDevice)
                {
                    isDefault = string.Equals(device.ID, defaultDevice.ID, StringComparison.OrdinalIgnoreCase);
                }
            }

            string id = device.ID;
            return new AudioDeviceInfo(id, SafeFriendlyName(device, id), flow, isDefault);
        }
        catch (COMException ex) when (ex.HResult is WindowsAudioErrorMapper.ENotFound or WindowsAudioErrorMapper.EInvalidArg)
        {
            return null;
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            throw WindowsAudioErrorMapper.Map(ex, $"Query Windows audio device '{deviceId}'");
        }
    }

    public IAudioCaptureClient OpenLoopback(string? deviceId = null) =>
        OpenCapture(AudioDeviceFlow.Render, deviceId, usePollingSync: false, allowFormatConversion: true);

    public IAudioCaptureClient OpenLoopbackPolling(string? deviceId = null) =>
        OpenCapture(AudioDeviceFlow.Render, deviceId, usePollingSync: true, allowFormatConversion: true);

    public IAudioCaptureClient OpenLoopbackNativeFormat(string? deviceId = null, bool usePollingSync = false) =>
        OpenCapture(AudioDeviceFlow.Render, deviceId, usePollingSync, allowFormatConversion: false);

    public IAudioCaptureClient OpenMicrophone(string? deviceId = null) =>
        OpenCapture(AudioDeviceFlow.Capture, deviceId, usePollingSync: false, allowFormatConversion: true);

    public IAudioCaptureClient OpenMicrophoneNativeFormat(string? deviceId = null) =>
        OpenCapture(AudioDeviceFlow.Capture, deviceId, usePollingSync: false, allowFormatConversion: false);

    public IAudioDeviceNotificationSource CreateNotificationSource()
    {
        MMDeviceEnumerator? enumerator = null;
        MMDeviceNotificationClient? client = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            // Do not marshal onto a UI SynchronizationContext: callbacks are non-blocking and work from any thread.
            client = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            var source = new NaudioDeviceNotificationSource(enumerator, client);
            enumerator = null;
            client = null;
            return source;
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            client?.Dispose();
            enumerator?.Dispose();
            throw WindowsAudioErrorMapper.Map(ex, "Register Windows audio endpoint notifications");
        }
    }

    internal static WaveFormat? SelectPreferredCaptureFormat(AudioDeviceFlow flow, WaveFormat nativeFormat)
    {
        ArgumentNullException.ThrowIfNull(nativeFormat);

        bool supportedNative = WaveFormatMapper.TryFromNaudio(nativeFormat, out _);
        if (flow == AudioDeviceFlow.Render && nativeFormat.Channels > 2)
        {
            return WaveFormat.CreateIeeeFloatWaveFormat(SafeSampleRate(nativeFormat.SampleRate), 2);
        }

        if (!supportedNative)
        {
            int targetChannels = Math.Clamp(nativeFormat.Channels, 1, 2);
            return WaveFormat.CreateIeeeFloatWaveFormat(SafeSampleRate(nativeFormat.SampleRate), targetChannels);
        }

        return null;
    }

    internal static TClient OpenWithFormatFallback<TClient>(
        AudioDeviceFlow flow,
        WaveFormat? mixFormat,
        Func<WaveFormat?, TClient> openWithFormat,
        Func<TClient, WaveFormat> getFormat,
        Action<TClient> disposeClient,
        out CaptureWaveFormat resolvedFormat) =>
        OpenWithFormatFallback(
            flow,
            mixFormat,
            openWithFormat,
            getFormat,
            disposeClient,
            out resolvedFormat,
            out _);

    internal static TClient OpenWithFormatFallback<TClient>(
        AudioDeviceFlow flow,
        WaveFormat? mixFormat,
        Func<WaveFormat?, TClient> openWithFormat,
        Func<TClient, WaveFormat> getFormat,
        Action<TClient> disposeClient,
        out CaptureWaveFormat resolvedFormat,
        out bool usedConvertedFormat)
    {
        WaveFormat? preferredFormat = mixFormat is not null
            ? SelectPreferredCaptureFormat(flow, mixFormat)
            : null;

        TClient client;
        usedConvertedFormat = false;
        if (preferredFormat is not null)
        {
            try
            {
                client = openWithFormat(preferredFormat);
                usedConvertedFormat = true;
            }
            catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
            {
                // Driver/APO rejected AUTOCONVERTPCM stereo float32; fall back cleanly to native MixFormat.
                client = openWithFormat(null);
            }
        }
        else
        {
            client = openWithFormat(null);
            WaveFormat? fallbackFormat = SelectPreferredCaptureFormat(flow, getFormat(client));
            if (fallbackFormat is not null)
            {
                try
                {
                    TClient converted = openWithFormat(fallbackFormat);
                    disposeClient(client);
                    client = converted;
                    usedConvertedFormat = true;
                }
                catch (Exception ex) when (ex is COMException or ArgumentException or NotSupportedException)
                {
                    // Keep the native client if it maps cleanly; otherwise WaveFormatMapper.FromNaudio reports it.
                }
            }
        }

        try
        {
            resolvedFormat = WaveFormatMapper.FromNaudio(getFormat(client));
            return client;
        }
        catch
        {
            disposeClient(client);
            throw;
        }
    }

    private static IAudioCaptureClient OpenCapture(
        AudioDeviceFlow flow,
        string? deviceId,
        bool usePollingSync,
        bool allowFormatConversion)
    {
        DataFlow naudioFlow = ToNaudioFlow(flow);
        Role role = DefaultRoleFor(flow);

        MMDevice? device = null;
        WasapiRecorder? recorder = null;
        try
        {
            using (var enumerator = new MMDeviceEnumerator())
            {
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    if (!enumerator.TryGetDefaultAudioEndpoint(naudioFlow, role, out device) || device is null)
                    {
                        throw new AudioNoDeviceException($"No default Windows {flow} audio device is available.");
                    }
                }
                else
                {
                    try
                    {
                        device = enumerator.GetDevice(deviceId);
                    }
                    catch (COMException ex) when (ex.HResult is WindowsAudioErrorMapper.ENotFound or WindowsAudioErrorMapper.EInvalidArg)
                    {
                        throw new AudioNoDeviceException(
                            $"Windows {flow} audio device '{deviceId}' was not found.",
                            ex,
                            ex.HResult);
                    }

                    if (device.DataFlow != naudioFlow || device.State != DeviceState.Active)
                    {
                        throw new AudioNoDeviceException(
                            $"Windows {flow} audio device '{deviceId}' is not active.");
                    }
                }
            }

            string resolvedId = device.ID;
            CaptureWaveFormat format;
            bool usedConvertedFormat;
            if (allowFormatConversion)
            {
                WaveFormat? mixFormat = TryReadMixFormat(device);
                recorder = OpenWithFormatFallback(
                    flow,
                    mixFormat,
                    requestedFormat => BuildRecorder(device, flow, usePollingSync, requestedFormat),
                    static r => r.WaveFormat,
                    static r => r.Dispose(),
                    out format,
                    out usedConvertedFormat);
            }
            else
            {
                recorder = BuildRecorder(device, flow, usePollingSync, requestedFormat: null);
                format = WaveFormatMapper.FromNaudio(recorder.WaveFormat);
                usedConvertedFormat = false;
            }

            var client = new NaudioCaptureClient(device, recorder, resolvedId, format, usedConvertedFormat);
            device = null;
            recorder = null;
            return client;
        }
        catch (Exception ex) when (ex is not WindowsAudioException)
        {
            recorder?.Dispose();
            device?.Dispose();
            throw WindowsAudioErrorMapper.Map(ex, $"Open Windows {flow} audio device");
        }
        catch
        {
            recorder?.Dispose();
            device?.Dispose();
            throw;
        }
    }

    private static WasapiRecorder BuildRecorder(
        MMDevice device,
        AudioDeviceFlow flow,
        bool usePollingSync,
        WaveFormat? requestedFormat)
    {
        WasapiRecorderBuilder builder = new WasapiRecorderBuilder()
            .WithDevice(device)
            .WithSharedMode()
            .WithMmcssThreadPriority(MmcssAudioTask);

        // NAudio's WasapiRecorderBuilder uses event-driven sync by default for loopback on Windows 10/11;
        // polling sync with a 40 ms buffer is used as an automatic fallback when an endpoint never signals
        // EVENTCALLBACK and stalls into repeated DataDiscontinuity timeouts.
        if (flow == AudioDeviceFlow.Render)
        {
            builder = builder.WithLoopbackCapture();
            builder = usePollingSync
                ? builder.WithPollingSync().WithBufferLength(LoopbackPollingBufferMilliseconds)
                : builder.WithBufferLength(LoopbackBufferMilliseconds);
        }
        else
        {
            builder = builder
                .WithEventSync()
                .WithBufferLength(MicrophoneBufferMilliseconds);
        }

        if (requestedFormat is not null)
        {
            builder = builder.WithFormat(requestedFormat);
        }

        // Clear SynchronizationContext around Build() so WasapiRecorder never captures a UI Dispatcher
        // context for RecordingStopped callbacks.
        SynchronizationContext? previousContext = SynchronizationContext.Current;
        if (previousContext is not null)
        {
            SynchronizationContext.SetSynchronizationContext(null);
        }

        try
        {
            return builder.Build();
        }
        finally
        {
            if (previousContext is not null)
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        }
    }

    private static WaveFormat? TryReadMixFormat(MMDevice device)
    {
        try
        {
            using AudioClient audioClient = device.CreateAudioClient();
            return audioClient.MixFormat;
        }
        catch
        {
            return null;
        }
    }

    private static int SafeSampleRate(int sampleRate) =>
        sampleRate is > 0 and <= CaptureWaveFormat.MaxSampleRate ? sampleRate : 48_000;

    private static DataFlow ToNaudioFlow(AudioDeviceFlow flow) => flow switch
    {
        AudioDeviceFlow.Render => DataFlow.Render,
        AudioDeviceFlow.Capture => DataFlow.Capture,
        _ => throw new ArgumentOutOfRangeException(nameof(flow), flow, "Unsupported audio device flow."),
    };

    private static Role DefaultRoleFor(AudioDeviceFlow flow) => flow == AudioDeviceFlow.Render
        ? Role.Multimedia
        : Role.Console;

    private static string SafeFriendlyName(MMDevice device, string fallbackId)
    {
        try
        {
            string name = device.FriendlyName;
            return string.IsNullOrWhiteSpace(name) ? fallbackId : name;
        }
        catch
        {
            return fallbackId;
        }
    }

    private sealed class NaudioCaptureClient : IAudioCaptureClient, IFormatConversionAwareCaptureClient
    {
        private readonly MMDevice device;
        private readonly WasapiRecorder recorder;
        private int disposed;

        public NaudioCaptureClient(
            MMDevice device,
            WasapiRecorder recorder,
            string deviceId,
            CaptureWaveFormat format,
            bool usesConvertedFormat)
        {
            this.device = device;
            this.recorder = recorder;
            DeviceId = deviceId;
            Format = format;
            UsesConvertedFormat = usesConvertedFormat;

            recorder.DataAvailable += OnDataAvailable;
            recorder.RecordingStopped += OnRecordingStopped;
        }

        public string DeviceId { get; }

        public CaptureWaveFormat Format { get; }

        public bool UsesConvertedFormat { get; }

        public event AudioPacketHandler? DataAvailable;

        public event Action<Exception?>? CaptureStopped;

        public void StartCapture()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
            try
            {
                recorder.StartRecording();
            }
            catch (Exception ex) when (ex is not WindowsAudioException)
            {
                throw WindowsAudioErrorMapper.Map(ex, $"Start WASAPI capture on '{DeviceId}'");
            }
        }

        public void StopCapture()
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            try
            {
                if (recorder.CaptureState != CaptureState.Stopped)
                {
                    recorder.StopRecording();
                }
            }
            catch
            {
                // Ignore COM errors when stopping an invalidated endpoint.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            recorder.DataAvailable -= OnDataAvailable;
            recorder.RecordingStopped -= OnRecordingStopped;

            try
            {
                if (recorder.CaptureState != CaptureState.Stopped)
                {
                    recorder.StopRecording();
                }
            }
            catch
            {
                // Always proceed to COM disposal even if StopRecording fails.
            }

            try
            {
                recorder.Dispose();
            }
            finally
            {
                device.Dispose();
            }
        }

        private void OnDataAvailable(
            ReadOnlySpan<byte> buffer,
            AudioClientBufferFlags flags,
            long devicePosition,
            long qpcPosition)
        {
            if (buffer.IsEmpty || Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            // Zero-copy span straight from WASAPI IAudioCaptureClient::GetBuffer. Forward Silent so PCM8
            // receives unsigned 0x80 silence instead of 0x00 (-1.0 DC), and forward DataDiscontinuity/QPC
            // capture timestamps for stall-accurate timeline alignment.
            AudioPacketFlags packetFlags = AudioPacketFlags.None;
            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                packetFlags |= AudioPacketFlags.Silent;
            }

            if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            {
                packetFlags |= AudioPacketFlags.DataDiscontinuity;
            }

            if ((flags & AudioClientBufferFlags.TimestampError) != 0)
            {
                packetFlags |= AudioPacketFlags.TimestampError;
            }

            DataAvailable?.Invoke(buffer, packetFlags, qpcPosition);
        }

        private void OnRecordingStopped(object? sender, StoppedEventArgs e)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            CaptureStopped?.Invoke(e.Exception);
        }
    }

    private sealed class NaudioDeviceNotificationSource : IAudioDeviceNotificationSource
    {
        private readonly MMDeviceEnumerator enumerator;
        private readonly MMDeviceNotificationClient client;
        private int disposed;

        public NaudioDeviceNotificationSource(
            MMDeviceEnumerator enumerator,
            MMDeviceNotificationClient client)
        {
            this.enumerator = enumerator;
            this.client = client;

            client.DefaultDeviceChanged += OnDefaultDeviceChanged;
            client.DeviceRemoved += OnDeviceRemoved;
            client.DeviceStateChanged += OnDeviceStateChanged;
        }

        public event Action<AudioDeviceFlow, string?>? DefaultDeviceChanged;

        public event Action<string>? DeviceRemoved;

        public event Action<string, bool>? DeviceAvailabilityChanged;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            client.DefaultDeviceChanged -= OnDefaultDeviceChanged;
            client.DeviceRemoved -= OnDeviceRemoved;
            client.DeviceStateChanged -= OnDeviceStateChanged;

            try
            {
                client.Dispose();
            }
            finally
            {
                enumerator.Dispose();
            }
        }

        private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                return;
            }

            if (e.Flow == DataFlow.Render && e.Role == Role.Multimedia)
            {
                DefaultDeviceChanged?.Invoke(AudioDeviceFlow.Render, e.DeviceId);
            }
            else if (e.Flow == DataFlow.Capture && e.Role == Role.Console)
            {
                DefaultDeviceChanged?.Invoke(AudioDeviceFlow.Capture, e.DeviceId);
            }
        }

        private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs e)
        {
            if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(e.DeviceId))
            {
                return;
            }

            DeviceRemoved?.Invoke(e.DeviceId);
        }

        private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
        {
            if (Volatile.Read(ref disposed) != 0 || string.IsNullOrWhiteSpace(e.DeviceId))
            {
                return;
            }

            DeviceAvailabilityChanged?.Invoke(e.DeviceId, e.NewState == DeviceState.Active);
        }
    }
}
