using System.Runtime.InteropServices;

namespace memctl;

/// <summary>DXGI 枚举到的一块适配器。容量与 LUID 是这里唯一要的东西。</summary>
public sealed class DxgiAdapterInfo
{
    public string Name;
    public uint VendorId;
    public uint DeviceId;
    /// <summary>专用显存容量（字节）。</summary>
    public ulong DedicatedBytes;
    /// <summary>共享系统内存上限（字节）。</summary>
    public ulong SharedBytes;
    /// <summary>LUID 原值：低 32 位是 LowPart，高 32 位是 HighPart。</summary>
    public long Luid;
}

/// <summary>
/// 适配器枚举。只调 IDXGIFactory::EnumAdapters 和 IDXGIAdapter::GetDesc，
/// 不建设备、不碰渲染——要的只有"这块卡有多少专用显存、LUID 是什么"。
/// LUID 是把 DXGI 的容量和性能计数器的用量对到同一块卡上的唯一钥匙：
/// PDH 适配器实例名形如 luid_0x00000000_0x0000DC33_phys_0，与 AdapterLuid 的
/// 低 32 位 / 高 32 位一一对应。
///
/// 为什么不用 EnumAdapters1 / GetDesc1：在 Windows 10 22H2 + NVIDIA 32.0.16.2101 的
/// 实测环境里，CreateDXGIFactory1 返回的工厂调 EnumAdapters1 会报 0x887A0001
/// （DXGI_ERROR_INVALID_CALL），而同一工厂的 EnumAdapters + GetDesc 正常。
/// 容量判断用不到 Flags，EnumAdapters 足够；软件适配器改按厂商号过滤。
///
/// 容量只认 DXGI：WMI 的 AdapterRAM 是 uint32 封顶，8 GB 卡最多报 4 GB，不能用于容量判断；
/// 注册表 qwMemorySize 不是所有驱动都会写，也不能依赖。
///
/// 虚表槽位顺序：IDXGIObject 的四个方法按 dxgi.h 是 SetPrivateData / SetPrivateDataInterface /
/// GetPrivateData / GetParent。没用到的方法也要占位，少一个槽位后面全错。
/// </summary>
internal static class Dxgi
{
    public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    /// <summary>Microsoft Basic Render Driver / WARP 的 PCI 厂商号。</summary>
    private const uint VendorMicrosoft = 0x1414;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DXGI_ADAPTER_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;       // LUID = { DWORD LowPart; LONG HighPart; }，小端下低 32 位在前
    }

    // 注意：接口 GUID 必须是 IDXGIFactory1（CreateDXGIFactory1 只接受它），
    // 但这里只声明到 IDXGIFactory 的 8 个方法——EnumAdapters 与 GetDesc 已经够用。
    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject
        [PreserveSig] int SetPrivateData(ref Guid guid, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid guid, IntPtr unk);
        [PreserveSig] int GetPrivateData(ref Guid guid, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid guid, out IntPtr parent);
        // IDXGIFactory
        [PreserveSig] int EnumAdapters(uint index, out IDXGIAdapter adapter);
        [PreserveSig] int MakeWindowAssociation(IntPtr hWnd, uint flags);
        [PreserveSig] int CreateSwapChain(IntPtr a, IntPtr b, IntPtr c, IntPtr d);
        [PreserveSig] int CreateSoftwareAdapter(IntPtr module, out IntPtr adapter);
    }

    [ComImport, Guid("2411e7e1-12ac-4ccf-bd14-9798e8534dc0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter
    {
        // IDXGIObject（与 IDXGIFactory1 完全相同的 4 个，一个都不能省）
        [PreserveSig] int SetPrivateData(ref Guid guid, uint size, IntPtr data);
        [PreserveSig] int SetPrivateDataInterface(ref Guid guid, IntPtr unk);
        [PreserveSig] int GetPrivateData(ref Guid guid, ref uint size, IntPtr data);
        [PreserveSig] int GetParent(ref Guid guid, out IntPtr parent);
        // IDXGIAdapter
        [PreserveSig] int EnumOutputs(uint index, out IntPtr output);
        [PreserveSig] int GetDesc(out DXGI_ADAPTER_DESC desc);
        [PreserveSig] int CheckInterfaceSupport(ref Guid guid, out long version);
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IDXGIFactory1 factory);

    /// <summary>
    /// 枚举非软件适配器。失败时返回 null 并给出原因，绝不抛异常——
    /// 显存拿不到只是"无法判定"，不能让整轮采样挂掉。
    /// </summary>
    public static List<DxgiAdapterInfo> Enumerate(out string error)
    {
        error = null;
        List<DxgiAdapterInfo> list = new List<DxgiAdapterInfo>();
        IDXGIFactory1 factory = null;
        try
        {
            Guid iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
            int hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr != 0 || factory == null)
            {
                error = "CreateDXGIFactory1 失败 0x" + hr.ToString("X8");
                return null;
            }

            for (uint i = 0; ; i++)
            {
                IDXGIAdapter adapter = null;
                try
                {
                    hr = factory.EnumAdapters(i, out adapter);
                    if (hr == DXGI_ERROR_NOT_FOUND) break;
                    if (hr != 0 || adapter == null)
                    {
                        error = "EnumAdapters 失败 0x" + hr.ToString("X8");
                        break;
                    }

                    DXGI_ADAPTER_DESC desc;
                    if (adapter.GetDesc(out desc) != 0) continue;
                    // 软件适配器（Microsoft Basic Render Driver 之类）没有真实专用显存，列出来只会干扰判断
                    if (desc.VendorId == VendorMicrosoft) continue;

                    list.Add(new DxgiAdapterInfo
                    {
                        Name = desc.Description ?? "",
                        VendorId = desc.VendorId,
                        DeviceId = desc.DeviceId,
                        DedicatedBytes = (ulong)desc.DedicatedVideoMemory.ToUInt64(),
                        SharedBytes = (ulong)desc.SharedSystemMemory.ToUInt64(),
                        Luid = desc.AdapterLuid
                    });
                }
                catch (Exception ex)
                {
                    error = "枚举适配器异常：" + ex.Message;
                    break;
                }
                finally
                {
                    if (adapter != null)
                    {
                        try { if (OperatingSystem.IsWindows()) Marshal.ReleaseComObject(adapter); } catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (factory != null)
            {
                try { if (OperatingSystem.IsWindows()) Marshal.ReleaseComObject(factory); } catch { }
            }
        }

        if (list.Count == 0 && error == null) error = "DXGI 没有枚举到非软件适配器";
        return list.Count > 0 ? list : null;
    }
}
