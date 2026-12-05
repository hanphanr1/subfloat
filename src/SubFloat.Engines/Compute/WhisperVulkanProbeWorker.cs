using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Compute;

/// <summary>Result of checking whether the host Vulkan loader exposes at least one non-CPU GPU adapter.</summary>
public readonly record struct VulkanDeviceCheckResult(bool HasHardwareGpu, string? DeviceName);

/// <summary>Testable seam for the in-process logic executed inside <c>SubFloat.exe --probe-gpu</c>.</summary>
public interface IWhisperVulkanProbeBackend
{
    bool IsPlatformSupported { get; }

    bool IsVulkanRuntimePresent { get; }

    RuntimeLibrary? LoadedLibrary { get; }

    bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order);

    string LoadAndGetRuntimeInfo();

    VulkanDeviceCheckResult CheckVulkanDevice();
}

/// <summary>
/// Entry point invoked by <c>SubFloat.exe --probe-gpu</c> inside an isolated child process.
/// Loads the Whisper Vulkan native runtime exclusively (no silent CPU fallback) and verifies that a real
/// non-CPU Vulkan adapter is present. If a broken driver crashes natively, the OS terminates this child
/// process and the parent falls back to CPU safely.
/// </summary>
public static class WhisperVulkanProbeWorker
{
    public static int Run(TextWriter? output = null)
        => Run(new DefaultWhisperVulkanProbeBackend(), output);

    public static int Run(IWhisperVulkanProbeBackend backend, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(backend);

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

        VulkanDeviceCheckResult deviceCheck;
        try
        {
            deviceCheck = backend.CheckVulkanDevice();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return GpuProbeExitCodes.LibraryLoadFailed;
        }
        catch (Exception)
        {
            return GpuProbeExitCodes.ProbeError;
        }

        if (!deviceCheck.HasHardwareGpu)
        {
            return GpuProbeExitCodes.NoGpuDevice;
        }

        if (output is not null)
        {
            string deviceSummary = GpuProbe.SanitizeText(deviceCheck.DeviceName, 80);
            string payload = deviceSummary.Length > 0
                ? $"Vulkan ({deviceSummary})"
                : GpuProbeExitCodes.Describe(GpuProbeExitCodes.Success);

            output.WriteLine($"{GpuProbeOptions.SuccessLinePrefix}{payload}");
        }

        return GpuProbeExitCodes.Success;
    }

    private sealed class DefaultWhisperVulkanProbeBackend : IWhisperVulkanProbeBackend
    {
        private readonly DefaultGpuEnvironment _environment = new();

        public bool IsPlatformSupported => _environment.IsPlatformSupported;

        public bool IsVulkanRuntimePresent => _environment.IsVulkanRuntimePresent;

        public RuntimeLibrary? LoadedLibrary => WhisperRuntimeControl.Default.LoadedLibrary;

        public bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order)
            => WhisperRuntimeControl.Default.ConfigureBeforeFirstLoad(order);

        public string LoadAndGetRuntimeInfo()
            => WhisperFactory.GetRuntimeInfo() ?? string.Empty;

        public VulkanDeviceCheckResult CheckVulkanDevice()
            => WindowsVulkanDeviceProbe.ProbeHardwareDevice();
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

        private static string ReadUtf8Z(ReadOnlySpan<byte> bytes)
        {
            int nul = bytes.IndexOf((byte)0);
            ReadOnlySpan<byte> slice = nul >= 0 ? bytes[..nul] : bytes;
            return slice.IsEmpty ? string.Empty : Encoding.UTF8.GetString(slice);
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
}
