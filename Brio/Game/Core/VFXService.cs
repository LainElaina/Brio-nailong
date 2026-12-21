using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Brio.Game.Actor.Extensions;
using Brio.Game.GPose;
using Brio.Game.VFX.Intertop;
using Brio.Services;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace Brio.Game.Core;

public class VFXService : MediatorSubscriberBase
{
    public unsafe delegate VfxData* ActorVfxCreateDelegate(string path, nint caster, nint target, float a4, char a5, ushort a6, char a7);

    public unsafe delegate nint VfxResourceLoadDelegate(void* job, nint unk1, byte* filePath, byte* avfxData, uint dataSize, ResourceHandle* resourceHandle, uint unk2);

    public unsafe delegate nint ActorVfxRemoveDelegate(VfxObject* vfx, char a2);

    public unsafe delegate void ActorVfxRemovedHandler(VfxData* vfx);

    public readonly IFramework _framework;

    public readonly GPoseService _gPoseService;

    private ActorVfxCreateDelegate? _actorVfxCreate;

    private unsafe delegate* unmanaged<VfxResourceInstance*, void> _vfxPause;

    private unsafe delegate* unmanaged<VfxResourceInstance*, byte> _vfxIsActive;

    private unsafe delegate* unmanaged<VfxResourceInstance*, float, void> _vfxSetSpeed;

    private unsafe delegate* unmanaged<nint, float, uint, VfxObject*> _vxfPlayStatic;

    private unsafe delegate* unmanaged<VfxData*, void> _vxfPauseActor;

    private unsafe delegate* unmanaged<VfxData*, void> _vxfResumeActor;

    private unsafe delegate* unmanaged<VfxObject*, bool> _vfxIsActiveStatic;

    public Hook<VfxResourceLoadDelegate> _vfxResourceLoadDetour;

    private unsafe delegate* unmanaged<VfxObject*, char, nint> _actorVfxRemove;

    private Hook<ActorVfxRemoveDelegate>? _actorVfxRemoveHook;

    private readonly Lock _handledVfxLock = new Lock();

    private readonly HashSet<ulong> HandledVFX = new HashSet<ulong>();

    public bool ActorVfxLifecycleHooked { get; private set; }

    public event ActorVfxRemovedHandler? ActorVfxRemoved;

