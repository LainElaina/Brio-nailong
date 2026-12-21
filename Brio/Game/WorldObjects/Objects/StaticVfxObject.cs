using System;
using System.IO;
using System.Numerics;
using Brio.Core;
using Brio.Game.Core;
using Brio.Game.VFX.Intertop;
using Brio.Resources;
using Brio.Resources.Extra;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Brio.Game.WorldObjects.Objects;

public class StaticVfxObject : WorldObject
{
    public enum VfxReadyStatus
    {
        Ready,
        NotReadyPointer,
        NotReadyVTable,
        NotReadyResource
    }

    private const int VfxObjectVTableProbeBytes = 224;

    private const int VfxResourceInstanceProbeBytes = 208;

    private readonly VFXService _vFXService;

    public unsafe VfxObject* VFX;

    public DateTime Expires;

    public bool IsLooping;

    public bool WantsReload;

    public bool ShouldResume = true;

    public bool ShouldStartWithoutSpeed;

    public bool Moved;

    private bool _engineInstanceDestroyed;

    private string? _lastNotReadyLog;

    public bool NeedsRefresh
    {
        get
        {
            if (IsValid)
            {
                return DateTime.UtcNow >= Expires;
            }
            return false;
        }
    }

    public int VfxRefreshIntervalSeconds { get; set; } = 15;

    public override WorldObjectType ObjectType => WorldObjectType.StaticVfx;

    public override string FriendlyName { get; protected set; } = "特效";

    public VfxReadyStatus LastReadyStatus { get; private set; } = VfxReadyStatus.NotReadyPointer;

    public string LastReadyStatusText => DescribeReadyStatus(LastReadyStatus);

    public bool IsEngineReady => InspectVfx() == VfxReadyStatus.Ready;

    public override string FriendlyPath
    {
        get
        {
            if (string.IsNullOrEmpty(field))
            {
                PathData? pathDataByPath = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(Path);
                if (pathDataByPath != null)
                {
                    FriendlyName = pathDataByPath.Name;
                }
                return field = System.IO.Path.GetFileNameWithoutExtension(Path);
            }
            return field;
        }
        set;
    }

    public unsafe override nint Address => (nint)VFX;

    public unsafe VfxResourceInstance* VfxResource
    {
        get
        {
            VfxReadyStatus vfxReadyStatus = (LastReadyStatus = InspectVfx(requireResource: true));
            if (vfxReadyStatus != VfxReadyStatus.Ready)
            {
                return null;
            }
            return (VfxResourceInstance*)VFX->VfxResourceInstance;
        }
    }

    public unsafe Vector3 Intensity
    {
        get
        {
            VfxResourceInstance* vfxResource = VfxResource;
            if (vfxResource == null)
            {
                return Vector3.Zero;
            }
            return vfxResource->Intensity;
        }
    }

    public unsafe float Speed
    {
        get
        {
            VfxResourceInstance* vfxResource = VfxResource;
            if (vfxResource == null)
            {
                return 0f;
            }
            return vfxResource->Speed;
        }
    }

    public unsafe override bool IsVisible
    {
        get
        {
            if (!EnsureReadyForEngine("IsVisible"))
            {
                return false;
            }
            return ((VFXObject*)VFX)->Alpha > 0f;
        }
        set
        {
            if (EnsureReadyForEngine("IsVisible"))
            {
                ((VFXObject*)VFX)->Alpha = (value ? 1f : 0f);
            }
        }
    }

    public static string DescribeReadyStatus(VfxReadyStatus status)
    {
        return status switch
        {
            VfxReadyStatus.Ready => "已就绪",
            VfxReadyStatus.NotReadyPointer => "未就绪(指针不可用)",
            VfxReadyStatus.NotReadyVTable => "未就绪(虚表不可用)",
            VfxReadyStatus.NotReadyResource => "未就绪(资源实例不可用)",
            _ => "未就绪(未知原因)",
        };
    }

