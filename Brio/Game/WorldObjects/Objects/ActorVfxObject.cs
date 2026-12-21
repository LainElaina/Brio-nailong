using System;
using System.Numerics;
using Brio.Core;
using Brio.Game.Core;
using Brio.Game.VFX.Intertop;
using Dalamud.Game.ClientState.Objects.Types;

namespace Brio.Game.WorldObjects.Objects;

public class ActorVfxObject : WorldObject
{
    private enum State
    {
        Alive,
        Respawning,
        Ended,
        Hidden
    }

    public enum ActorVfxKind
    {
        Actor,
        Status,
        Target
    }

    private readonly VFXService _vfxService;

    private unsafe VfxData* _vfx;

    private State _state;

    private DateTime _respawnAt;

    private int _respawnAttempts;

    private IGameObject? _target;

    private bool _hidden;

    private bool _paused;

    private float _speed = 1f;

    private bool _speedSet;

    private Vector3 _intensity = Vector3.One;

    private bool _intensitySet;

    private Vector4 _color = Vector4.One;

    private bool _colorSet;

    private nint _pauseAppliedInstance;

    private const int ActorVfxDiagActiveFlagWarmupFrames = 3;

    private const int ActorVfxDiagActiveFlagGiveUpFrames = 180;

    private int _diagActiveFlagFrames;

    private bool _diagActiveFlagDone;

    public bool IsLooping { get; set; } = true;

    public int LoopRespawnDelayMs { get; set; } = 200;

    public int MaxRespawnAttempts { get; set; } = 10;

    public int RespawnRetryDelayMs { get; set; } = 400;

    public DateTime DeadSince { get; private set; }

    // Null means that the caster follows the target, including when retargeted.
    public IGameObject? CasterObject { get; private set; }
    public string? CasterName { get; private set; }
    public IGameObject? TargetObject => _target;

    public string TargetName { get; private set; } = string.Empty;

    public ActorVfxKind Kind { get; private set; }

    public override WorldObjectType ObjectType => Kind switch
    {
        ActorVfxKind.Status => WorldObjectType.StatusVfx,
        ActorVfxKind.Target => WorldObjectType.TargetVfx,
        _ => WorldObjectType.ActorVfx,
    };

    public override string FriendlyName { get; protected set; } = "角色特效";

    public unsafe override nint Address => (nint)_vfx;

    public unsafe VfxData* VfxDataPointer => _vfx;

    public unsafe override bool IsValid
    {
        get
        {
            if (_vfx != null)
            {
                return _state == State.Alive;
            }
            return false;
        }
    }

    public bool IsHidden => _hidden;

    public unsafe override bool IsVisible
    {
        get
        {
            return !_hidden;
        }
        set
        {
            if (_hidden == !value)
            {
                return;
            }
            _hidden = !value;
            if (_hidden)
            {
                if (_vfx != null)
                {
                    _vfxService.RemoveActorVFX(_vfx);
                    _vfx = null;
                }
                _state = State.Hidden;
                Brio.Log.Verbose("角色特效已隐藏：" + Path);
            }
            else
            {
                Brio.Log.Verbose("角色特效已显示（重新生成）：" + Path);
                Reload();
            }
        }
    }

    public bool HasEnded => _state == State.Ended;

    public bool IsRespawning => _state == State.Respawning;

    public int RespawnCount { get; private set; }

    public bool IsPaused => _paused;

    public unsafe bool CanControlInstance => GetResourceInstance() != null;

    public unsafe float Speed
    {
        get
        {
            if (_paused)
            {
                return 0f;
            }
            VfxResourceInstance* resourceInstance = GetResourceInstance();
            if (resourceInstance == null)
            {
                return LogicalSpeed();
            }
            return resourceInstance->Speed;
        }
    }

    public unsafe Vector3 Intensity
    {
        get
        {
            VfxResourceInstance* resourceInstance = GetResourceInstance();
            if (resourceInstance == null)
            {
                return LogicalIntensity();
            }
            return resourceInstance->Intensity;
        }
    }

    public unsafe Vector4 Color
    {
        get
        {
            VfxResourceInstance* resourceInstance = GetResourceInstance();
            if (resourceInstance == null)
            {
                return LogicalColor();
            }
            return resourceInstance->Color;
        }
        set
        {
            _color = value;
            _colorSet = true;
            ApplyInstanceParams();
        }
    }

    public bool NeedsRemoval => false;

    public static string KindName(ActorVfxKind kind)
    {
        return kind switch
        {
            ActorVfxKind.Status => "状态特效",
            ActorVfxKind.Target => "目标特效",
            _ => "角色特效",
        };
    }

