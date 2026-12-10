using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FileExport.Deployment
{
    public static class PrivateUsbDeviceProvisioning
    {
        private const uint SecuritySddlProperty = 0x18;
        private const uint DeviceCharacteristicsProperty = 0x1b;
        private const uint SecureOpen = 0x100;
        private const int ErrorInvalidData = 13;
        private static readonly string[] InterfaceIds = { "{6F4E4C50-1A60-4C67-A5EB-40FE2143CB40}" };

        public static void Configure(string instanceId, string serviceSid)
        {
            var devices = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (devices == new IntPtr(-1))
                throw new Win32Exception();
            try
            {
                var data = new DeviceInfo { Size = Marshal.SizeOf(typeof(DeviceInfo)) };
                Check(SetupDiOpenDeviceInfoW(devices, instanceId, IntPtr.Zero, 0, ref data));
                WritePrivateInterface(devices, ref data);
                var attributes = new byte[4];
                uint type;
                uint length;
                if (SetupDiGetDeviceRegistryPropertyW(devices, ref data, DeviceCharacteristicsProperty,
                    out type, attributes, (uint)attributes.Length, out length))
                {
                    if (type != 4 || length != 4)
                        throw new InvalidOperationException("设备安全打开属性不是有效的 DWORD。");
                }
                else if (Marshal.GetLastWin32Error() != ErrorInvalidData)
                    throw new Win32Exception();

                var secure = BitConverter.GetBytes(BitConverter.ToUInt32(attributes, 0) | SecureOpen);
                Check(SetupDiSetDeviceRegistryPropertyW(devices, ref data, DeviceCharacteristicsProperty,
                    secure, (uint)secure.Length));
                var sddl = Encoding.Unicode.GetBytes("O:SYG:SYD:P(A;;GRGW;;;" + serviceSid + ")\0");
                Check(SetupDiSetDeviceRegistryPropertyW(devices, ref data, SecuritySddlProperty,
                    sddl, (uint)sddl.Length));
            }
            finally { SetupDiDestroyDeviceInfoList(devices); }
        }

        private static void WritePrivateInterface(IntPtr devices, ref DeviceInfo data)
        {
            // DIREG_DEV 打开选中设备的硬件键，使用 PnP 提供的位置。
            using (var handle = SetupDiOpenDevRegKey(devices, ref data, 1, 0, 1, 2))
            {
                if (handle.IsInvalid) throw new Win32Exception();
                using (var key = RegistryKey.FromHandle(handle))
                    key.SetValue("DeviceInterfaceGUIDs", InterfaceIds, RegistryValueKind.MultiString);
            }
        }

        private static void Check(bool success)
        {
            if (!success) throw new Win32Exception();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DeviceInfo
        {
            internal int Size;
            internal Guid Class;
            internal uint DevInst;
            internal IntPtr Reserved;
        }

        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true)]
        private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);
        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true, CharSet=CharSet.Unicode)]
        private static extern bool SetupDiOpenDeviceInfoW(IntPtr devices, string instanceId, IntPtr hwndParent,
            uint flags, ref DeviceInfo data);
        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true)]
        private static extern SafeRegistryHandle SetupDiOpenDevRegKey(IntPtr devices, ref DeviceInfo data,
            uint scope, uint profile, uint type, uint access);
        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true)]
        private static extern bool SetupDiGetDeviceRegistryPropertyW(IntPtr devices, ref DeviceInfo data,
            uint property, out uint type, [Out] byte[] buffer, uint size, out uint required);
        [DllImport("setupapi.dll", ExactSpelling=true, SetLastError=true)]
        private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr devices, ref DeviceInfo data,
            uint property, byte[] buffer, uint size);
    }
}
