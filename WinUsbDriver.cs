// Copyright (C) 2026 The CAT S22 Flip AOSP Go project
// SPDX-License-Identifier: Apache-2.0
//
// Assigns Windows' own WinUSB driver (winusb.inf, part of Windows, signed by
// Microsoft) to the phone's bootloader fastboot device, which Windows leaves
// without a driver. This is what Device Manager does with "Update driver >
// Browse > Let me pick > Universal Serial Bus devices > WinUsb Device".
// Nothing is downloaded. Needs administrator rights.

using System;
using System.Runtime.InteropServices;
using System.Text;

namespace CatS22
{
    public static class WinUsbDriver
    {
        private const int DIGCF_PRESENT = 0x2, DIGCF_ALLCLASSES = 0x4;
        private const int SPDIT_CLASSDRIVER = 1;
        private const int DI_ENUMSINGLEINF = 0x00010000;
        private const int DI_FLAGSEX_ALLOWEXCLUDEDDRVS = 0x00000800;
        private const int SPDRP_CLASSGUID = 0x8;
        private static readonly Guid UsbDeviceClass = new Guid("88BAE032-5A81-49f0-BC3D-A4FF138216D6");

        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA
        {
            public int cbSize;
            public Guid ClassGuid;
            public int DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SP_DEVINSTALL_PARAMS
        {
            public int cbSize;
            public int Flags;
            public int FlagsEx;
            public IntPtr hwndParent;
            public IntPtr InstallMsgHandler;
            public IntPtr InstallMsgHandlerContext;
            public IntPtr FileQueue;
            public IntPtr ClassInstallReserved;
            public int Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string DriverPath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SP_DRVINFO_DATA
        {
            public int cbSize;
            public int DriverType;
            public IntPtr Reserved;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string Description;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string MfgName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string ProviderName;
            public long DriverDate;
            public long DriverVersion;
        }

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr parent, int flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, int index, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA data, StringBuilder id, int size, out int required);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, int property, byte[] buffer, int size);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInstallParams(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_DEVINSTALL_PARAMS p);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetDeviceInstallParams(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_DEVINSTALL_PARAMS p);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiBuildDriverInfoList(IntPtr set, ref SP_DEVINFO_DATA data, int type);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiEnumDriverInfo(IntPtr set, ref SP_DEVINFO_DATA data, int type, int index, ref SP_DRVINFO_DATA info);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiSetSelectedDriver(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_DRVINFO_DATA info);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool DiInstallDevice(IntPtr parent, IntPtr set, ref SP_DEVINFO_DATA data, ref SP_DRVINFO_DATA info, int flags, out bool needReboot);

        // Returns a description of what was done; throws on failure.
        public static string Install(string instancePrefix)
        {
            IntPtr set = SetupDiGetClassDevs(IntPtr.Zero, "USB", IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1)) throw new Exception("SetupDiGetClassDevs failed: " + Marshal.GetLastWin32Error());
            try
            {
                SP_DEVINFO_DATA dev = new SP_DEVINFO_DATA();
                dev.cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA));
                for (int i = 0; SetupDiEnumDeviceInfo(set, i, ref dev); i++)
                {
                    StringBuilder id = new StringBuilder(512);
                    int required;
                    if (!SetupDiGetDeviceInstanceId(set, ref dev, id, id.Capacity, out required)) continue;
                    if (!id.ToString().StartsWith(instancePrefix, StringComparison.OrdinalIgnoreCase)) continue;

                    // Put the device in the "Universal Serial Bus devices" class,
                    // where winusb.inf's "WinUsb Device" lives.
                    byte[] guid = Encoding.Unicode.GetBytes(UsbDeviceClass.ToString("B") + "\0");
                    if (!SetupDiSetDeviceRegistryProperty(set, ref dev, SPDRP_CLASSGUID, guid, guid.Length))
                        throw new Exception("Setting the device class failed: " + Marshal.GetLastWin32Error());
                    dev.ClassGuid = UsbDeviceClass;

                    SP_DEVINSTALL_PARAMS p = new SP_DEVINSTALL_PARAMS();
                    p.cbSize = Marshal.SizeOf(typeof(SP_DEVINSTALL_PARAMS));
                    if (!SetupDiGetDeviceInstallParams(set, ref dev, ref p))
                        throw new Exception("SetupDiGetDeviceInstallParams failed: " + Marshal.GetLastWin32Error());
                    p.DriverPath = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\INF\winusb.inf");
                    p.Flags |= DI_ENUMSINGLEINF;
                    p.FlagsEx |= DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
                    if (!SetupDiSetDeviceInstallParams(set, ref dev, ref p))
                        throw new Exception("SetupDiSetDeviceInstallParams failed: " + Marshal.GetLastWin32Error());
                    if (!SetupDiBuildDriverInfoList(set, ref dev, SPDIT_CLASSDRIVER))
                        throw new Exception("Reading winusb.inf failed: " + Marshal.GetLastWin32Error());

                    SP_DRVINFO_DATA drv = new SP_DRVINFO_DATA();
                    drv.cbSize = Marshal.SizeOf(typeof(SP_DRVINFO_DATA));
                    if (!SetupDiEnumDriverInfo(set, ref dev, SPDIT_CLASSDRIVER, 0, ref drv))
                        throw new Exception("winusb.inf offers no driver: " + Marshal.GetLastWin32Error());
                    if (!SetupDiSetSelectedDriver(set, ref dev, ref drv))
                        throw new Exception("SetupDiSetSelectedDriver failed: " + Marshal.GetLastWin32Error());
                    bool reboot;
                    if (!DiInstallDevice(IntPtr.Zero, set, ref dev, ref drv, 0, out reboot))
                        throw new Exception("DiInstallDevice failed: " + Marshal.GetLastWin32Error());
                    return "Installed \"" + drv.Description + "\" (" + drv.ProviderName + ") for " + id + (reboot ? "; Windows asks for a restart" : "");
                }
                throw new Exception("Device " + instancePrefix + " not found");
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(set);
            }
        }
    }
}
