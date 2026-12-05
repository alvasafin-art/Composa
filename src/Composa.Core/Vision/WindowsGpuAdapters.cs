using System.Runtime.InteropServices;

namespace Composa.Vision;

/// <summary>Enumerates hardware in the DXGI order used by the DirectML execution provider.</summary>
internal static class WindowsGpuAdapters
{
    internal sealed record Adapter(int Index, string Name, uint Vendor, nuint DedicatedMemory);
    private static readonly Lazy<Adapter[]> adapters = new(Enumerate);
    public static IReadOnlyList<Adapter> Available => adapters.Value;

    private static Adapter[] Enumerate()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        if (CreateDXGIFactory1(in iid, out var factory) < 0) return [];
        try
        {
            var result = new List<Adapter>();
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (var index = 0; enumerate(factory, index, out var adapter) >= 0; index++)
            {
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var description) >= 0 && description.Flags == 0 &&
                        SupportsD3D12(adapter))
                        result.Add(new(index, description.Description, description.Vendor, description.DedicatedVideoMemory));
                }
                finally { Marshal.Release(adapter); }
            }
            return result.OrderByDescending(adapter => adapter.DedicatedMemory).ToArray();
        }
        finally { Marshal.Release(factory); }
    }

    private static bool SupportsD3D12(nint adapter)
    {
        var iid = new Guid("189819f1-1db6-4b57-be54-1821339b85f7"); // ID3D12Device
        return D3D12CreateDevice(adapter, 0xb000, in iid, 0) >= 0;
    }

    private static T Method<T>(nint instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Vendor, Device, Subsystem, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow, LuidHigh, Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(nint factory, int index, out nint adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1(nint adapter, out AdapterDescription description);

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [DllImport("d3d12.dll", ExactSpelling = true)]
    private static extern int D3D12CreateDevice(nint adapter, int featureLevel, in Guid iid, nint device);
}
