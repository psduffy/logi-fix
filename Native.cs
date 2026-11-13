using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UnifyTool;

/// <summary>One top-level HID collection, as Windows exposes it: its own device interface path.</summary>
internal sealed record HidCollection(
    string Path, ushort VendorId, ushort ProductId, ushort UsagePage, ushort Usage, int InputLength, int OutputLength);

internal static class HidEnumerator
{
    public static List<HidCollection> Enumerate()
    {
        Native.HidD_GetHidGuid(out Guid hidInterfaceClass);
        var result = new List<HidCollection>();

        foreach (string path in GetInterfacePaths(hidInterfaceClass))
        {
            // Desired access 0 means "query only". It succeeds even on the keyboard and mouse collections
            // that Windows' own raw-input stack holds open exclusively.
            using SafeFileHandle h = Native.CreateFile(path, 0, Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                                                       IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;

            var attributes = new Native.HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<Native.HIDD_ATTRIBUTES>() };
            if (!Native.HidD_GetAttributes(h, ref attributes)) continue;

            // "Preparsed data" is hidclass's compiled form of the report descriptor for this collection.
            if (!Native.HidD_GetPreparsedData(h, out IntPtr preparsed)) continue;
            try
            {
                if (Native.HidP_GetCaps(preparsed, out Native.HIDP_CAPS caps) != Native.HIDP_STATUS_SUCCESS) continue;
                result.Add(new HidCollection(path, attributes.VendorID, attributes.ProductID,
                                             caps.UsagePage, caps.Usage,
                                             caps.InputReportByteLength, caps.OutputReportByteLength));
            }
            finally
            {
                Native.HidD_FreePreparsedData(preparsed);
            }
        }

        return result;
    }

    private static string[] GetInterfacePaths(Guid interfaceClass)
    {
        while (true)
        {
            int cr = Native.CM_Get_Device_Interface_List_Size(out uint length, ref interfaceClass, null,
                                                              Native.CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr != Native.CR_SUCCESS)
                throw new InvalidOperationException($"CM_Get_Device_Interface_List_Size failed: CONFIGRET 0x{cr:X}");

            var buffer = new char[length];
            cr = Native.CM_Get_Device_Interface_List(ref interfaceClass, null, buffer, length,
                                                     Native.CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (cr == Native.CR_BUFFER_SMALL) continue; // a device arrived between the two calls; retry
            if (cr != Native.CR_SUCCESS)
                throw new InvalidOperationException($"CM_Get_Device_Interface_List failed: CONFIGRET 0x{cr:X}");

            // The result is a REG_MULTI_SZ-style list: strings separated by NUL, ending in a double NUL.
            return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }
    }
}

internal static class Native
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x1;
    public const uint FILE_SHARE_WRITE = 0x2;
    public const uint OPEN_EXISTING = 3;
    public const int HIDP_STATUS_SUCCESS = 0x00110000;
    public const uint CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0;
    public const int CR_SUCCESS = 0x00;
    public const int CR_BUFFER_SMALL = 0x1A;

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage; // note: Usage precedes UsagePage in the native struct
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    public static SafeFileHandle OpenHid(string path, uint access)
    {
        SafeFileHandle h = CreateFile(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                      IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFile failed for {path}");
        return h;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, int bytesToRead,
        out int bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle file, byte[] buffer, int bytesToWrite,
        out int bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);

    [DllImport("hid.dll")]
    public static extern void HidD_GetHidGuid(out Guid hidGuid);

    // The HidD_* functions return BOOLEAN (one byte), not BOOL (four bytes). Without U1 the marshaller
    // reads all of EAX, whose upper bytes are not guaranteed to be zero.
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetAttributes(SafeFileHandle device, ref HIDD_ATTRIBUTES attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    public static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_Interface_List_Size(out uint length, ref Guid interfaceClassGuid,
        string? deviceId, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode)]
    public static extern int CM_Get_Device_Interface_List(ref Guid interfaceClassGuid, string? deviceId,
        [Out] char[] buffer, uint bufferLength, uint flags);
}