    public unsafe VFXService(ISigScanner scanner, GPoseService gPoseService, IGameInteropProvider hooking, IFramework framework, Mediator mediator)
        : base(mediator)
    {
        _framework = framework;
        _gPoseService = gPoseService;
        try
        {
            nint num = scanner.ScanText("40 53 55 56 57 48 81 EC ?? ?? ?? ?? 0F 29 B4 24 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 0F B6 AC 24 ?? ?? ?? ?? 0F 28 F3 49 8B F8");
            if (num != IntPtr.Zero)
            {
                _actorVfxCreate = Marshal.GetDelegateForFunctionPointer<ActorVfxCreateDelegate>(num);
                Brio.Log.Info($"[VFXService] Actor VFX 创建函数已解析: 0x{num:X}");
            }
            else
            {
                Brio.Log.Error("[VFXService] Actor VFX 创建函数签名扫描失败（地址为 0），角色特效生成不可用。");
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "无法定位 Actor VFX 创建函数，角色特效生成不可用。");
        }
        nint vxfPlayStatic = scanner.ScanText("E8 ?? ?? ?? ?? B0 02 EB 02");
        _vxfPlayStatic = (delegate* unmanaged<nint, float, uint, VfxObject*>)vxfPlayStatic;
        nint vfxPause = scanner.ScanText("E8 ?? ?? ?? ?? 48 8B CB E8 ?? ?? ?? ?? 0F 2E C7 7A ?? 74 ?? 0F 28 CF 48 8B CB E8");
        _vfxPause = (delegate* unmanaged<VfxResourceInstance*, void>)vfxPause;
        nint vfxIsActive = scanner.ScanText("48 89 5C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B 59 60");
        _vfxIsActive = (delegate* unmanaged<VfxResourceInstance*, byte>)vfxIsActive;
        nint vfxIsActiveStatic = scanner.ScanText("E8 ?? ?? ?? ?? 84 C0 75 ?? 48 8B 4B 28 48 8B 01 FF 50 68 48 8B C8 0F 57 C9 E8");
        _vfxIsActiveStatic = (delegate* unmanaged<VfxObject*, bool>)vfxIsActiveStatic;
        nint vxfPauseActor = scanner.ScanText("48 83 EC 38 48 8B 81 C8 01 00 00 4C 8D 41 70 48 8B 0D ?? ?? ?? ?? 41 B1 01 C7 44 24 20 04 00 00 00");
        _vxfPauseActor = (delegate* unmanaged<VfxData*, void>)vxfPauseActor;
        nint vxfResumeActor = scanner.ScanText("48 83 B9 C8 01 00 00 00 74 ?? 48 83 C1 70");
        _vxfResumeActor = (delegate* unmanaged<VfxData*, void>)vxfResumeActor;
        nint vfxSetSpeed = scanner.ScanText("48 89 5C 24 08 57 48 83 EC 30 48 8B 59 60");
        _vfxSetSpeed = (delegate* unmanaged<VfxResourceInstance*, float, void>)vfxSetSpeed;
        nint procAddress = scanner.ScanText("E8 ?? ?? ?? ?? 48 8B 5C 24 ?? 48 85 C0 48 8B 6C 24");
        _vfxResourceLoadDetour = hooking.HookFromAddress<VfxResourceLoadDelegate>(procAddress, VfxResourceLoadDetour);
        _vfxResourceLoadDetour.Enable();
        try
        {
            nint num2 = scanner.ScanText("0F 11 48 10 48 8D 05");
            if (num2 != IntPtr.Zero)
            {
                nint num3 = num2 + 7;
                nint table = num3 + Marshal.ReadInt32(num3) + 4;
                nint num4 = NativeMemoryGuard.IsSafeReadableRange(table, IntPtr.Size) ? Marshal.ReadIntPtr(table) : 0;
                if (_actorVfxCreate != null && NativeMemoryGuard.IsSafeReadablePtr(num4))
                {
                    _actorVfxRemove = (delegate* unmanaged<VfxObject*, char, nint>)num4;
                    _actorVfxRemoveHook = hooking.HookFromAddress<ActorVfxRemoveDelegate>(num4, ActorVfxRemoveDetour);
                    _actorVfxRemoveHook.Enable();
                    ActorVfxLifecycleHooked = true;
                    Brio.Log.Info($"[VFXService] Actor VFX 移除挂钩已启用 @ 0x{num4:X}");
                }
            }
        }
        catch (Exception exception2)
        {
            Brio.Log.Error(exception2, "无法挂钩 Actor VFX 移除函数，角色特效生命周期管理将降级。");
        }
    }

