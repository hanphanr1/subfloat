using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Compute;

/// <summary>Result of checking whether the host Vulkan loader exposes at least one non-CPU GPU adapter.</summary>
public readonly record struct VulkanDeviceCheckResult(bool HasHardwareGpu, string? DeviceName);

/// <summary>Result of initializing and releasing the native ggml Vulkan backend inside the isolated probe child.</summary>
public readonly record struct VulkanBackendInitResult(int DeviceCount, bool Initialized, string? DeviceDescription);

/// <summary>Testable seam for the in-process logic executed inside <c>SubFloat.exe --probe-gpu</c>.</summary>
public interface IWhisperVulkanProbeBackend
{
    bool IsPlatformSupported { get; }

    bool IsVulkanRuntimePresent { get; }

    RuntimeLibrary? LoadedLibrary { get; }

    bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order);

    string LoadAndGetRuntimeInfo();

    VulkanDeviceCheckResult CheckVulkanDevice();

    VulkanBackendInitResult InitializeVulkanBackend();
}

/// <summary>
/// Entry point invoked by <c>SubFloat.exe --probe-gpu</c> inside an isolated child process.
/// Verifies host Vulkan driver/device availability, loads the Whisper Vulkan native runtime exclusively
/// (no silent CPU fallback), and exercises full ggml Vulkan backend initialization (<c>ggml_backend_vk_init</c>)
/// before freeing it. If a broken driver crashes natively during device or shader-pipeline initialization,
/// the OS terminates this child process and the parent falls back to CPU safely.
/// </summary>
public static class WhisperVulkanProbeWorker
{
    public static int Run(TextWriter output)
        => Run(new DefaultWhisperVulkanProbeBackend(), output);

    public static int Run(IWhisperVulkanProbeBackend backend, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(output);

        if (!backend.IsPlatformSupported)
        {
            return GpuProbeExitCodes.UnsupportedPlatform;
        }

        if (!backend.IsVulkanRuntimePresent)
        {
            return GpuProbeExitCodes.RuntimeMissing;
        }

        if (backend.LoadedLibrary is { } alreadyLoaded && alreadyLoaded != RuntimeLibrary.Vulkan)
        {
            return GpuProbeExitCodes.NativeRuntimeConflict;
        }

        // Check host vulkan-1.dll and physical adapters before invoking Whisper.net's native loader
        // so a missing Vulkan graphics driver yields a clear message instead of a generic loader error.
        VulkanDeviceCheckResult deviceCheck;
        try
        {
            deviceCheck = backend.CheckVulkanDevice();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return GpuProbeExitCodes.VulkanDriverMissing;
        }
        catch (Exception)
        {
            return GpuProbeExitCodes.ProbeError;
        }

        if (!deviceCheck.HasHardwareGpu)
        {
            return GpuProbeExitCodes.NoGpuDevice;
        }

        if (backend.LoadedLibrary is null && !backend.ConfigureBeforeFirstLoad(WhisperComputePolicy.VulkanProbeOnlyOrder))
        {
            return GpuProbeExitCodes.NativeRuntimeConflict;
        }

        try
        {
            _ = backend.LoadAndGetRuntimeInfo();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return GpuProbeExitCodes.LibraryLoadFailed;
        }
        catch (Exception)
        {
            return GpuProbeExitCodes.ProbeError;
        }

        if (backend.LoadedLibrary != RuntimeLibrary.Vulkan)
        {
            return GpuProbeExitCodes.LibraryLoadFailed;
        }

        // Exercise real ggml Vulkan device creation and compute shader pipeline loading inside this isolated child.
        VulkanBackendInitResult backendInit;
        try
        {
            backendInit = backend.InitializeVulkanBackend();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return GpuProbeExitCodes.LibraryLoadFailed;
        }
        catch (Exception)
        {
            return GpuProbeExitCodes.ProbeError;
        }

        if (backendInit.DeviceCount <= 0)
        {
            return GpuProbeExitCodes.NoGpuDevice;
        }

        if (!backendInit.Initialized)
        {
            return GpuProbeExitCodes.LibraryLoadFailed;
        }

        string deviceSummary = GpuProbe.SanitizeText(
            !string.IsNullOrWhiteSpace(backendInit.DeviceDescription)
                ? backendInit.DeviceDescription
                : deviceCheck.DeviceName,
            80);

        string payload = deviceSummary.Length > 0
            ? $"Vulkan ({deviceSummary})"
            : GpuProbeExitCodes.Describe(GpuProbeExitCodes.Success);

        output.WriteLine($"{GpuProbeOptions.SuccessLinePrefix}{payload}");
        return GpuProbeExitCodes.Success;
    }