    public unsafe ActorVfxObject(string path, VfxData* vfx, IGameObject target, string targetName, VFXService vfxService, Transform transform, ActorVfxKind kind = ActorVfxKind.Actor,
        IGameObject? caster = null, string? casterName = null)
    {
        Path = path;
        _vfx = vfx;
        _target = target;
        TargetName = targetName;
        _vfxService = vfxService;
        Transform = transform;
        OriginalTransform = transform;
        Kind = kind;
        CasterObject = caster;
        CasterName = casterName;
        FriendlyName = KindName(kind);
        _vfxService.ActorVfxRemoved += OnActorVfxRemoved;
    }

    private unsafe void OnActorVfxRemoved(VfxData* vfx)
    {
        if (vfx != _vfx)
        {
            return;
        }
        _vfx = null;
        _pauseAppliedInstance = IntPtr.Zero;
        if (_hidden)
        {
            _state = State.Hidden;
            return;
        }
        if (IsLooping)
        {
            IGameObject? target = _target;
            if (target != null && target.Address != IntPtr.Zero)
            {
                _state = State.Respawning;
                _respawnAttempts = 0;
                _respawnAt = DateTime.UtcNow.AddMilliseconds(LoopRespawnDelayMs);
                return;
            }
        }
        _state = State.Ended;
        DeadSince = DateTime.UtcNow;
    }

    public void ProcessTick()
    {
        if (_state == State.Hidden)
        {
            return;
        }
        if (_state == State.Respawning)
        {
            if (DateTime.UtcNow >= _respawnAt)
            {
                TryRespawn();
            }
        }
        else if (_state == State.Alive)
        {
            try
            {
                DiagLogActiveFlagOnce();
            }
            catch (Exception exception)
            {
                _diagActiveFlagDone = true;
                Brio.Log.Debug(exception, "[ActorVfx诊断] E: ActiveFlag 诊断失败（已忽略）path=" + Path);
            }
            ApplyInstanceParams();
        }
    }

    private unsafe void DiagLogActiveFlagOnce()
    {
        if (_diagActiveFlagDone)
        {
            return;
        }
        _diagActiveFlagFrames++;
        if (_diagActiveFlagFrames >= 3)
        {
            if (_vfxService.TryReadActorVfxActiveFlag(_vfx, out uint activeFlag, out string instanceText))
            {
                _diagActiveFlagDone = true;
                Brio.Log.Info($"[ActorVfx诊断] E: ActiveFlag=0x{activeFlag:X8} 位解释: bit0(PendingStop/待停止)={(((activeFlag & 1) != 0) ? "是" : "否")} bit1(loaded/已就绪)={(((activeFlag & 2) != 0) ? "是" : "否")} bit2={(((activeFlag & 4) != 0) ? "是" : "否")} bit7(角色已绑定)={(((activeFlag & 0x80) != 0) ? "是" : "否")} | 实例={instanceText} 第{_diagActiveFlagFrames}帧 path={Path}");
            }
            else if (_diagActiveFlagFrames >= 180)
            {
                _diagActiveFlagDone = true;
                Brio.Log.Warning($"[ActorVfx诊断] E: ActiveFlag 读不到（{instanceText}），已等 {_diagActiveFlagFrames} 帧后放弃 path={Path}");
            }
        }
    }

    private unsafe void TryRespawn()
    {
        if (_hidden)
        {
            _state = State.Hidden;
            return;
        }
        IGameObject? target = _target;
        if (target == null || target.Address == IntPtr.Zero)
        {
            Brio.Log.Warning("角色特效重生成失败：目标实体已不存在（" + TargetName + "）");
            _state = State.Ended;
            DeadSince = DateTime.UtcNow;
            return;
        }
        if (!target.IsValid() || (CasterObject != null && !CasterObject.IsValid()))
        {
            _state = State.Ended;
            DeadSince = DateTime.UtcNow;
            return;
        }
        VfxData* ptr = _vfxService.CreateActorVFX(Path, CasterObject ?? target, target);
        if (ptr != null)
        {
            _vfx = ptr;
            _state = State.Alive;
            DeadSince = default;
            _respawnAttempts = 0;
            _pauseAppliedInstance = IntPtr.Zero;
            RespawnCount++;
            ApplyInstanceParams();
            return;
        }
        _respawnAttempts++;
        if (_respawnAttempts <= MaxRespawnAttempts)
        {
            _respawnAt = DateTime.UtcNow.AddMilliseconds(RespawnRetryDelayMs);
            Brio.Log.Verbose($"角色特效重生成第 {_respawnAttempts}/{MaxRespawnAttempts} 次重试：{Path} -> {TargetName}");
        }
        else
        {
            Brio.Log.Warning($"角色特效重生成连续 {MaxRespawnAttempts} 次失败，已暂停重生成（可手动点「重新生成」）：{Path} -> {TargetName}");
            _state = State.Ended;
            DeadSince = DateTime.UtcNow;
        }
    }

