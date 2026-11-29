using System.Runtime.InteropServices;

namespace SampAccountManager.Services;

/// <summary>P/Invoke catre wintun.dll (WintunCreateAdapter etc.). Driverul e livrat cu PIA.</summary>
internal static class WintunNative
{
    private const string Dll = "wintun.dll";

    [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr WintunCreateAdapter(string name, string tunnelType, IntPtr requestedGuid);

    [DllImport(Dll, SetLastError = true)]
    internal static extern void WintunCloseAdapter(IntPtr adapter);

    [DllImport(Dll, SetLastError = true)]
    internal static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    [DllImport(Dll, SetLastError = true)]
    internal static extern void WintunEndSession(IntPtr session);

    [DllImport(Dll, SetLastError = true)]
    internal static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    [DllImport(Dll, SetLastError = true)]
    internal static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    [DllImport(Dll, SetLastError = true)]
    internal static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    [DllImport(Dll, SetLastError = true)]
    internal static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    [DllImport(Dll, SetLastError = true)]
    internal static extern void WintunSendPacket(IntPtr session, IntPtr packet);

    [DllImport(Dll, SetLastError = true)]
    internal static extern void WintunGetAdapterLUID(IntPtr adapter, out ulong luid);

    [DllImport(Dll, SetLastError = true)]
    internal static extern uint WintunGetAdapterMetric(IntPtr adapter);
}
