namespace Bread.Desktop.Rendering;

using System.Runtime.InteropServices;
using Avalonia.Platform;

/// <summary>
/// Picks the adapter index Avalonia's Win32/ANGLE backend should use when the dedicated-GPU
/// preference is enabled. A DXGI probe supplies dedicated-memory and software-adapter flags
/// keyed by LUID; the description heuristic remains as a safe fallback when probing fails.
/// </summary>
public static class GpuAdapterSelector
{
    private const uint DxgiAdapterFlagRemote = 0x1;
    private const uint DxgiAdapterFlagSoftware = 0x2;

    private static readonly Guid DxgiFactory1Guid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>
    /// Returns a valid index into <paramref name="adapters"/>, preferring a dedicated GPU and
    /// falling back to index 0 when the list is empty or nothing better can be identified.
    /// </summary>
    public static int SelectIndex(IReadOnlyList<PlatformGraphicsDeviceAdapterDescription> adapters)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        if (adapters.Count == 0)
        {
            return 0;
        }

        Dictionary<AdapterLuidKey, AdapterProbeInfo> probe;
        try
        {
            probe = TryProbeDxgiAdapters();
        }
        catch
        {
            probe = new Dictionary<AdapterLuidKey, AdapterProbeInfo>();
        }

        var bestIndex = 0;
        var bestScore = long.MinValue;
        for (var index = 0; index < adapters.Count; index++)
        {
            var adapter = adapters[index];
            if (adapter is null)
            {
                continue;
            }

            AdapterProbeInfo? info = null;
            if (probe.Count > 0 && TryReadLuid(adapter.DeviceLuid, out var luid))
            {
                probe.TryGetValue(luid, out info);
            }

            var score = ScoreAdapter(adapter.Description ?? string.Empty, info);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = index;
            }
        }

        return bestIndex;
    }

    private static long ScoreAdapter(string description, AdapterProbeInfo? info)
    {
        var lower = description.ToLowerInvariant();
        var flaggedSoftware = info is not null && info.Flags != 0 && (info.Flags & (DxgiAdapterFlagSoftware | DxgiAdapterFlagRemote)) != 0;
        if (flaggedSoftware || LooksLikeSoftwareAdapter(lower))
        {
            return -4_000_000_000L;
        }

        long score = 0;
        if (info is not null && info.DedicatedVideoMemory > 0)
        {
            // Discrete GPUs expose dedicated VRAM; integrated adapters usually report none or
            // a small carve-out. Prefer more dedicated memory within the discrete tier.
            score += 1_000_000_000L;
            var dedicatedMegabytes = Math.Min((long)(info.DedicatedVideoMemory / (1024UL * 1024UL)), 1_000_000L);
            score += dedicatedMegabytes * 1_000L;
        }

        if (LooksLikeDiscreteBrand(lower))
        {
            score += 2_000_000_000L;
        }
        else if (LooksLikeIntegratedBrand(lower))
        {
            score -= 500_000_000L;
        }

        if (info is not null && info.SharedSystemMemory > 0)
        {
            var sharedMegabytes = Math.Min((long)(info.SharedSystemMemory / (1024UL * 1024UL)), 250_000L);
            score += sharedMegabytes;
        }

        return score;
    }

    private static bool LooksLikeSoftwareAdapter(string lowerDescription) =>
        lowerDescription.Contains("microsoft basic", StringComparison.Ordinal)
        || lowerDescription.Contains("basic render", StringComparison.Ordinal)
        || lowerDescription.Contains("warp", StringComparison.Ordinal)
        || lowerDescription.Contains("software", StringComparison.Ordinal)
        || lowerDescription.Contains("llvmpipe", StringComparison.Ordinal);

    private static bool LooksLikeDiscreteBrand(string lowerDescription) =>
        lowerDescription.Contains("nvidia", StringComparison.Ordinal)
        || lowerDescription.Contains("geforce", StringComparison.Ordinal)
        || lowerDescription.Contains("rtx", StringComparison.Ordinal)
        || lowerDescription.Contains("gtx", StringComparison.Ordinal)
        || lowerDescription.Contains("quadro", StringComparison.Ordinal)
        || lowerDescription.Contains("tesla", StringComparison.Ordinal)
        || lowerDescription.Contains("radeon rx", StringComparison.Ordinal)
        || lowerDescription.Contains("radeon pro", StringComparison.Ordinal)
        || lowerDescription.Contains("firepro", StringComparison.Ordinal)
        || lowerDescription.Contains("intel arc", StringComparison.Ordinal)
        || lowerDescription.Contains("arc(tm)", StringComparison.Ordinal)
        || lowerDescription.Contains("arc a", StringComparison.Ordinal)
        || lowerDescription.Contains("arc b", StringComparison.Ordinal);

    private static bool LooksLikeIntegratedBrand(string lowerDescription) =>
        lowerDescription.Contains("intel(r) uhd", StringComparison.Ordinal)
        || lowerDescription.Contains("intel(r) iris", StringComparison.Ordinal)
        || lowerDescription.Contains("uhd graphics", StringComparison.Ordinal)
        || lowerDescription.Contains("iris xe", StringComparison.Ordinal)
        || lowerDescription.Contains("radeon(tm) graphics", StringComparison.Ordinal)
        || lowerDescription.Contains("radeon graphics", StringComparison.Ordinal)
        || lowerDescription.Contains("vega", StringComparison.Ordinal)
        || lowerDescription.Contains("adreno", StringComparison.Ordinal);

    private static bool TryReadLuid(byte[]? luidBytes, out AdapterLuidKey luid)
    {
        luid = default;
        if (luidBytes is null || luidBytes.Length < 8)
        {
            return false;
        }

        var low = BitConverter.ToUInt32(luidBytes, 0);
        var high = BitConverter.ToInt32(luidBytes, 4);
        if (low == 0 && high == 0)
        {
            return false;
        }

        luid = new AdapterLuidKey(low, high);
        return true;
    }

    private static Dictionary<AdapterLuidKey, AdapterProbeInfo> TryProbeDxgiAdapters()
    {
        var adapters = new Dictionary<AdapterLuidKey, AdapterProbeInfo>();
        try
        {
            var factoryGuid = DxgiFactory1Guid;
            var hr = CreateDXGIFactory1(ref factoryGuid, out var factory);
            if (hr != 0 || factory is null)
            {
                return adapters;
            }

            try
            {
                for (uint index = 0; index < 128; index++)
                {
                    var enumHr = factory.EnumAdapters1(index, out var adapter);
                    if (enumHr != 0 || adapter is null)
                    {
                        break;
                    }

                    try
                    {
                        if (adapter.GetDesc1(out var desc) == 0)
                        {
                            var key = new AdapterLuidKey(desc.AdapterLuid.LowPart, desc.AdapterLuid.HighPart);
                            adapters[key] = new AdapterProbeInfo(
                                desc.Description ?? string.Empty,
                                desc.Flags,
                                (ulong)desc.DedicatedVideoMemory,
                                (ulong)desc.SharedSystemMemory);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(adapter);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            // DXGI probing is an optimization only; the description heuristic still works.
        }

        return adapters;
    }

    private readonly record struct AdapterLuidKey(uint LowPart, int HighPart);

    private sealed record AdapterProbeInfo(
        string Description,
        uint Flags,
        ulong DedicatedVideoMemory,
        ulong SharedSystemMemory);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeLuid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeAdapterDesc1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string? Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public NativeLuid AdapterLuid;
        public uint Flags;
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiAdapter1
    {
        [PreserveSig]
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);

        [PreserveSig]
        int SetPrivateDataInterface(ref Guid name, IntPtr value);

        [PreserveSig]
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);

        [PreserveSig]
        int GetParent(ref Guid riid, out IntPtr parent);

        [PreserveSig]
        int EnumOutputs(uint output, out IntPtr outputInterface);

        [PreserveSig]
        int GetDesc(IntPtr desc);

        [PreserveSig]
        int CheckInterfaceSupport(ref Guid interfaceName, out long umdVersion);

        [PreserveSig]
        int GetDesc1(out NativeAdapterDesc1 desc);
    }

    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDxgiFactory1
    {
        [PreserveSig]
        int SetPrivateData(ref Guid name, uint dataSize, IntPtr data);

        [PreserveSig]
        int SetPrivateDataInterface(ref Guid name, IntPtr value);

        [PreserveSig]
        int GetPrivateData(ref Guid name, ref uint dataSize, IntPtr data);

        [PreserveSig]
        int GetParent(ref Guid riid, out IntPtr parent);

        [PreserveSig]
        int EnumAdapters(uint index, out IntPtr adapter);

        [PreserveSig]
        int MakeWindowAssociation(IntPtr windowHandle, uint flags);

        [PreserveSig]
        int GetWindowAssociation(out IntPtr windowHandle);

        [PreserveSig]
        int CreateSwapChain(IntPtr device, IntPtr desc, out IntPtr swapChain);

        [PreserveSig]
        int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);

        [PreserveSig]
        int EnumAdapters1(uint index, out IDxgiAdapter1? adapter);

        [PreserveSig]
        bool IsCurrent();
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IDxgiFactory1? factory);
}