    private sealed class DefaultWhisperVulkanProbeBackend : IWhisperVulkanProbeBackend
    {
        private readonly string _baseDirectory;
        private readonly DefaultGpuEnvironment _environment;

        public DefaultWhisperVulkanProbeBackend(string? baseDirectory = null)
        {
            _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
                ? AppContext.BaseDirectory
                : baseDirectory;
            _environment = new DefaultGpuEnvironment(_baseDirectory);
        }

        public bool IsPlatformSupported => _environment.IsPlatformSupported;

        public bool IsVulkanRuntimePresent => _environment.IsVulkanRuntimePresent;

        public RuntimeLibrary? LoadedLibrary => WhisperRuntimeControl.Default.LoadedLibrary;

        public bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order)
            => WhisperRuntimeControl.Default.ConfigureBeforeFirstLoad(order);

        public string LoadAndGetRuntimeInfo()
            => WhisperFactory.GetRuntimeInfo() ?? string.Empty;

        public VulkanDeviceCheckResult CheckVulkanDevice()
            => WindowsVulkanDeviceProbe.ProbeHardwareDevice();

        public VulkanBackendInitResult InitializeVulkanBackend()
            => WindowsGgmlVulkanBackendProbe.InitializeAndFree(_baseDirectory);
    }

    /// <summary>
    /// Initializes and immediately frees ggml's Vulkan backend (<c>ggml_backend_vk_init(0)</c>) inside the
    /// isolated probe child process so Vulkan device creation, queue setup, and shader pipeline compilation
    /// (<c>ggml_vk_load_shaders</c>) are proven crash-free before the main process ever enables GPU.
    /// </summary>
    private static class WindowsGgmlVulkanBackendProbe
    {
        private const int DescriptionBufferBytes = 256;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GgmlBackendVkGetDeviceCountDelegate();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint GgmlBackendVkInitDelegate(nuint devNum);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GgmlBackendVkGetDeviceDescriptionDelegate(int device, nint description, nuint descriptionSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GgmlBackendFreeDelegate(nint backend);

        public static VulkanBackendInitResult InitializeAndFree(string baseDirectory)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new VulkanBackendInitResult(DeviceCount: 0, Initialized: false, DeviceDescription: null);
            }

            string vulkanDir = VulkanRuntimeLocator.GetWindowsVulkanDirectory(baseDirectory);
            string ggmlVulkanPath = Path.Combine(vulkanDir, "ggml-vulkan-whisper.dll");
            string ggmlBasePath = Path.Combine(vulkanDir, "ggml-base-whisper.dll");

            if (!NativeLibrary.TryLoad(ggmlBasePath, out nint baseHandle))
            {
                throw new DllNotFoundException("ggml-base-whisper.dll could not be loaded.");
            }

            try
            {
                if (!NativeLibrary.TryLoad(ggmlVulkanPath, out nint vulkanBackendHandle))
                {
                    throw new DllNotFoundException("ggml-vulkan-whisper.dll could not be loaded.");
                }

                try
                {
                    if (!NativeLibrary.TryGetExport(vulkanBackendHandle, "ggml_backend_vk_get_device_count", out nint getCountPtr)
                        || !NativeLibrary.TryGetExport(vulkanBackendHandle, "ggml_backend_vk_init", out nint initPtr)
                        || !NativeLibrary.TryGetExport(baseHandle, "ggml_backend_free", out nint freePtr))
                    {
                        throw new EntryPointNotFoundException("Required ggml Vulkan backend exports were not found.");
                    }

                    bool hasDescription = NativeLibrary.TryGetExport(
                        vulkanBackendHandle,
                        "ggml_backend_vk_get_device_description",
                        out nint getDescPtr);

                    var getDeviceCount = Marshal.GetDelegateForFunctionPointer<GgmlBackendVkGetDeviceCountDelegate>(getCountPtr);
                    var vkInit = Marshal.GetDelegateForFunctionPointer<GgmlBackendVkInitDelegate>(initPtr);
                    var backendFree = Marshal.GetDelegateForFunctionPointer<GgmlBackendFreeDelegate>(freePtr);

                    int deviceCount = getDeviceCount();
                    if (deviceCount <= 0)
                    {
                        return new VulkanBackendInitResult(DeviceCount: 0, Initialized: false, DeviceDescription: null);
                    }

                    nint backend = vkInit(0);
                    if (backend == 0)
                    {
                        return new VulkanBackendInitResult(DeviceCount: deviceCount, Initialized: false, DeviceDescription: null);
                    }

                    try
                    {
                        string? description = null;
                        if (hasDescription)
                        {
                            var getDescription = Marshal.GetDelegateForFunctionPointer<GgmlBackendVkGetDeviceDescriptionDelegate>(getDescPtr);
                            byte[] buffer = new byte[DescriptionBufferBytes];
                            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                            try
                            {
                                getDescription(0, pin.AddrOfPinnedObject(), (nuint)buffer.Length);
                            }
                            finally
                            {
                                pin.Free();
                            }

                            description = ReadUtf8Z(buffer);
                        }

                        return new VulkanBackendInitResult(DeviceCount: deviceCount, Initialized: true, DeviceDescription: description);
                    }
                    finally
                    {
                        backendFree(backend);
                    }
                }
                finally
                {
                    NativeLibrary.Free(vulkanBackendHandle);
                }
            }
            finally
            {
                NativeLibrary.Free(baseHandle);
            }
        }
    }

    /// <summary>
    /// Minimal Vulkan 1.0 physical-device check via <c>vulkan-1.dll</c> run strictly inside the isolated probe child.
    /// Verifies that at least one non-CPU Vulkan adapter exists so software-only rasterizers or headless VMs without
    /// Vulkan GPUs do not report a false pass.
    /// </summary>
    private static class WindowsVulkanDeviceProbe
    {
        private const int VkSuccess = 0;
        private const int VkIncomplete = 5;
        private const uint VkStructureTypeInstanceCreateInfo = 1;
        private const uint VkPhysicalDeviceTypeCpu = 4;
        private const uint MaxEnumeratedDevices = 16;
        private const int PropertiesBufferSize = 2048;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int VkCreateInstanceDelegate(in VkInstanceCreateInfo createInfo, nint allocator, out nint instance);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void VkDestroyInstanceDelegate(nint instance, nint allocator);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int VkEnumeratePhysicalDevicesDelegate(nint instance, ref uint physicalDeviceCount, nint physicalDevices);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void VkGetPhysicalDevicePropertiesDelegate(nint physicalDevice, nint properties);

        public static VulkanDeviceCheckResult ProbeHardwareDevice()
        {
            if (!OperatingSystem.IsWindows())
            {
                return new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null);
            }

            if (!NativeLibrary.TryLoad("vulkan-1.dll", out nint vulkanHandle))
            {
                throw new DllNotFoundException("vulkan-1.dll could not be loaded.");
            }

            try
            {
                if (!NativeLibrary.TryGetExport(vulkanHandle, "vkCreateInstance", out nint createInstancePtr)
                    || !NativeLibrary.TryGetExport(vulkanHandle, "vkDestroyInstance", out nint destroyInstancePtr)
                    || !NativeLibrary.TryGetExport(vulkanHandle, "vkEnumeratePhysicalDevices", out nint enumeratePtr))
                {
                    throw new EntryPointNotFoundException("Required Vulkan 1.0 exports were not found in vulkan-1.dll.");
                }

                bool hasPropertiesExport = NativeLibrary.TryGetExport(vulkanHandle, "vkGetPhysicalDeviceProperties", out nint getPropsPtr);

                var vkCreateInstance = Marshal.GetDelegateForFunctionPointer<VkCreateInstanceDelegate>(createInstancePtr);
                var vkDestroyInstance = Marshal.GetDelegateForFunctionPointer<VkDestroyInstanceDelegate>(destroyInstancePtr);
                var vkEnumeratePhysicalDevices = Marshal.GetDelegateForFunctionPointer<VkEnumeratePhysicalDevicesDelegate>(enumeratePtr);

                var createInfo = new VkInstanceCreateInfo
                {
                    StructureType = VkStructureTypeInstanceCreateInfo,
                };

                int createResult = vkCreateInstance(in createInfo, 0, out nint instance);
                if (createResult != VkSuccess || instance == 0)
                {
                    return new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null);
                }

                try
                {
                    uint deviceCount = 0;
                    int countResult = vkEnumeratePhysicalDevices(instance, ref deviceCount, 0);
                    if ((countResult != VkSuccess && countResult != VkIncomplete) || deviceCount == 0)
                    {
                        return new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null);
                    }

                    if (!hasPropertiesExport)
                    {
                        return new VulkanDeviceCheckResult(HasHardwareGpu: true, DeviceName: null);
                    }

                    uint toFetch = Math.Min(deviceCount, MaxEnumeratedDevices);
                    nint[] devices = new nint[toFetch];
                    GCHandle devicesPin = GCHandle.Alloc(devices, GCHandleType.Pinned);
                    try
                    {
                        int enumResult = vkEnumeratePhysicalDevices(instance, ref toFetch, devicesPin.AddrOfPinnedObject());
                        if ((enumResult != VkSuccess && enumResult != VkIncomplete) || toFetch == 0)
                        {
                            return new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null);
                        }
                    }
                    finally
                    {
                        devicesPin.Free();
                    }

                    var vkGetPhysicalDeviceProperties = Marshal.GetDelegateForFunctionPointer<VkGetPhysicalDevicePropertiesDelegate>(getPropsPtr);
                    byte[] propsBuffer = new byte[PropertiesBufferSize];
                    GCHandle propsPin = GCHandle.Alloc(propsBuffer, GCHandleType.Pinned);
                    try
                    {
                        nint propsPtr = propsPin.AddrOfPinnedObject();
                        for (uint i = 0; i < toFetch; i++)
                        {
                            Array.Clear(propsBuffer);
                            vkGetPhysicalDeviceProperties(devices[i], propsPtr);

                            // Vulkan 1.0 VkPhysicalDeviceProperties layout (no padding in offsets 0..275):
                            //  0: uint32 apiVersion
                            //  4: uint32 driverVersion
                            //  8: uint32 vendorID
                            // 12: uint32 deviceID
                            // 16: uint32 deviceType (4 == VK_PHYSICAL_DEVICE_TYPE_CPU)
                            // 20: char   deviceName[256]
                            uint deviceType = BinaryPrimitives.ReadUInt32LittleEndian(propsBuffer.AsSpan(16, 4));
                            if (deviceType == VkPhysicalDeviceTypeCpu)
                            {
                                continue;
                            }

                            string name = ReadUtf8Z(propsBuffer.AsSpan(20, 256));
                            return new VulkanDeviceCheckResult(HasHardwareGpu: true, DeviceName: name);
                        }
                    }
                    finally
                    {
                        propsPin.Free();
                    }

                    return new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null);
                }
                finally
                {
                    vkDestroyInstance(instance, 0);
                }
            }
            finally
            {
                NativeLibrary.Free(vulkanHandle);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VkInstanceCreateInfo
        {
            public uint StructureType;
            public nint Next;
            public uint Flags;
            public nint ApplicationInfo;
            public uint EnabledLayerCount;
            public nint EnabledLayerNames;
            public uint EnabledExtensionCount;
            public nint EnabledExtensionNames;
        }
    }

    private static string ReadUtf8Z(ReadOnlySpan<byte> bytes)
    {
        int nul = bytes.IndexOf((byte)0);
        ReadOnlySpan<byte> slice = nul >= 0 ? bytes[..nul] : bytes;
        return slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice);
    }
}
