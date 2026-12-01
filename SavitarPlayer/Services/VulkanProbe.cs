using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace SavitarPlayer.Services;

public sealed record VulkanDeviceInfo(
    int Index,
    string Name,
    int DeviceType,
    ulong DeviceLocalBytes,
    uint ComputeQueues,
    uint ApiVersion,
    uint VendorId,
    uint DeviceId = 0,
    int PciDomain = -1,
    int PciBus = -1,
    int PciDevice = -1,
    int PciFunction = -1,
    uint DriverVersion = 0,
    string DriverName = "",
    string DriverInfo = "")
{
    public string? PciAddress =>
        PciBus < 0 || PciDevice < 0
            ? null
            : $"{PciDomain:x4}:{PciBus:x2}:{PciDevice:x2}.{Math.Max(PciFunction, 0)}";

    public string TypeLabel => DeviceType switch
    {
        0 => "other",
        1 => "integrated",
        2 => "discrete",
        3 => "virtual",
        4 => "cpu",
        _ => "unknown",
    };

    public double DeviceLocalGb => DeviceLocalBytes / 1073741824.0;

    /// <summary>
    /// The vendor a PCI id names. The three that matter for the compute pack have
    /// their own spelling; anything else keeps its id rather than guessing at a
    /// brand, because a wrong vendor in a report sends the next reader the wrong way.
    /// </summary>
    public string VendorLabel => VendorId switch
    {
        0x1002 => "AMD",
        0x10DE => "NVIDIA",
        0x8086 => "Intel",
        0x13B5 => "ARM",
        0x5143 => "Qualcomm",
        0x1010 => "Imagination",
        0x1414 => "Microsoft",
        0 => "unknown",
        var id => $"vendor 0x{id:x4}",
    };

    /// <summary>
    /// The packed <c>driverVersion</c> read the way Vulkan's own macros read it:
    /// a variant in the top three bits, then 7 bits of major, 10 of minor and 12
    /// of patch. A driver that reports no variant (every desktop one) prints the
    /// three parts, because <c>0.25.2.0</c> would read as a mistake.
    /// </summary>
    /// <summary>
    /// The API level the device supports, packed the same way as the driver
    /// version. Kept beside it because they are different numbers: a report that
    /// prints only the driver's would read as the API's (<c>2.0.416</c> is an
    /// Adrenalin build, not a Vulkan version).
    /// </summary>
    public string ApiVersionLabel =>
        $"{ApiVersion >> 22}.{(ApiVersion >> 12) & 0x3FF}.{ApiVersion & 0xFFF}";

    public string DriverVersionLabel
    {
        get
        {
            var variant = (int)((DriverVersion >> 29) & 0x7);
            var major = (int)((DriverVersion >> 22) & 0x7F);
            var minor = (int)((DriverVersion >> 12) & 0x3FF);
            var patch = (int)(DriverVersion & 0xFFF);
            return variant > 0
                ? $"{variant}.{major}.{minor}.{patch}"
                : $"{major}.{minor}.{patch}";
        }
    }
}