    private unsafe nint ActorVfxRemoveDetour(VfxObject* vfx, char a2)
    {
        nint result = _actorVfxRemoveHook!.Original(vfx, a2);
        if (vfx != null)
        {
            try
            {
                ActorVfxRemoved?.Invoke((VfxData*)vfx);
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "ActorVfxRemoved 事件处理出错");
            }
        }
        return result;
    }

    private unsafe nint VfxResourceLoadDetour(void* aJob, nint unk1, byte* filePath, byte* avfxData, uint dataSize, ResourceHandle* resourceHandle, uint unk2)
    {
        if (!_gPoseService.IsGPosing)
        {
            return _vfxResourceLoadDetour.Original(aJob, unk1, filePath, avfxData, dataSize, resourceHandle, unk2);
        }
        ReadOnlySpan<byte> bytes = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(filePath);
        string text = Encoding.UTF8.GetString(bytes);
        if (IsHandledVFX(text))
        {
            Brio.Log.Verbose("HandledVFX contains :: " + text);
            try
            {
                UnbindAllTimelineItems(avfxData, (int)dataSize);
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "avfx unbind failed for " + text);
            }
        }
        else
        {
            Brio.Log.Verbose("HandledVFX does NOT contain :: " + text);
        }
        return _vfxResourceLoadDetour.Original(aJob, unk1, filePath, avfxData, dataSize, resourceHandle, unk2);
    }

    private static uint Tag(string s)
    {
        return (uint)(((byte)s[0] << 24) | ((byte)s[1] << 16) | ((byte)s[2] << 8) | (byte)s[3]);
    }

    private unsafe static int ChunkLen(byte* data, int payloadStart)
    {
        return *((int*)(data + payloadStart) - 1);
    }

    private unsafe static int FindChunk(byte* data, int start, int len, uint tag)
    {
        uint num2;
        for (int i = 0; i >= 0 && i + 8 <= len; i += (int)(8 + ((num2 + 3) & 0xFFFFFFFCu)))
        {
            uint num = *(uint*)(data + start + i);
            num2 = ((uint*)(data + start + i))[1];
            if (num == tag)
            {
                return start + i + 8;
            }
            if (num2 > (uint)len)
            {
                return -1;
            }
        }
        return -1;
    }

    private unsafe static int UnbindAllTimelineItems(byte* data, int len)
    {
        int num = FindChunk(data, 0, len, Tag("AVFX"));
        if (num < 0)
        {
            return 0;
        }
        int num2 = Math.Min(ChunkLen(data, num), len - num);
        if (num2 <= 0)
        {
            return 0;
        }
        int num3 = 0;
        uint num6;
        for (int i = 0; i + 8 <= num2; i += (int)(8 + ((num6 + 3) & 0xFFFFFFFCu)))
        {
            int num4 = num + i;
            uint num5 = *(uint*)(data + num4);
            num6 = ((uint*)(data + num4))[1];
            int num7 = num4 + 8;
            if (num7 + (int)num6 > num + num2)
            {
                break;
            }
            if (num5 == Tag("TmLn"))
            {
                num3 += UnbindTimeline(data, num7, (int)num6, len);
            }
        }
        return num3;
    }

    internal unsafe static void ProbeActorBindings(byte* data, int len, out int timelineItems, out int boundItems)
    {
        timelineItems = 0;
        boundItems = 0;
        if (data == null || len <= 8)
        {
            return;
        }
        int num = FindChunk(data, 0, len, Tag("AVFX"));
        if (num < 0)
        {
            return;
        }
        int num2 = Math.Min(ChunkLen(data, num), len - num);
        if (num2 <= 0)
        {
            return;
        }
        int num5;
        for (int i = 0; i >= 0 && i + 8 <= num2; i += 8 + ((num5 + 3) & -4))
        {
            int num3 = num + i;
            if (num3 >= 0 && num3 + 8 <= len)
            {
                uint num4 = *(uint*)(data + num3);
                uint val = ((uint*)(data + num3))[1];
                int tmlnStart = num3 + 8;
                num5 = (int)Math.Min(val, (uint)Math.Max(0, num2 - i - 8));
                if (num5 > 0)
                {
                    if (num4 == Tag("TmLn"))
                    {
                        ProbeTimelineItems(data, tmlnStart, num5, len, ref timelineItems, ref boundItems);
                    }
                    continue;
                }
                break;
            }
            break;
        }
    }

    private unsafe static void ProbeTimelineItems(byte* data, int tmlnStart, int tmlnLen, int totalLen, ref int timelineItems, ref int boundItems)
    {
        int num3;
        for (int i = 0; i >= 0 && i + 8 <= tmlnLen; i += 8 + ((num3 + 3) & -4))
        {
            int num = tmlnStart + i;
            if (num < 0 || num + 8 > totalLen)
            {
                break;
            }
            uint num2 = *(uint*)(data + num);
            uint val = ((uint*)(data + num))[1];
            int start = num + 8;
            num3 = (int)Math.Min(val, (uint)Math.Max(0, tmlnLen - i - 8));
            if (num3 <= 0)
            {
                break;
            }
            if (num2 == Tag("Item"))
            {
                timelineItems++;
                int num4 = FindChunk(data, start, num3, Tag("BdNo"));
                if (num4 >= 0 && num4 + 4 <= totalLen && *(uint*)(data + num4) != uint.MaxValue)
                {
                    boundItems++;
                }
            }
        }
    }

    private unsafe static int UnbindTimeline(byte* data, int tmlnStart, int tmlnLen, int totalLen)
    {
        int num = 0;
        uint num4;
        for (int i = 0; i + 8 <= tmlnLen; i += (int)(8 + ((num4 + 3) & 0xFFFFFFFCu)))
        {
            int num2 = tmlnStart + i;
            uint num3 = *(uint*)(data + num2);
            num4 = ((uint*)(data + num2))[1];
            int num5 = num2 + 8;
            if (num5 + (int)num4 > tmlnStart + tmlnLen)
            {
                break;
            }
            if (num3 == Tag("Item"))
            {
                int num6 = FindChunk(data, num5, (int)num4, Tag("BdNo"));
                if (num6 >= 0 && num6 + 4 <= totalLen)
                {
                    *(int*)(data + num6) = -1;
                    num++;
                }
            }
        }
        return num;
    }

    public void AddHandledVFX(string path)
    {
        ulong item = ObjectPath.HashPath(path);
        using (_handledVfxLock.EnterScope())
        {
            HandledVFX.Add(item);
        }
    }

    public void RemoveHandledVFX(string path)
    {
        ulong item = ObjectPath.HashPath(path);
        using (_handledVfxLock.EnterScope())
        {
            HandledVFX.Remove(item);
        }
    }

    public bool IsHandledVFX(string path)
    {
        ulong item = ObjectPath.HashPath(path);
        using (_handledVfxLock.EnterScope())
        {
            return HandledVFX.Contains(item);
        }
    }

    public unsafe VfxData* CreateActorVFX(string vfxName, IGameObject actor, IGameObject? target = null)
    {
        if (!_gPoseService.IsGPosing || !actor.IsValid() || actor.Address == 0 ||
            (target != null && (!target.IsValid() || target.Address == 0))) return null;
        return CreateActorVFX(vfxName, actor.Native(), (target ?? actor).Native());
    }

    public unsafe VfxData* CreateActorVFX(string vfxName, GameObject* actor, GameObject* target = null)
    {
        if (!_gPoseService.IsGPosing || actor == null || _actorVfxCreate == null ||
            string.IsNullOrWhiteSpace(vfxName) || !vfxName.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase))
            return null;

        if (target == null) target = actor;
        if (!ActorVfxTargetGuard.CheckTargetReadOnly(target, vfxName) ||
            (actor != target && !ActorVfxTargetGuard.CheckTargetReadOnly(actor, vfxName))) return null;
        var result = _actorVfxCreate(vfxName, (nint)actor, (nint)target, -1f, '\0', 0, '\0');
        if (result == null) Brio.Log.Warning($"无法生成角色特效：{vfxName}");
        return result;
    }

    public unsafe bool TryReadActorVfxActiveFlag(VfxData* vfx, out uint activeFlag, out string instanceText)
    {
        activeFlag = 0u;
        instanceText = "未解析";
        if (vfx == null)
        {
            instanceText = "VfxData=null";
            return false;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)vfx, 440 + sizeof(void*)))
        {
            instanceText = "VfxData 不可读";
            return false;
        }
        VfxResourceInstance* vfxResourceInstance = vfx->VfxResourceInstance;
        if (vfxResourceInstance == null)
        {
            instanceText = "VfxResourceInstance=null（引擎还没建实例）";
            return false;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)vfxResourceInstance, 208L))
        {
            instanceText = $"VfxResourceInstance 不可读 0x{(nint)vfxResourceInstance:X}";
            return false;
        }
        activeFlag = vfxResourceInstance->ActiveFlag;
        instanceText = $"0x{(nint)vfxResourceInstance:X}";
        return true;
    }

    public unsafe void SetVFXSpeed(VfxResourceInstance* vfxResourceInstance, float speed)
    {
        if (vfxResourceInstance != null)
        {
            _vfxSetSpeed(vfxResourceInstance, speed);
        }
    }

    public unsafe void PauseVFX(VfxResourceInstance* vfxResourceInstance)
    {
        if (vfxResourceInstance != null)
        {
            _vfxPause(vfxResourceInstance);
        }
    }

    public unsafe void PlayStaticVFX(VfxObject* vfxInstance)
    {
        if (vfxInstance != null)
        {
            _vxfPlayStatic((nint)vfxInstance, 0f, uint.MaxValue);
        }
    }

    public unsafe bool IsActiveStatic(VfxObject* vfxInstance)
    {
        if (vfxInstance != null)
        {
            return _vfxIsActiveStatic(vfxInstance);
        }
        return false;
    }

    public unsafe void DestroyVFX(VfxData* vfxInstance)
    {
        if (vfxInstance != null)
        {
            vfxInstance->Vtable->Dtor(vfxInstance, 1u);
        }
    }

    public unsafe void RemoveActorVFX(VfxData* vfxInstance)
    {
        if (vfxInstance != null)
        {
            if (ActorVfxLifecycleHooked && _actorVfxRemove != null)
            {
                _actorVfxRemove((VfxObject*)vfxInstance, '\u0001');
            }
            else
            {
                DestroyVFX(vfxInstance);
            }
        }
    }

    public override void Dispose()
    {
        ActorVfxLifecycleHooked = false;
        _vfxResourceLoadDetour?.Dispose();
        _actorVfxRemoveHook?.Dispose();
        base.Dispose();
    }
}
