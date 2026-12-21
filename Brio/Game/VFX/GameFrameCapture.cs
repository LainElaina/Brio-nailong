using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;

namespace Brio.Game.VFX;

internal static class GameFrameCapture
{
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;

        public nint AllocationBase;

        public uint AllocationProtect;

        public nuint RegionSize;

        public uint State;

        public uint Protect;

        public uint Type;
    }

    private struct Texture2DDesc
    {
        public uint Width;

        public uint Height;

        public uint MipLevels;

        public uint ArraySize;

        public uint Format;

        public uint SampleCount;

        public uint SampleQuality;

        public uint Usage;

        public uint BindFlags;

        public uint CPUAccessFlags;

        public uint MiscFlags;
    }

    private struct MappedSubresource
    {
        public unsafe void* pData;

        public uint RowPitch;

        public uint DepthPitch;
    }

    private const uint D3D11_USAGE_STAGING = 3u;

    private const uint D3D11_CPU_ACCESS_READ = 131072u;

    private const uint D3D11_MAP_READ = 1u;

    private const uint D3D11_MAP_FLAG_DO_NOT_WAIT = 268435456u;

    private const int SlotRelease = 2;

    private const int SlotGetDevice = 3;

    private const int SlotCreateTexture2D = 5;

    private const int SlotTextureGetDesc = 10;

    private const int SlotContextMap = 14;

    private const int SlotContextUnmap = 15;

    private const int SlotContextCopyResource = 47;

    private static List<(nint Start, nint End)>? _executableRanges;

    private const uint MemCommit = 4096u;

    public static int MapWaitBudgetMs { get; set; } = 20;

    public static string LastError { get; private set; } = string.Empty;

    public static long SuccessCount { get; private set; }

    public static long FailureCount { get; private set; }

    public static int LastWidth { get; private set; }

    public static int LastHeight { get; private set; }

    public static uint LastFormat { get; private set; }

    public unsafe static Bitmap? TryCapture(bool flipVertically = true)
    {
        void* ptr = null;
        void* ptr2 = null;
        try
        {
            Device* ptr3 = Device.Instance();
            if (ptr3 == null)
            {
                return Fail("Device.Instance() 为空");
            }
            SwapChain* swapChain = ptr3->SwapChain;
            if (swapChain == null || !IsReadable(swapChain))
            {
                return Fail("SwapChain 指针不可读");
            }
            void* d3D11DeviceContext = ptr3->D3D11DeviceContext;
            if (d3D11DeviceContext == null || !IsReadable(d3D11DeviceContext))
            {
                return Fail("D3D11DeviceContext 指针不可读");
            }
            Texture* backBuffer = swapChain->BackBuffer;
            if (backBuffer == null || !IsReadable(backBuffer) || backBuffer->D3D11Texture2D == null)
            {
                return Fail("BackBuffer / D3D11Texture2D 指针不可读");
            }
            void* d3D11Texture2D = backBuffer->D3D11Texture2D;
            if (!IsReadable(d3D11Texture2D))
            {
                return Fail("后备缓冲纹理指针不可读");
            }
            if (!TryGetFunction(d3D11Texture2D, 10, out var function))
            {
                return Fail("纹理虚表不可信（GetDesc 地址不在任何可执行模块内）");
            }
            Texture2DDesc texture2DDesc = default;
            ((delegate* unmanaged<void*, Texture2DDesc*, void>)function)(d3D11Texture2D, &texture2DDesc);
            uint width = texture2DDesc.Width;
            bool flag = ((width < 16 || width > 16384) ? true : false);
            bool flag2 = flag;
            if (!flag2)
            {
                uint height = texture2DDesc.Height;
                bool flag3 = ((height < 16 || height > 16384) ? true : false);
                flag2 = flag3;
            }
            if (flag2)
            {
                return Fail($"后备缓冲尺寸异常 {texture2DDesc.Width}x{texture2DDesc.Height}");
            }
            if (texture2DDesc.SampleCount != 1)
            {
                return Fail($"后备缓冲是 MSAA（SampleCount={texture2DDesc.SampleCount}），本实现不处理");
            }
            if (texture2DDesc.MipLevels > 1 || texture2DDesc.ArraySize > 1)
            {
                return Fail($"后备缓冲 mip={texture2DDesc.MipLevels} array={texture2DDesc.ArraySize}，非预期");
            }
            if (texture2DDesc.Usage == 3)
            {
                return Fail("后备缓冲本身是 staging 纹理，非预期");
            }
            uint width2 = swapChain->Width;
            uint height2 = swapChain->Height;
            uint width3 = ptr3->Width;
            uint height3 = ptr3->Height;
            bool num = width2 != 0 && height2 != 0 && texture2DDesc.Width == width2 && texture2DDesc.Height == height2;
            bool flag4 = width3 != 0 && height3 != 0 && texture2DDesc.Width == width3 && texture2DDesc.Height == height3;
            if (!num && !flag4)
            {
                return Fail($"纹理尺寸 {texture2DDesc.Width}x{texture2DDesc.Height} 与 SwapChain({width2}x{height2})/Device({width3}x{height3}) 都对不上，疑似结构偏移不匹配");
            }
            width = texture2DDesc.Format;
            if ((width - 27 > 2 && width != 87 && width - 90 > 1) || 1 == 0)
            {
                return Fail($"后备缓冲格式暂不支持 DXGI_FORMAT={texture2DDesc.Format}");
            }
            if (!TryGetFunction(d3D11DeviceContext, 3, out var function2))
            {
                return Fail("设备上下文虚表不可信");
            }
            ((delegate* unmanaged<void*, void**, void>)function2)(d3D11DeviceContext, &ptr2);
            if (ptr2 == null || !IsReadable(ptr2))
            {
                return Fail("GetDevice 返回不可读指针");
            }
            if (!TryGetFunction(ptr2, 5, out var function3))
            {
                return Fail("D3D11 设备虚表不可信");
            }
            Texture2DDesc texture2DDesc2 = new Texture2DDesc
            {
                Width = texture2DDesc.Width,
                Height = texture2DDesc.Height,
                MipLevels = 1u,
                ArraySize = 1u,
                Format = texture2DDesc.Format,
                SampleCount = 1u,
                SampleQuality = 0u,
                Usage = 3u,
                BindFlags = 0u,
                CPUAccessFlags = 131072u,
                MiscFlags = 0u
            };
            int num2 = ((delegate* unmanaged<void*, Texture2DDesc*, void*, void**, int>)function3)(ptr2, &texture2DDesc2, null, &ptr);
            if (num2 < 0 || ptr == null || !IsReadable(ptr))
            {
                return Fail($"CreateTexture2D 失败 hr=0x{num2:X8}");
            }
            if (!TryGetFunction(d3D11DeviceContext, 47, out var function4))
            {
                return Fail("上下文虚表不可信（CopyResource）");
            }
            ((delegate* unmanaged<void*, void*, void*, void>)function4)(d3D11DeviceContext, ptr, d3D11Texture2D);
            if (!TryGetFunction(d3D11DeviceContext, 14, out var function5) || !TryGetFunction(d3D11DeviceContext, 15, out var function6))
            {
                return Fail("上下文虚表不可信（Map/Unmap）");
            }
            MappedSubresource mapped = default;
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (true)
            {
                num2 = ((delegate* unmanaged<void*, void*, uint, uint, uint, MappedSubresource*, int>)function5)(d3D11DeviceContext, ptr, 0u, 1u, 268435456u, &mapped);
                if (num2 >= 0)
                {
                    break;
                }
                if (num2 != -2005270518)
                {
                    return Fail($"Map(READ) 失败 hr=0x{num2:X8}");
                }
                if (stopwatch.ElapsedMilliseconds >= MapWaitBudgetMs)
                {
                    return Fail($"Map(READ) 等待超过 {MapWaitBudgetMs} ms 仍未就绪，放弃本帧（避免卡住游戏）");
                }
                Thread.Yield();
            }
            if (mapped.pData == null)
            {
                return Fail("Map(READ) 返回空指针");
            }
            try
            {
                Bitmap result = FromMapped(mapped, (int)texture2DDesc.Width, (int)texture2DDesc.Height, texture2DDesc.Format, flipVertically);
                LastWidth = (int)texture2DDesc.Width;
                LastHeight = (int)texture2DDesc.Height;
                LastFormat = texture2DDesc.Format;
                LastError = string.Empty;
                SuccessCount++;
                return result;
            }
            finally
            {
                ((delegate* unmanaged<void*, void*, uint, void>)function6)(d3D11DeviceContext, ptr, 0u);
            }
        }
        catch (Exception ex)
        {
            return Fail(ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (ptr != null && IsReadable(ptr) && TryGetFunction(ptr, 2, out var function7))
            {
                try
                {
                    ((delegate* unmanaged<void*, uint>)function7)(ptr);
                }
                catch
                {
                }
            }
        }
    }

    private unsafe static bool TryGetFunction(void* comObject, int index, out nint function)
    {
        function = IntPtr.Zero;
        if (comObject == null || !IsReadable(comObject))
        {
            return false;
        }
        void* ptr = *(void**)comObject;
        if (ptr == null || !IsReadable(ptr))
        {
            return false;
        }
        void* ptr2 = ((void**)ptr)[index];
        if (ptr2 == null || !IsExecutableAddress((nint)ptr2))
        {
            return false;
        }
        function = (nint)ptr2;
        return true;
    }

    private static bool IsExecutableAddress(nint address)
    {
        foreach (var (num, num2) in GetExecutableRanges())
        {
            if (address >= num && address < num2)
            {
                return true;
            }
        }
        return false;
    }

    private static List<(nint Start, nint End)> GetExecutableRanges()
    {
        if (_executableRanges != null)
        {
            return _executableRanges;
        }
        List<(nint, nint)> list = new List<(nint, nint)>();
        try
        {
            foreach (ProcessModule module in Process.GetCurrentProcess().Modules)
            {
                try
                {
                    nint baseAddress = module.BaseAddress;
                    if (baseAddress != IntPtr.Zero)
                    {
                        list.Add((baseAddress, baseAddress + module.ModuleMemorySize));
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
        _executableRanges = list;
        return list;
    }

    private unsafe static bool IsReadable(void* pointer)
    {
        if (pointer == null)
        {
            return false;
        }
        MemoryBasicInformation buffer = default;
        if (VirtualQuery((nint)pointer, out buffer, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0 || buffer.State != 4096)
        {
            return false;
        }
        uint num = buffer.Protect & 0xFF;
        if (num != 1)
        {
            return num != 0;
        }
        return false;
    }

    private static Bitmap? Fail(string reason)
    {
        LastError = reason;
        FailureCount++;
        return null;
    }

    private unsafe static Bitmap FromMapped(MappedSubresource mapped, int width, int height, uint format, bool flipVertically)
    {
        Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        Rectangle rect = new Rectangle(0, 0, width, height);
        BitmapData bitmapData = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            int rowPitch = (int)mapped.RowPitch;
            for (int i = 0; i < height; i++)
            {
                byte* source = (byte*)mapped.pData + i * rowPitch;
                int num = (flipVertically ? (height - 1 - i) : i);
                byte* target = (byte*)(bitmapData.Scan0 + num * bitmapData.Stride);
                CopyRow(source, target, width, format);
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }
        return bitmap;
    }

    private unsafe static void CopyRow(byte* source, byte* target, int width, uint format)
    {
        if (format == 87 || format - 90 <= 1)
        {
            Buffer.MemoryCopy(source, target, width * 4, width * 4);
            return;
        }
        for (int i = 0; i < width; i++)
        {
            byte* ptr = source + i * 4;
            byte* num = target + i * 4;
            *num = ptr[2];
            num[1] = ptr[1];
            num[2] = *ptr;
            num[3] = byte.MaxValue;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nuint VirtualQuery(nint address, out MemoryBasicInformation buffer, nuint length);
}