    public unsafe void Reload()
    {
        _hidden = false;
        if (_vfx != null)
        {
            _vfxService.RemoveActorVFX(_vfx);
            _vfx = null;
        }
        IGameObject? target = _target;
        if (target == null || target.Address == IntPtr.Zero)
        {
            _state = State.Ended;
            DeadSince = DateTime.UtcNow;
        }
        else
        {
            _state = State.Respawning;
            _respawnAttempts = 0;
            _respawnAt = DateTime.UtcNow;
        }
    }

    public void Pause()
    {
        _paused = true;
        _speedSet = true;
        _pauseAppliedInstance = IntPtr.Zero;
        ApplyInstanceParams();
    }

    public void Resume()
    {
        _paused = false;
        if (_speed <= 0f)
        {
            _speed = 1f;
        }
        _speedSet = true;
        _pauseAppliedInstance = IntPtr.Zero;
        ApplyInstanceParams();
    }

    public void SetSpeed(float speed)
    {
        _speed = speed;
        _speedSet = true;
        ApplyInstanceParams();
    }

    public void SetIntensity(Vector3 intensity)
    {
        _intensity = intensity;
        _intensitySet = true;
        ApplyInstanceParams();
    }

    public void ChangeCaster(IGameObject? caster, string? name)
    {
        if (caster != null && (!caster.IsValid() || caster.Address == 0)) return;
        CasterObject = caster;
        CasterName = caster == null ? null : name;
        if (!_hidden) Reload();
    }

    public void Retarget(IGameObject newTarget, string newTargetName)
    {
        if (newTarget != null && newTarget.Address != IntPtr.Zero)
        {
            _target = newTarget;
            TargetName = newTargetName;
            if (!_hidden)
            {
                Reload();
            }
        }
    }

    public override void Recreate(string path)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            Path = path;
            FriendlyPath = string.Empty;
            PathMeta = null;
            Reload();
        }
    }

    public override Transform GetTransform()
    {
        return Transform;
    }

    public override void SetTransform(Transform transform)
    {
        Transform = transform;
    }

    public unsafe override void Destroy()
    {
        if (_vfx != null)
        {
            _vfxService.RemoveActorVFX(_vfx);
            _vfx = null;
        }
        _state = State.Ended;
        DeadSince = DateTime.UtcNow;
    }

    public unsafe override void Dispose()
    {
        if (_vfx != null)
        {
            try
            {
                _vfxService.RemoveActorVFX(_vfx);
            }
            catch (Exception exception)
            {
                Brio.Log.Error(exception, "ActorVfxObject 清理失败: " + Path);
            }
            _vfx = null;
        }
        _vfxService.ActorVfxRemoved -= OnActorVfxRemoved;
        GC.SuppressFinalize(this);
    }

    private Vector3 LogicalIntensity()
    {
        if (!_intensitySet)
        {
            return Vector3.One;
        }
        return _intensity;
    }

    private Vector4 LogicalColor()
    {
        if (!_colorSet)
        {
            return Vector4.One;
        }
        return _color;
    }

    private float LogicalSpeed()
    {
        if (!_speedSet)
        {
            return 1f;
        }
        if (!(_speed > 0f))
        {
            return 1f;
        }
        return _speed;
    }

    private unsafe VfxResourceInstance* GetResourceInstance()
    {
        if (_vfx == null)
        {
            return null;
        }
        nint num;
        try
        {
            num = (nint)((long*)_vfx)[55];
        }
        catch
        {
            return null;
        }
        if (!IsSafeReadablePtr(num))
        {
            return null;
        }
        return (VfxResourceInstance*)num;
    }

    private unsafe void ApplyInstanceParams()
    {
        VfxResourceInstance* resourceInstance = GetResourceInstance();
        if (resourceInstance != null)
        {
            if (_intensitySet)
            {
                resourceInstance->Intensity = _intensity;
            }
            if (_colorSet)
            {
                resourceInstance->Color = _color;
            }
            _pauseAppliedInstance = IntPtr.Zero;
            _vfxService.SetVFXSpeed(resourceInstance, _paused ? 0f : LogicalSpeed());
        }
    }

    internal static bool IsSafeReadablePtr(nint ptr)
    {
        return NativeMemoryGuard.IsSafeReadablePtr(ptr);
    }
}
