using System;
using System.Runtime.InteropServices;

namespace Brio.Game.Core;

public static class NativeMemoryGuard
{
    private struct VirtualMemoryInfo
    {
        public nint BaseAddress;

        public nint AllocationBase;

        public uint AllocationProtect;

        public nint RegionSize;

        public uint State;

        public uint Protect;

        public uint Type;
    }

    private const uint MEM_COMMIT = 4096u;

    private const uint PAGE_GUARD = 256u;

    private const uint PAGE_NOACCESS = 1u;

    private const long MinPlausibleUserAddress = 65536L;

    private const uint READABLE_MASK = 238u;

    public static bool IsSafeReadablePtr(nint address) => IsSafeReadableRange(address, 1);

    public static bool IsSafeReadableRange(nint address, long length)
    {
        if (address == IntPtr.Zero || length <= 0)
        {
            return false;
        }
        nuint num = (nuint)length;
        if ((nuint)address < (nuint)65536u)
        {
            return false;
        }
        if ((nuint)address > UIntPtr.MaxValue - num)
        {
            return false;
        }
        nuint num2 = (nuint)address + num;
        nuint num3 = (nuint)address;
        while (num3 < num2)
        {
            if (VirtualQuery((nint)num3, out var lpBuffer, (nuint)Marshal.SizeOf<VirtualMemoryInfo>()) == 0)
            {
                return false;
            }
            if (lpBuffer.State != 4096)
            {
                return false;
            }
            if ((lpBuffer.Protect & 0x100) != 0)
            {
                return false;
            }
            uint num4 = lpBuffer.Protect & 0xFF;
            if (num4 == 1 || (num4 & 0xEE) == 0)
            {
                return false;
            }
            nuint num5 = (nuint)(lpBuffer.BaseAddress + lpBuffer.RegionSize);
            if (num5 <= num3)
            {
                return false;
            }
            num3 = num5;
        }
        return true;
    }

    public unsafe static bool IsSafeVirtualTablePointer(nint instance, int vtableProbeBytes)
    {
        if (!IsSafeReadableRange(instance, sizeof(void*)))
        {
            return false;
        }
        nint* ptr = *(nint**)instance;
        if (ptr == null)
        {
            return false;
        }
        return IsSafeReadableRange((nint)ptr, vtableProbeBytes);
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint lpAddress, out VirtualMemoryInfo lpBuffer, nuint dwLength);
}