    public StaticVfxObject(string path, VFXService vFXService, Transform transform)
    {
        Path = path;
        _vFXService = vFXService;
        Transform = transform;
        OriginalTransform = Transform;
        Create();
    }

    private unsafe VfxReadyStatus InspectVfx(bool requireResource = false)
    {
        if (_engineInstanceDestroyed)
        {
            return VfxReadyStatus.NotReadyPointer;
        }
        VfxObject* vFX = VFX;
        if (vFX == null)
        {
            return VfxReadyStatus.NotReadyPointer;
        }
        if (!NativeMemoryGuard.IsSafeReadableRange((nint)vFX, sizeof(VfxObject)))
        {
            return VfxReadyStatus.NotReadyPointer;
        }
        if (!NativeMemoryGuard.IsSafeVirtualTablePointer((nint)vFX, 224))
        {
            return VfxReadyStatus.NotReadyVTable;
        }
        if (requireResource)
        {
            nint vfxResourceInstance = (nint)vFX->VfxResourceInstance;
            if (vfxResourceInstance == IntPtr.Zero)
            {
                return VfxReadyStatus.NotReadyResource;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange(vfxResourceInstance, 208L))
            {
                return VfxReadyStatus.NotReadyResource;
            }
        }
        return VfxReadyStatus.Ready;
    }

    private bool EnsureReadyForEngine(string caller, bool requireResource = false)
    {
        VfxReadyStatus vfxReadyStatus = (LastReadyStatus = InspectVfx(requireResource));
        if (vfxReadyStatus == VfxReadyStatus.Ready)
        {
            return true;
        }
        LogNotReady(caller, vfxReadyStatus);
        return false;
    }

    private unsafe void LogNotReady(string caller, VfxReadyStatus status)
    {
        string text = DescribeReadyStatus(status);
        string text2 = caller + "|" + text;
        if (!string.Equals(text2, _lastNotReadyLog, StringComparison.Ordinal))
        {
            _lastNotReadyLog = text2;
            Brio.Log.Debug($"[StaticVfx] {text} → 不调引擎（{caller}） path={Path} 地址=0x{(nint)VFX:X} —— 交给上层等几帧重试");
        }
    }

    private unsafe bool Create()
    {
        _vFXService.AddHandledVFX(Path);
        VFX = VfxObject.Create(Path, string.Empty);
        _engineInstanceDestroyed = false;
        if (!IsValid)
        {
            LastReadyStatus = VfxReadyStatus.NotReadyPointer;
            _vFXService.RemoveHandledVFX(Path);
            return false;
        }
        if (!EnsureReadyForEngine("Create:SomeFlags"))
        {
            return false;
        }
        VFX->SomeFlags &= 247;
        if (!EnsureReadyForEngine("Create:Update"))
        {
            return false;
        }
        VFX->Update(0f);
        SetTransform(Transform);
        if (!EnsureReadyForEngine("Create:PlayStaticVFX"))
        {
            return false;
        }
        _vFXService.PlayStaticVFX(VFX);
        Expires = DateTime.UtcNow + TimeSpan.FromSeconds(VfxRefreshIntervalSeconds);
        IsVisible = true;
        LastReadyStatus = VfxReadyStatus.Ready;
        return true;
    }

    public unsafe override void Recreate(string path)
    {
        Destroy();
        Path = path;
        PathMeta = null;
        FriendlyPath = string.Empty;
        VFX = null;
        Create();
    }

