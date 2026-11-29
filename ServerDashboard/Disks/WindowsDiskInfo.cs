using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ServerDashboard.Disks;

/// <summary>
/// 通过 IOCTL_STORAGE_QUERY_PROPERTY 读取 Windows 磁盘型号，避免依赖 WMI。
/// </summary>
internal static class WindowsDiskInfo
{
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint OpenExisting = 3;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const int BufferSize = 1024;

    private static readonly object Lock = new();
    private static readonly Dictionary<string, (string Model, DateTime Timestamp)> ModelCache = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    public static string TryReadModel(string sDriveRoot)
    {
        string sDrive = sDriveRoot.TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(sDrive))
        {
            return string.Empty;
        }

        lock (Lock)
        {
            if (ModelCache.TryGetValue(sDrive, out (string Model, DateTime Timestamp) oCached) &&
                DateTime.UtcNow - oCached.Timestamp < TimeSpan.FromMinutes(5))
            {
                return oCached.Model;
            }
        }

        string sModel = QueryModel(sDrive);
        lock (Lock)
        {
            ModelCache[sDrive] = (sModel, DateTime.UtcNow);
        }

        return sModel;
    }

    private static string QueryModel(string sDrive)
    {
        try
        {
            using SafeFileHandle oHandle = CreateFileW(
                @"\\.\" + sDrive,
                0,
                FileShareRead | FileShareWrite,
                IntPtr.Zero,
                OpenExisting,
                0,
                IntPtr.Zero);

            if (oHandle.IsInvalid)
            {
                return string.Empty;
            }

            IntPtr pQuery = Marshal.AllocHGlobal(12);
            IntPtr pBuffer = Marshal.AllocHGlobal(BufferSize);
            try
            {
                // STORAGE_PROPERTY_QUERY: PropertyId=StorageDeviceProperty(0), QueryType=PropertyStandardQuery(0)
                Marshal.WriteInt32(pQuery, 0, 0);
                Marshal.WriteInt32(pQuery, 4, 0);
                Marshal.WriteInt32(pQuery, 8, 0);

                bool bResult = DeviceIoControl(
                    oHandle,
                    IoctlStorageQueryProperty,
                    pQuery,
                    12,
                    pBuffer,
                    BufferSize,
                    out uint uBytesReturned,
                    IntPtr.Zero);

                if (!bResult || uBytesReturned < 36)
                {
                    return string.Empty;
                }

                int iVendorOffset = Marshal.ReadInt32(pBuffer, 12);
                int iProductOffset = Marshal.ReadInt32(pBuffer, 16);
                string sVendor = ReadAnsiString(pBuffer, iVendorOffset, (int)uBytesReturned);
                string sProduct = ReadAnsiString(pBuffer, iProductOffset, (int)uBytesReturned);
                string sModel = sProduct;

                if (!string.IsNullOrWhiteSpace(sVendor) &&
                    !sProduct.Contains(sVendor, StringComparison.OrdinalIgnoreCase))
                {
                    sModel = (sVendor + " " + sProduct).Trim();
                }

                return string.Join(' ', sModel.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            }
            finally
            {
                Marshal.FreeHGlobal(pQuery);
                Marshal.FreeHGlobal(pBuffer);
            }
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ReadAnsiString(IntPtr pBuffer, int iOffset, int iBufferLength)
    {
        if (iOffset <= 0 || iOffset >= iBufferLength)
        {
            return string.Empty;
        }

        int iMaxLength = Math.Min(128, iBufferLength - iOffset);
        List<byte> lstBytes = new(iMaxLength);
        for (int i = 0; i < iMaxLength; i++)
        {
            byte bValue = Marshal.ReadByte(pBuffer, iOffset + i);
            if (bValue == 0)
            {
                break;
            }

            lstBytes.Add(bValue);
        }

        return Encoding.ASCII.GetString(lstBytes.ToArray()).Trim();
    }
}
