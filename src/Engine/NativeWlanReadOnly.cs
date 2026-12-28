using System.Runtime.InteropServices;

internal static class NativeWlanReadOnly
{
    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanQueryInterface(IntPtr handle, in Guid id, uint opcode, IntPtr reserved, out uint size, out IntPtr data, out uint type);
    [DllImport("wlanapi.dll")] private static extern void WlanFreeMemory(IntPtr data);
    public sealed record Query(uint Error, uint? Value);
    public static Query Channel(string interfaceId)
    {
        if(!Guid.TryParse(interfaceId,out Guid id))return new(87,null);
        return Read(id, 8);
    }

    internal static int? WifiDirectRssi(Guid ownedGroup)
    {
        var sample = Read(ownedGroup, 0x10000102); // wlan_intf_opcode_rssi
        if (sample.Error != 0 || sample.Value is not uint raw) return null;
        int dbm = unchecked((int)raw);
        return dbm is >= -126 and <= -1 ? dbm : null;
    }

    private static Query Read(Guid id, uint opcode)
    {
        uint error=WlanOpenHandle(2,IntPtr.Zero,out _,out IntPtr handle);
        if(error!=0)return new(error,null);
        IntPtr data=IntPtr.Zero;
        try
        {
            error=WlanQueryInterface(handle,id,opcode,IntPtr.Zero,out uint size,out data,out _);
            return new(error,error==0 && size==4 && data!=IntPtr.Zero?unchecked((uint)Marshal.ReadInt32(data)):null);
        }
        finally {if(data!=IntPtr.Zero)WlanFreeMemory(data);WlanCloseHandle(handle,IntPtr.Zero);}
    }
}