    public unsafe bool Reload()
    {
        _vFXService.AddHandledVFX(Path);
        VFX = VfxObject.Create(Path, string.Empty);
        _engineInstanceDestroyed = false;
        if (!IsValid)
        {
            LastReadyStatus = VfxReadyStatus.NotReadyPointer;
            LogNotReady("Reload:Create", VfxReadyStatus.NotReadyPointer);
            return false;
        }
        SetTransform(Transform);
        IsDirty = false;
        if (!EnsureReadyForEngine("Reload:SomeFlags"))
        {
            return false;
        }
        VFX->SomeFlags &= 247;
        if (!EnsureReadyForEngine("Reload:Update"))
        {
            return false;
        }
        VFX->Update(0f);
        if (!EnsureReadyForEngine("Reload:PlayStaticVFX"))
        {
            return false;
        }
        _vFXService.PlayStaticVFX(VFX);
        Expires = DateTime.UtcNow + TimeSpan.FromSeconds(VfxRefreshIntervalSeconds);
        IsVisible = true;
        LastReadyStatus = VfxReadyStatus.Ready;
        return true;
    }

    public void CheckRefresh()
    {
        if (NeedsRefresh && IsLooping)
        {
            if (IsValid)
            {
                Destroy();
            }
            Reload();
        }
    }

    public unsafe bool TryApplyEngineFlags(byte flags)
    {
        if (!EnsureReadyForEngine("TryApplyEngineFlags"))
        {
            return false;
        }
        VFX->SomeFlags = flags;
        VFX->Update(0f);
        return true;
    }

    public unsafe void Resume()
    {
        if (EnsureReadyForEngine("Resume"))
        {
            _vFXService.PlayStaticVFX(VFX);
        }
    }

    public unsafe void Pause()
    {
        VfxResourceInstance* vfxResource = VfxResource;
        if (vfxResource == null)
        {
            LogNotReady("Pause", LastReadyStatus);
        }
        else
        {
            _vFXService.PauseVFX(vfxResource);
        }
    }

    public unsafe bool IsActive()
    {
        if (!EnsureReadyForEngine("IsActive"))
        {
            return false;
        }
        return _vFXService.IsActiveStatic(VFX);
    }

    public unsafe void SetSpeed(float speed)
    {
        VfxResourceInstance* vfxResource = VfxResource;
        if (vfxResource == null)
        {
            LogNotReady("SetSpeed", LastReadyStatus);
        }
        else
        {
            _vFXService.SetVFXSpeed(vfxResource, speed);
        }
    }

    public unsafe void SetIntensity(Vector3 intensity)
    {
        VfxResourceInstance* vfxResource = VfxResource;
        if (vfxResource == null)
        {
            LogNotReady("SetIntensity", LastReadyStatus);
            return;
        }
        vfxResource->Intensity = intensity;
        if (EnsureReadyForEngine("SetIntensity:NotifyTransformChanged"))
        {
            VFX->NotifyTransformChanged();
            VFX->UpdateCulling();
        }
    }

    public unsafe override Transform GetTransform()
    {
        if (!EnsureReadyForEngine("GetTransform"))
        {
            return Transform.Identity;
        }
        return new Transform
        {
            Position = VFX->Position,
            Rotation = VFX->Rotation,
            Scale = VFX->Scale
        };
    }

    public unsafe override void SetTransform(Transform transform)
    {
        Transform = transform;
        if (EnsureReadyForEngine("SetTransform"))
        {
            VFX->Position = transform.Position;
            VFX->Rotation = transform.Rotation;
            VFX->Scale = transform.Scale;
            VFX->NotifyTransformChanged();
            VFX->UpdateCulling();
            if (ShouldResume)
            {
                Resume();
            }
            Moved = true;
        }
    }

    public unsafe override void Destroy()
    {
        VfxReadyStatus vfxReadyStatus = InspectVfx();
        if (vfxReadyStatus == VfxReadyStatus.Ready)
        {
            VFX->CleanupRender();
            VFX->Dtor(1);
        }
        else
        {
            LastReadyStatus = vfxReadyStatus;
            LogNotReady("Destroy", vfxReadyStatus);
        }
        VFX = null;
        _engineInstanceDestroyed = true;
        _vFXService.RemoveHandledVFX(Path);
    }

    public unsafe override void Dispose()
    {
        if (IsValid)
        {
            Destroy();
        }
        VFX = null;
        GC.SuppressFinalize(this);
    }
}