public static class VulkanProbe
{
    private const int VkStructureTypeApplicationInfo = 0;
    private const int VkStructureTypeInstanceCreateInfo = 1;
    private const uint VkApiVersion10 = 1u << 22;
    private const uint VkApiVersion11 = (1u << 22) | (1u << 12);
    private const int VkStructureTypePhysicalDeviceProperties2 = 1000059001;
    private const int VkStructureTypePciBusInfo = 1000212000;
    private const int VkStructureTypeDriverProperties = 1000196000;
    private const uint VkQueueComputeBit = 2;
    private const uint VkMemoryHeapDeviceLocalBit = 1;
    private const int VkSuccess = 0;
    private const int VkIncomplete = 5;
    private const int MaxDevices = 32;
    private const int MaxMemoryHeaps = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct VkApplicationInfo
    {
        public int sType;
        public nint pNext;
        public nint pApplicationName;
        public uint applicationVersion;
        public nint pEngineName;
        public uint engineVersion;
        public uint apiVersion;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VkInstanceCreateInfo
    {
        public int sType;
        public nint pNext;
        public uint flags;
        public nint pApplicationInfo;
        public uint enabledLayerCount;
        public nint ppEnabledLayerNames;
        public uint enabledExtensionCount;
        public nint ppEnabledExtensionNames;
    }

    private static readonly object Gate = new();
    private static bool _probed;
    private static bool _logged;
    private static VulkanDeviceInfo? _selected;
    private static IReadOnlyList<VulkanDeviceInfo> _devices = Array.Empty<VulkanDeviceInfo>();
    private static string? _error;

    public static int PreferredDeviceIndex
    {
        get
        {
            EnsureProbed();
            return _selected?.Index ?? -1;
        }
    }

    public static VulkanDeviceInfo? Selected
    {
        get
        {
            EnsureProbed();
            return _selected;
        }
    }

    public static IReadOnlyList<VulkanDeviceInfo> Devices
    {
        get
        {
            EnsureProbed();
            return _devices;
        }
    }

    public static string? Error
    {
        get
        {
            EnsureProbed();
            return _error;
        }
    }

    /// <summary>
    /// Whether this machine can give mpv a vulkan device at all.
    ///
    /// The player asks mpv for <c>--gpu-api=vulkan</c> because libplacebo caches the
    /// compiled SPIR-V for a user shader there, where d3d11 re-runs <c>D3DCompile</c>
    /// over the generated HLSL (ArtCNN: 0.5 s against 14 s,
    /// <c>bench/shadercache-backend.py</c>). mpv does not fall back on its own: with
    /// no device it exits with "Error opening/initializing the selected video_out
    /// (--vo) device" and the player would have no picture - on exactly the old
    /// machine that can least afford a guess. So the same probe that picks RIFE's
    /// device answers this, and d3d11 is the fallback.
    ///
    /// It proves a device exists, not that mpv can present on it; a driver too old
    /// for what libplacebo needs would still fail, but the missing-driver case is the
    /// one that kills playback outright.
    /// </summary>
    public static bool Available => Devices.Count > 0;

    private static void EnsureProbed()
    {
        lock (Gate)
        {
            if (_probed)
                return;

            _probed = true;
            try
            {
                _devices = Enumerate();
                _selected = Pick(_devices);
            }
            catch (Exception ex)
            {
                _error = ex.Message;
            }

            if (!_logged)
            {
                _logged = true;
                LogSummary();
            }
        }
    }

    private static VulkanDeviceInfo? Pick(IReadOnlyList<VulkanDeviceInfo> devices)
    {
        if (devices.Count == 0)
            return null;

        return (from device in devices
                orderby device.DeviceType switch
                {
                    2 => 0,
                    1 => 1,
                    3 => 2,
                    0 => 3,
                    _ => 4,
                }, device.DeviceLocalBytes descending, device.Index
                select device).First();
    }

    private static void LogSummary()
    {
        if (_devices.Count == 0)
        {
            AppLog.Write("gpu probe: no Vulkan device found" +
                         (_error is null ? string.Empty : $" · {_error}") +
                         " · RIFE uses the plugin default");
            return;
        }

        if (_devices.Count > 1)
        {
            AppLog.Write("gpu probe: " + string.Join(" · ",
                _devices.Select(device =>
                    $"{device.Index}={device.Name} ({device.TypeLabel}, {device.DeviceLocalGb:0.#} GB)")));
        }

        var selected = _selected!;
        var text = $"gpu probe: {selected.Name} · {selected.TypeLabel} · " +
                   $"{selected.DeviceLocalGb:0.#} GB device-local · {selected.ComputeQueues} " +
                   $"compute queue(s) · device {selected.Index} of {_devices.Count} · " +
                   $"RIFE pinned to {selected.Index} · pci {selected.VendorId:x4}:{selected.DeviceId:x4}";
        AppLog.Write(text + (selected.PciAddress is not null ? $" @ {selected.PciAddress}" : " (no pci address)"));
    }

    private static IReadOnlyList<VulkanDeviceInfo> Enumerate()
    {
        var devices = new List<VulkanDeviceInfo>(4);
        nint instance = IntPtr.Zero;
        var appInfo = Marshal.AllocHGlobal(Marshal.SizeOf<VkApplicationInfo>());
        try
        {
            Marshal.StructureToPtr(new VkApplicationInfo { sType = 0, apiVersion = VkApiVersion11 }, appInfo, false);
            var createInfo = new VkInstanceCreateInfo { sType = VkStructureTypeInstanceCreateInfo, pApplicationInfo = appInfo };
            var result = vkCreateInstance(ref createInfo, IntPtr.Zero, out instance);
            if (result != VkSuccess || instance == IntPtr.Zero)
            {
                // A 1.0 loader or driver still gives us the device list.
                Marshal.StructureToPtr(new VkApplicationInfo { sType = 0, apiVersion = VkApiVersion10 }, appInfo, false);
                result = vkCreateInstance(ref createInfo, IntPtr.Zero, out instance);
            }

            if (result != VkSuccess || instance == IntPtr.Zero)
            {
                _error = $"Vulkan loader returned {result}";
                return devices;
            }

            uint count = 0;
            result = vkEnumeratePhysicalDevices(instance, ref count, IntPtr.Zero);
            if ((result != VkSuccess && result != VkIncomplete) || count == 0)
            {
                _error = $"Vulkan reported {count} device(s) ({result})";
                return devices;
            }

            count = Math.Min(count, MaxDevices);
            var handles = Marshal.AllocHGlobal(IntPtr.Size * (int)count);
            try
            {
                result = vkEnumeratePhysicalDevices(instance, ref count, handles);
                if (result != VkSuccess && result != VkIncomplete)
                {
                    _error = $"Vulkan device list failed ({result})";
                    return devices;
                }

                for (var i = 0; i < count; i++)
                {
                    var handle = Marshal.ReadIntPtr(handles, i * IntPtr.Size);
                    if (handle != IntPtr.Zero)
                        devices.Add(ReadDevice(i, handle));
                }

                return devices;
            }
            finally
            {
                Marshal.FreeHGlobal(handles);
            }
        }
        finally
        {
            if (instance != IntPtr.Zero)
                vkDestroyInstance(instance, IntPtr.Zero);
            Marshal.FreeHGlobal(appInfo);
        }
    }

    private static VulkanDeviceInfo ReadDevice(int index, nint handle)
    {
        var props = Marshal.AllocHGlobal(2048);
        var memory = Marshal.AllocHGlobal(1024);
        var driver = Marshal.AllocHGlobal(DriverStructBytes);
        nint queues = IntPtr.Zero;
        try
        {
            var pci = Marshal.AllocHGlobal(64);
            bool chained;
            try
            {
                for (var i = 0; i < 2048; i++)
                    Marshal.WriteByte(props, i, 0);
                for (var i = 0; i < 64; i++)
                    Marshal.WriteByte(pci, i, 0);
                for (var i = 0; i < DriverStructBytes; i++)
                    Marshal.WriteByte(driver, i, 0);
                for (var i = 16; i < 32; i += 4)
                    Marshal.WriteInt32(pci, i, -1);

                // Properties2 with a PciBusInfo pNext: the chain gives the PCI
                // address, which is what pins the same card in PyTorch. Behind it
                // sits a DriverProperties struct (VK_KHR_driver_properties, core
                // in 1.2) whose driverName/driverInfo are the strings a report
                // needs to name a driver build. A driver without the extension
                // leaves the struct alone, so the buffer reads back as empty text
                // rather than as a guess - hence no version check here.
                Marshal.WriteInt32(props, 0, VkStructureTypePhysicalDeviceProperties2);
                Marshal.WriteInt32(pci, 0, VkStructureTypePciBusInfo);
                Marshal.WriteInt32(driver, 0, VkStructureTypeDriverProperties);
                Marshal.WriteIntPtr(props, 8, pci);
                Marshal.WriteIntPtr(pci, 8, driver);
                vkGetPhysicalDeviceProperties2(handle, props);
                chained = true;
            }
            catch (Exception)
            {
                chained = false;
                for (var i = 0; i < 2048; i++)
                    Marshal.WriteByte(props, i, 0);
                vkGetPhysicalDeviceProperties(handle, props);
            }

            var baseOffset = chained ? 16 : 0;
            var apiVersion = (uint)Marshal.ReadInt32(props, baseOffset);
            var vendorId = (uint)Marshal.ReadInt32(props, baseOffset + 8);
            var deviceId = (uint)Marshal.ReadInt32(props, baseOffset + 12);
            var deviceType = Marshal.ReadInt32(props, baseOffset + 16);
            var driverVersion = (uint)Marshal.ReadInt32(props, baseOffset + 4);
            var driverName = chained ? ReadCString(driver, 20) : string.Empty;
            var driverInfo = chained ? ReadCString(driver, 276) : string.Empty;
            var name = Marshal.PtrToStringAnsi(IntPtr.Add(props, baseOffset + 20)) ?? "Vulkan device";
            var pciDomain = chained ? Marshal.ReadInt32(pci, 16) : -1;
            var pciBus = chained ? Marshal.ReadInt32(pci, 20) : -1;
            var pciDevice = chained ? Marshal.ReadInt32(pci, 24) : -1;
            var pciFunction = chained ? Marshal.ReadInt32(pci, 28) : -1;

            vkGetPhysicalDeviceMemoryProperties(handle, memory);
            var heaps = Math.Min((uint)Marshal.ReadInt32(memory, 260), MaxMemoryHeaps);
            ulong deviceLocal = 0;
            for (var i = 0; i < heaps; i++)
            {
                var heap = 264 + i * 16;
                var size = (ulong)Marshal.ReadInt64(memory, heap);
                if ((Marshal.ReadInt32(memory, heap + 8) & VkMemoryHeapDeviceLocalBit) != 0)
                    deviceLocal += size;
            }

            uint compute = 0;
            uint families = 0;
            vkGetPhysicalDeviceQueueFamilyProperties(handle, ref families, IntPtr.Zero);
            if (families != 0)
            {
                queues = Marshal.AllocHGlobal((int)(families * 24));
                vkGetPhysicalDeviceQueueFamilyProperties(handle, ref families, queues);
                for (var i = 0; i < families; i++)
                {
                    var family = i * 24;
                    var flags = Marshal.ReadInt32(queues, family);
                    var count = (uint)Marshal.ReadInt32(queues, family + 4);
                    if ((flags & VkQueueComputeBit) != 0)
                        compute += count;
                }
            }

            return new VulkanDeviceInfo(index, name, deviceType, deviceLocal, compute, apiVersion,
                vendorId, deviceId, pciDomain, pciBus, pciDevice, pciFunction,
                driverVersion, driverName, driverInfo);
        }
        finally
        {
            if (queues != IntPtr.Zero)
                Marshal.FreeHGlobal(queues);
            Marshal.FreeHGlobal(driver);
            Marshal.FreeHGlobal(memory);
            Marshal.FreeHGlobal(props);
        }
    }

    /// <summary>
    /// VkPhysicalDeviceDriverProperties: sType, pNext, driverID, then two 256-byte
    /// strings and a 4-byte conformance version, so 20 + 256 + 256 = 532 and the
    /// allocation rounds that up.
    /// </summary>
    private const int DriverStructBytes = 544;

    /// <summary>A NUL-terminated ASCII string inside a struct we filled in ourselves.</summary>
    private static string ReadCString(nint buffer, int offset)
    {
        var text = Marshal.PtrToStringAnsi(IntPtr.Add(buffer, offset));
        return text?.Trim() ?? string.Empty;
    }

    [DllImport("vulkan-1.dll")]
    private static extern int vkCreateInstance(ref VkInstanceCreateInfo createInfo, nint allocator, out nint instance);

    [DllImport("vulkan-1.dll")]
    private static extern void vkDestroyInstance(nint instance, nint allocator);

    [DllImport("vulkan-1.dll")]
    private static extern int vkEnumeratePhysicalDevices(nint instance, ref uint count, nint devices);

    [DllImport("vulkan-1.dll")]
    private static extern void vkGetPhysicalDeviceProperties(nint device, nint properties);

    [DllImport("vulkan-1.dll")]
    private static extern void vkGetPhysicalDeviceProperties2(nint device, nint properties);

    [DllImport("vulkan-1.dll")]
    private static extern void vkGetPhysicalDeviceMemoryProperties(nint device, nint memory);

    [DllImport("vulkan-1.dll")]
    private static extern void vkGetPhysicalDeviceQueueFamilyProperties(nint device, ref uint count, nint properties);
}
