using System;
using System.Runtime.InteropServices;

internal static class MicrophoneIdentity
{
    private static readonly Guid CaptureInterface = new Guid("2eef81be-33fa-4800-9670-1cd474972c3f");
    private static readonly IntPtr InvalidHandle = new IntPtr(-1);
    [StructLayout(LayoutKind.Sequential)]
    private struct InterfaceData
    {
        internal int Size;
        internal Guid Class;
        internal uint Flags;
        internal IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceData
    {
        internal int Size;
        internal Guid Class;
        internal uint DevInst;
        internal IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr parent);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiOpenDeviceInterfaceW(IntPtr set, string path, uint flags, ref InterfaceData iface);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData iface, IntPtr detail,
        uint size, out uint required, ref DeviceData device);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    private static bool TryResolve(string id, out uint instance, out string path)
    {
        instance = 0;
        path = null;
        IntPtr set = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (set == InvalidHandle) return false;
        try
        {
            var iface = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
            if (!SetupDiOpenDeviceInterfaceW(set, id, 0, ref iface)
                || iface.Class != CaptureInterface || (iface.Flags & 1) == 0) return false;
            var device = new DeviceData { Size = Marshal.SizeOf(typeof(DeviceData)) };
            uint size;
            if (SetupDiGetDeviceInterfaceDetailW(set, ref iface, IntPtr.Zero, 0, out size, ref device)
                || Marshal.GetLastWin32Error() != 122 || size < 8 || size > 65536) return false;
            IntPtr data = Marshal.AllocHGlobal((int)size);
            try
            {
                Marshal.WriteInt32(data, IntPtr.Size == 8 ? 8 : 6);
                if (!SetupDiGetDeviceInterfaceDetailW(set, ref iface, data, size, out size, ref device)) return false;
                instance = device.DevInst;
                path = Marshal.PtrToStringUni(IntPtr.Add(data, 4));
                return instance != 0 && !String.IsNullOrEmpty(path);
            }
            finally { Marshal.FreeHGlobal(data); }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    internal static bool SameActiveCapture(string original, string variant)
    {
        if (String.IsNullOrEmpty(original) || String.IsNullOrEmpty(variant)
            || original.IndexOf('\0') >= 0 || variant.IndexOf('\0') >= 0
            || !String.Equals(original, variant, StringComparison.OrdinalIgnoreCase)) return false;
        uint originalNode, variantNode;
        string originalPath, variantPath;
        return TryResolve(original, out originalNode, out originalPath)
            && TryResolve(variant, out variantNode, out variantPath)
            && originalNode == variantNode
            && String.Equals(originalPath, original, StringComparison.OrdinalIgnoreCase)
            && String.Equals(originalPath, variantPath, StringComparison.OrdinalIgnoreCase);
    }

    internal static string TryCaseVariant(string original)
    {
        if (String.IsNullOrEmpty(original)) return null;
        char[] spelling = original.ToCharArray();
        for (int i = 0; i < spelling.Length; ++i)
        {
            char c = spelling[i];
            if (c >= 'A' && c <= 'Z') spelling[i] = Char.ToLowerInvariant(c);
            else if (c >= 'a' && c <= 'z') spelling[i] = Char.ToUpperInvariant(c);
            else continue;
            string variant = new string(spelling);
            return SameActiveCapture(original, variant) ? variant : null;
        }
        return null;
    }
}
