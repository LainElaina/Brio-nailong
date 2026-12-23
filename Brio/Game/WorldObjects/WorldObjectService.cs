using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Brio.Core;
using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Entities.Core;
using Brio.Entities.WorldObjects;
using Brio.Game.Camera;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.VFX;
using Brio.Game.VFX.Intertop;
using Brio.Game.WorldObjects.Objects;
using Brio.Services;
using Brio.Services.MediatorMessages;
using Brio.Services.Models;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;

namespace Brio.Game.WorldObjects;

public class WorldObjectService : MediatorSubscriberBase
{
    private readonly IServiceProvider _serviceProvider;

    private readonly IObjectTable _gameObjects;

    private readonly IFramework _framework;

    private readonly VirtualCameraManager _cameraManager;

    private readonly EntityManager _entityManager;

    private readonly GPoseService _gPoseService;

    private readonly VFXService _vfxService;

    private readonly SGLService _sglService;

    private readonly ComponentSet<IWorldObject> _spawnedObjects = new ComponentSet<IWorldObject>();

    private readonly ComponentSet<WorldObjectEntity> _worldObjectEntities = new ComponentSet<WorldObjectEntity>();

    private const int ActorVfxVTableProbeBytes = 224;

    public int SpawnedCount => _worldObjectEntities.ActiveCount;

    public List<WorldObjectEntity> SpawnedEntities => _worldObjectEntities.ToList();

    public bool ActorVfxLifecycleAvailable => _vfxService.ActorVfxLifecycleHooked;
    public bool CanCapture => !_framework.IsFrameworkUnloading && _gPoseService.IsGPosing && _gameObjects.LocalPlayer != null;

    public string ActorVfxTargetName
    {
        get
        {
            try
            {
                if (_entityManager.SelectedEntity is ActorEntity { GameObject: not null } actorEntity)
                {
                    return actorEntity.FriendlyName;
                }
                return _gameObjects.LocalPlayer?.Name.ToString() ?? "(无本地角色)";
            }
            catch
            {
                return "(不可用)";
            }
        }
    }

    public WorldObjectService(IServiceProvider serviceProvider, IObjectTable gameObjects, IFramework framework, EntityManager entityManager, GPoseService gPoseService, VFXService vFXService, SGLService sGLService, VirtualCameraManager cameraManager, Mediator mediator)
        : base(mediator)
    {
        _serviceProvider = serviceProvider;
        _entityManager = entityManager;
        _framework = framework;
        _cameraManager = cameraManager;
        _gPoseService = gPoseService;
        _gameObjects = gameObjects;
        _vfxService = vFXService;
        _sglService = sGLService;
        mediator.Subscribe(this, (FrameworkUpdateMessage _) =>
        {
            OnFrameworkUpdate();
        });
        mediator.Subscribe(this, (GposeStateChangedMessage state) =>
        {
            OnGPoseStateChanged(state.NewState);
        });
    }

    private void OnGPoseStateChanged(bool state)
    {
        if (!state)
        {
            DestroyAll();
        }
    }

    private unsafe void OnFrameworkUpdate()
    {
        if (_framework.IsFrameworkUnloading || !_gPoseService.IsGPosing) return;
        try
        {
            ProcessActorVfxObjects();
        }
        catch (Exception exception)
        {
            Brio.Log.Debug(exception, "[ActorVfx诊断] ProcessActorVfxObjects 抛异常（已在每帧路径上拦截，不影响其它物体）");
        }
        for (int num = _spawnedObjects.NextAvailableIndex - 1; num >= 0; num--)
        {
            IWorldObject worldObject = _spawnedObjects.Components[num];
            if (!(worldObject is StaticVfxObject staticVfxObject))
            {
                if (!(worldObject is BrioPropObject brioPropObject))
                {
                    if (!(worldObject is BGOObject bGOObject))
                    {
                        if (worldObject is FurnitureObject { IsValid: not false, IsDirty: not false } furnitureObject)
                        {
                            furnitureObject.SGL->Instances.SetCollidersActive(active: false);
                            if (furnitureObject.VsualStateDirty)
                            {
                                furnitureObject.ClearColor();
                            }
                        }
                    }
                    else if (bGOObject.IsValid && bGOObject.IsDirty)
                    {
                        bGOObject.BgObject->UpdateCulling();
                    }
                }
                else if (brioPropObject.IsValid && brioPropObject.IsDirty)
                {
                    brioPropObject.Reload();
                }
            }
            else if (staticVfxObject.IsValid)
            {
                if (staticVfxObject.IsDirty)
                {
                    staticVfxObject.IsDirty = false;
                    staticVfxObject.TryApplyEngineFlags(247);
                }
                if ((staticVfxObject.Moved && staticVfxObject.ShouldStartWithoutSpeed) || (staticVfxObject.IsDirty && staticVfxObject.ShouldStartWithoutSpeed))
                {
                    staticVfxObject.Moved = false;
                    staticVfxObject.SetSpeed(0f);
                }
                if (staticVfxObject.IsLooping && staticVfxObject.Expires < DateTime.Now)
                {
                    staticVfxObject.Expires = DateTime.Now.AddSeconds(staticVfxObject.VfxRefreshIntervalSeconds);
                    staticVfxObject.Resume();
                }
            }
        }
    }

    private void ProcessActorVfxObjects()
    {
        for (int num = _spawnedObjects.NextAvailableIndex - 1; num >= 0; num--)
        {
            if (_spawnedObjects.Components[num] is ActorVfxObject actorVfxObject)
            {
                try
                {
                    actorVfxObject.ProcessTick();
                }
                catch (Exception exception)
                {
                    Brio.Log.Debug(exception, "[ActorVfx诊断] 角色特效每帧处理抛异常（已拦截，跳过该条本轮）path=" + actorVfxObject.Path);
                }
            }
        }
    }

    public void SpawnBgObject(string path)
    {
        _framework.RunOnFrameworkThread(() => SpawnBgObjectInternal(path));
    }

    public void SpawnProp(WeaponCreateInfo path)
    {
        _framework.RunOnFrameworkThread(() => SpawnPropInternal(path));
    }

    public void SpawnStaticVfx(string path)
    {
        _framework.RunOnFrameworkThread(() => SpawnStaticVfxInternal(path));
    }

    public void SpawnFurniture(string path)
    {
        _framework.RunOnFrameworkThread(() => SpawnFurnitureInternal(path));
    }

    public Task<BGOObject?> SpawnBgObjectAsync(string path)
    {
        return _framework.RunOnFrameworkThread(() => SpawnBgObjectInternal(path));
    }

    public Task<FurnitureObject?> SpawnFurnitureAsync(string path, bool suppressNativeAppearance = false)
    {
        return _framework.RunOnFrameworkThread(() => SpawnFurnitureInternal(path, suppressNativeAppearance));
    }

    public Task<StaticVfxObject?> SpawnStaticVfxAsync(string path, bool allowActorRedirect = true)
    {
        return _framework.RunOnFrameworkThread(() => SpawnStaticVfxInternal(path, allowActorRedirect));
    }

    public Task<nint> ProbeVfxObjectVTableAsync(string path)
    {
        return _framework.RunOnFrameworkThread(() => ProbeVfxObjectVTableInternal(path));
    }

    private unsafe nint ProbeVfxObjectVTableInternal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return 0;
        }
        StaticVfxObject? staticVfxObject = null;
        try
        {
            staticVfxObject = new StaticVfxObject(path, _vfxService, new Transform
            {
                Position = (_gameObjects.LocalPlayer?.Position ?? Vector3.Zero),
                Rotation = Quaternion.Identity,
                Scale = Vector3.One
            });
            VfxObject* vFX = staticVfxObject.VFX;
            if (vFX == null)
            {
                Brio.Log.Warning("[BrioVfx] 临时静态特效取虚表失败: 引擎没返回 VfxObject（path=" + path + "）");
                return 0;
            }
            if (!NativeMemoryGuard.IsSafeReadableRange((nint)vFX, sizeof(VfxObject)))
            {
                Brio.Log.Warning($"[BrioVfx] 临时静态特效取虚表失败: VfxObject 区间不可读（path={path} 指针=0x{(nint)vFX:X}）");
                return 0;
            }
            if (!NativeMemoryGuard.IsSafeVirtualTablePointer((nint)vFX, 224))
            {
                Brio.Log.Warning($"[BrioVfx] 临时静态特效取虚表失败: 虚表不可读（path={path} 指针=0x{(nint)vFX:X}）");
                return 0;
            }
            return *(nint*)vFX;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[BrioVfx] 临时静态特效取 VfxObject 虚表抛出异常（按取不到处理）path=" + path);
            return 0;
        }
        finally
        {
            try
            {
                staticVfxObject?.Destroy();
            }
            catch (Exception exception2)
            {
                Brio.Log.Error(exception2, "[BrioVfx] 销毁临时静态特效失败（引擎对象可能残留，但已不再被任何代码引用）path=" + path);
            }
        }
    }

    private BGOObject? SpawnBgObjectInternal(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || _gameObjects.LocalPlayer == null)
        {
            return null;
        }
        BGOObject bGOObject = new BGOObject(path, new Transform
        {
            Position = _gameObjects.LocalPlayer.Position,
            Rotation = Quaternion.Identity,
            Scale = new Vector3(1f, 1f, 1f)
        });
        bGOObject.SetIndex(_spawnedObjects.Add(bGOObject));
        CreateAndAttachEntity(bGOObject);
        return bGOObject;
    }

    private StaticVfxObject? SpawnStaticVfxInternal(string path, bool allowActorRedirect = true)
    {
        if (!_gPoseService.IsGPosing || _gameObjects.LocalPlayer == null || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        if (!path.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) && !path.StartsWith("bgcommon/", StringComparison.OrdinalIgnoreCase) && VfxBindingInspector.IsActorBound(path))
        {
            ActorVfxObject.ActorVfxKind kind = (StatusVfxDatabase.IsStatusVfxPath(path) ? ActorVfxObject.ActorVfxKind.Status : ActorVfxObject.ActorVfxKind.Target);
            if (allowActorRedirect) SpawnActorVfxEntityOnFrameworkThread(path, kind);
            return null;
        }
        StaticVfxObject staticVfxObject = new StaticVfxObject(path, _vfxService, new Transform
        {
            Position = _gameObjects.LocalPlayer.Position,
            Rotation = Quaternion.Identity,
            Scale = new Vector3(1f, 1f, 1f)
        });
        staticVfxObject.SetIndex(_spawnedObjects.Add(staticVfxObject));
        CreateAndAttachEntity(staticVfxObject);
        return staticVfxObject;
    }

    public void SpawnActorVfx(string path)
    {
        _framework.RunOnFrameworkThread(() =>
        {
            SpawnActorVfxEntityOnFrameworkThread(path);
        });
    }

    public void SpawnActorVfx(string path, ActorVfxObject.ActorVfxKind kind)
    {
        _framework.RunOnFrameworkThread(() =>
        {
            SpawnActorVfxEntityOnFrameworkThread(path, kind);
        });
    }

    public Task<ActorVfxObject?> SpawnActorVfxLikeUiAsync(string path, ActorVfxObject.ActorVfxKind kind)
    {
        return _framework.RunOnFrameworkThread(() => SpawnActorVfxEntityOnFrameworkThread(path, kind));
    }

    public Task<ActorVfxObject?> SpawnActorVfxAsync(string path, IGameObject target, string targetName, ActorVfxObject.ActorVfxKind kind = ActorVfxObject.ActorVfxKind.Actor)
    {
        return _framework.RunOnFrameworkThread(() => SpawnActorVfxOnTargetInternal(path, target, targetName, kind));
    }

    internal IEnumerable<ActorEntity> VfxActors => _entityManager.TryGetAllActors()
        .Where(actor => actor.GameObject is ICharacter character && character.IsValid());

    internal void SpawnTargetVfx(string path, ActorEntity? caster, ActorEntity? receiver)
    {
        _framework.RunOnFrameworkThread(() =>
        {
            if (!_gPoseService.IsGPosing) return;
            if ((caster != null && !VfxActors.Contains(caster)) ||
                (receiver != null && !VfxActors.Contains(receiver)))
            {
                Brio.NotifyError("施放者或目标已离场，请重新选择。");
                return;
            }
            string targetName;
            IGameObject? target;
            if (receiver != null)
            {
                target = receiver.GameObject;
                targetName = receiver.FriendlyName;
            }
            else target = ResolveActorVfxTarget(out _, out targetName);

            if (target is not ICharacter || SpawnActorVfxOnTargetInternal(path, target, targetName,
                    ActorVfxObject.ActorVfxKind.Target, caster?.GameObject, caster?.FriendlyName) == null)
                Brio.NotifyError("目标特效生成失败，请检查演员、特效路径和客户端支持。");
        });
    }

    private static bool IsActorSafeToSpawnOn(IGameObject? target, string kindName, string path)
    {
        if (target == null || target.Address == IntPtr.Zero)
        {
            string value = ((target == null) ? "目标为空" : "目标地址为0");
            Brio.Log.Warning($"无法生成{kindName} '{path}'：目标角色指针为空，已跳过。");
            Brio.Log.Warning($"[ActorVfx诊断] C: 闸门拦截 path={path} 原因={value}（{kindName}）");
            return false;
        }
        if (!NativeMemoryGuard.IsSafeReadablePtr(target.Address))
        {
            Brio.Log.Warning($"无法生成{kindName} '{path}'：目标角色地址不可读（0x{target.Address:X}），已跳过。");
            Brio.Log.Warning($"[ActorVfx诊断] C: 闸门拦截 path={path} 原因=目标地址不可读(0x{target.Address:X})（{kindName}）");
            return false;
        }
        if (!NativeMemoryGuard.IsSafeVirtualTablePointer(target.Address, 224))
        {
            Brio.Log.Warning($"无法生成{kindName} '{path}'：目标角色虚表不可读（0x{target.Address:X}），已跳过。");
            Brio.Log.Warning($"[ActorVfx诊断] C: 闸门拦截 path={path} 原因=目标虚表不可读(0x{target.Address:X})（{kindName}）");
            return false;
        }
        Brio.Log.Debug($"[ActorVfx诊断] C: 闸门通过 path={path} 目标=0x{target.Address:X}（{kindName}）");
        return true;
    }

    private unsafe ActorVfxObject? SpawnActorVfxEntityOnFrameworkThread(string path, ActorVfxObject.ActorVfxKind kind = ActorVfxObject.ActorVfxKind.Actor)
    {
        if (!_gPoseService.IsGPosing || string.IsNullOrWhiteSpace(path)) return null;
        var target = ResolveActorVfxTarget(out _, out var targetName);
        return target == null ? null : SpawnActorVfxOnTargetInternal(path, target, targetName, kind);
    }

    // Performance effects belong to the running performance, never to the saved scene.
    internal ActorVfxObject? SpawnSkillEffect(string path, ActorEntity caster, ActorEntity target)
        => SpawnActorVfxOnTargetInternal(path, target.GameObject, target.FriendlyName,
            ActorVfxObject.ActorVfxKind.Target, caster.GameObject, caster.FriendlyName, transient: true);

    private unsafe ActorVfxObject? SpawnActorVfxOnTargetInternal(string path, IGameObject target, string targetName,
        ActorVfxObject.ActorVfxKind kind = ActorVfxObject.ActorVfxKind.Actor, IGameObject? caster = null, string? casterName = null,
        bool transient = false)
    {
        string text = ActorVfxObject.KindName(kind);
        if (!_gPoseService.IsGPosing || string.IsNullOrWhiteSpace(path) || target == null || target.Address == IntPtr.Zero)
        {
            string value;
            if (string.IsNullOrWhiteSpace(path))
            {
                value = "路径为空";
            }
            else
            {
                value = ((target == null) ? "目标为空" : "目标地址为0");
            }
            Brio.Log.Warning($"[ActorVfx诊断] C: 闸门拦截（进入生成前就返回） path={path} 原因={value}（{text}）");
            return null;
        }
        if (!target.IsValid() || !IsActorSafeToSpawnOn(target, text, path) ||
            (caster != null && (!caster.IsValid() || !IsActorSafeToSpawnOn(caster, "施放者", path))))
        {
            return null;
        }
        if (!_vfxService.ActorVfxLifecycleHooked)
        {
            Brio.Log.Warning($"[ActorVfx诊断] B: ActorVfxLifecycleHooked=False → 本条直接放弃（返回 null，不生成） path={path} 目标='{targetName}'（{text}）");
            return null;
        }
        if(!transient) _vfxService.RemoveHandledVFX(path);
        global::Brio.Game.VFX.Intertop.VfxData* ptr = _vfxService.CreateActorVFX(path, caster ?? target, target);
        if (ptr == null)
        {
            Brio.Log.Warning("在 '" + targetName + "' 上创建特效失败：" + path);
            return null;
        }
        ActorVfxObject actorVfxObject = new ActorVfxObject(path, ptr, target, targetName, _vfxService, new Transform
        {
            Position = target.Position,
            Rotation = Quaternion.Identity,
            Scale = new Vector3(1f, 1f, 1f)
        }, kind, caster, casterName);
        if(transient) return actorVfxObject;
        actorVfxObject.SetIndex(_spawnedObjects.Add(actorVfxObject));
        CreateAndAttachEntity(actorVfxObject);
        return actorVfxObject;
    }

    public Task<(IGameObject? Target, string Description, string TargetName)> ResolveActorVfxTargetAsync()
    {
        return _framework.RunOnFrameworkThread(() => (target: ResolveActorVfxTarget(out string description, out string targetName), description: description, targetName: targetName));
    }

    private IGameObject? ResolveActorVfxTarget(out string description, out string targetName)
    {
        if (_entityManager.SelectedEntity is ActorEntity { GameObject: not null } actorEntity)
        {
            description = "所选角色 '" + actorEntity.FriendlyName + "'";
            targetName = actorEntity.FriendlyName;
            return actorEntity.GameObject;
        }
        description = "本地角色";
        IPlayerCharacter? localPlayer = _gameObjects.LocalPlayer;
        targetName = ((localPlayer == null) ? "本地角色" : localPlayer.Name.ToString());
        return localPlayer;
    }

    private IGameObject? FindActorGameObjectByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }
        IGameObject? match = null;
        foreach (var actor in _entityManager.TryGetAllActors())
        {
            if (actor?.GameObject is not { } obj || obj.Address == 0 || actor.FriendlyName != name) continue;
            if (match != null && match.Address != obj.Address) return null;
            match = obj;
        }
        if (match == null && _gameObjects.LocalPlayer is { } local && local.Name.ToString() == name)
            return local;
        return match;
    }

    private BrioPropObject? SpawnPropInternal(WeaponCreateInfo? wci)
    {
        if (!wci.HasValue || _gameObjects.LocalPlayer == null)
        {
            return null;
        }
        BrioPropObject brioPropObject = new BrioPropObject(wci.Value, new Transform
        {
            Position = _gameObjects.LocalPlayer.Position,
            Rotation = Quaternion.Identity,
            Scale = new Vector3(1f, 1f, 1f)
        });
        brioPropObject.SetIndex(_spawnedObjects.Add(brioPropObject));
        CreateAndAttachEntity(brioPropObject);
        return brioPropObject;
    }

    private FurnitureObject? SpawnFurnitureInternal(string path, bool suppressNativeAppearance = false)
    {
        if (!_gPoseService.IsGPosing || _gameObjects.LocalPlayer == null) return null;
        FurnitureObject furnitureObject = new FurnitureObject(path, _sglService, new Transform
        {
            Position = _gameObjects.LocalPlayer.Position,
            Rotation = Quaternion.Identity,
            Scale = new Vector3(1f, 1f, 1f)
        }, suppressNativeAppearance);
        furnitureObject.SetIndex(_spawnedObjects.Add(furnitureObject));
        CreateAndAttachEntity(furnitureObject);
        return furnitureObject;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CreateAndAttachEntity(IWorldObject obj)
    {
        WorldObjectEntity component = _entityManager.CreateEntityOnEntityContainer<WorldObjectEntity>(new object[1] { obj });
        obj.SetEntityIndex(_worldObjectEntities.Add(component));
    }

    public unsafe void SpawnFromDTO(WorldObjectDTO dto, Vector3? anchor = null, FolderEntity? folder = null)
    {
        Transform transform = dto.Transform;
        transform.Position = (anchor.HasValue ? (anchor.Value + dto.RelativePosition) : dto.Transform.Position);
        switch (dto.ObjectType)
        {
        case WorldObjectType.BgObject:
            _framework.RunOnFrameworkThread(() =>
            {
                BGOObject? bGOObject = SpawnBgObjectInternal(dto.Path);
                bGOObject?.SetTransform(transform);
                MoveToFolder(bGOObject, folder);
            });
            break;
        case WorldObjectType.StaticVfx:
            _framework.RunOnFrameworkThread(() =>
            {
                StaticVfxObject? staticVfxObject = SpawnStaticVfxInternal(dto.Path);
                staticVfxObject?.SetTransform(transform);
                if (dto.Color.HasValue)
                {
                    if (staticVfxObject != null && staticVfxObject.VFX != null) staticVfxObject.VFX->Color = dto.Color.Value;
                }
                MoveToFolder(staticVfxObject, folder);
            });
            break;
        case WorldObjectType.ActorVfx:
        case WorldObjectType.StatusVfx:
        case WorldObjectType.TargetVfx:
            _framework.RunOnFrameworkThread(() =>
            {
                ActorVfxObject.ActorVfxKind kind = dto.ObjectType switch
                {
                    WorldObjectType.StatusVfx => ActorVfxObject.ActorVfxKind.Status,
                    WorldObjectType.TargetVfx => ActorVfxObject.ActorVfxKind.Target,
                    _ => ActorVfxObject.ActorVfxKind.Actor,
                };
                IGameObject? gameObject = FindActorGameObjectByName(dto.ActorVfxTargetName);
                if (gameObject == null)
                {
                    Brio.Log.Warning($"场景中的特效目标不存在或重名，跳过绑定：{dto.ActorVfxTargetName}");
                    return;
                }
                var caster = FindActorGameObjectByName(dto.ActorVfxCasterName);
                if (dto.ActorVfxCasterName != null && caster == null)
                {
                    Brio.Log.Warning($"场景中的施放者不存在或重名，跳过绑定：{dto.ActorVfxCasterName}");
                    return;
                }
                var effect = SpawnActorVfxOnTargetInternal(dto.Path, gameObject, dto.ActorVfxTargetName!, kind, caster, dto.ActorVfxCasterName);
                if (effect != null)
                {
                    if (dto.Color.HasValue) effect.Color = dto.Color.Value;
                    MoveToFolder(effect, folder);
                }
            });
            break;
        case WorldObjectType.Furniture:
            _framework.RunOnFrameworkThread(() =>
            {
                FurnitureObject? worldObj = SpawnFurnitureInternal(dto.Path);
                worldObj?.SetTransform(transform);
                _framework.RunUntilSatisfied(() => (!(worldObj?.VsualStateDirty)) ?? false, (bool _) =>
                {
                    if (dto.Color.HasValue)
                    {
                        worldObj?.SetCustomColor(dto.Color.Value);
                    }
                    else if (dto.StainID != 0)
                    {
                        worldObj?.SetStain((byte)dto.StainID);
                    }
                }, 1000, 1, deferOnceOnSuccess: false);
                MoveToFolder(worldObj, folder);
            });
            break;
        case WorldObjectType.Prop:
            if (dto.PropModel != null)
            {
                _framework.RunOnFrameworkThread(() =>
                {
                    BrioPropObject? brioPropObject = SpawnPropInternal(dto.PropModel.ToWeaponCreateInfo());
                    brioPropObject?.SetTransform(transform);
                    MoveToFolder(brioPropObject, folder);
                });
            }
            break;
        }
    }

    private void MoveToFolder(IWorldObject? obj, FolderEntity? folder)
    {
        if (obj != null && folder is not null)
        {
            WorldObjectEntity worldObjectEntity = _worldObjectEntities.Components[obj.EntityIndex];
            if ((object)worldObjectEntity != null)
            {
                _entityManager.MoveEntity(worldObjectEntity, folder);
            }
        }
    }

    public void Clone(IWorldObject obj)
    {
        Transform currentTransform = obj.Transform;
        switch (obj.ObjectType)
        {
        case WorldObjectType.BgObject:
            _framework.RunOnFrameworkThread(() =>
            {
                SpawnBgObjectInternal(obj.Path)?.SetTransform(currentTransform);
            });
            break;
        case WorldObjectType.StaticVfx:
            _framework.RunOnFrameworkThread(() =>
            {
                SpawnStaticVfxInternal(obj.Path)?.SetTransform(currentTransform);
            });
            break;
        case WorldObjectType.ActorVfx:
        case WorldObjectType.StatusVfx:
        case WorldObjectType.TargetVfx:
            _framework.RunOnFrameworkThread(() =>
            {
                if (obj is ActorVfxObject actorVfxObject)
                {
                    IGameObject? targetObject = actorVfxObject.TargetObject;
                    if (targetObject != null)
                    {
                        ActorVfxObject? actorVfxObject2 = SpawnActorVfxOnTargetInternal(obj.Path, targetObject, actorVfxObject.TargetName, actorVfxObject.Kind, actorVfxObject.CasterObject, actorVfxObject.CasterName);
                        if (actorVfxObject2 != null)
                        {
                            actorVfxObject2.Color = actorVfxObject.Color;
                        }
                    }
                }
            });
            break;
        case WorldObjectType.Furniture:
            _framework.RunOnFrameworkThread(() =>
            {
                FurnitureObject? worldObj = SpawnFurnitureInternal(obj.Path);
                worldObj?.SetTransform(currentTransform);
                FurnitureObject? furniture = obj as FurnitureObject;
                if (furniture != null)
                {
                    _framework.RunUntilSatisfied(() => (!(worldObj?.VsualStateDirty)) ?? false, (bool _) =>
                    {
                        if (furniture.IsCustomColor)
                        {
                            worldObj?.SetCustomColor(furniture.CustomColor);
                        }
                        else if (furniture.StainID != 0)
                        {
                            worldObj?.SetStain(furniture.StainID);
                        }
                    }, 1000, 1, deferOnceOnSuccess: false);
                }
            });
            break;
        case WorldObjectType.Prop:
            _framework.RunOnFrameworkThread(() =>
            {
                if (obj is not BrioPropObject prop) return;
                WeaponCreateInfo weaponInfo = prop.WeaponInfo;
                SpawnPropInternal(weaponInfo)?.SetTransform(currentTransform);
            });
            break;
        }
    }

    public unsafe void MoveToCamera(IWorldObject obj)
    {
        if (_cameraManager.CurrentCamera != null)
        {
            VirtualCamera currentCamera = _cameraManager.CurrentCamera;
            Vector3 position = ((!currentCamera.IsFreeCamera) ? currentCamera.BrioCamera->Position : currentCamera.Position);
            Transform transform = obj.Transform;
            transform.Position = position;
            obj.SetTransform(transform);
        }
    }

    public void DestroyAll()
    {
        if (_framework.IsFrameworkUnloading)
        {
            return;
        }
        _framework.RunOnFrameworkThread(() =>
        {
            foreach (IWorldObject spawnedObject in _spawnedObjects)
            {
                Destroy(spawnedObject);
            }
            _spawnedObjects.Clear();
            _worldObjectEntities.Clear();
        });
    }

    public void Destroy(IWorldObject obj)
    {
        _framework.RunOnFrameworkThread(() =>
        {
            // A cancelled job may release the same object after GPose cleanup or slot reuse.
            if ((uint)obj.Index >= _spawnedObjects.NextAvailableIndex ||
                !ReferenceEquals(_spawnedObjects.Components[obj.Index], obj)) return;
            _spawnedObjects.Remove(obj.Index);
            var worldObjectEntity = _worldObjectEntities.Components[obj.EntityIndex];
            if (worldObjectEntity is not null && ReferenceEquals(worldObjectEntity.GameBgObject, obj))
            {
                _entityManager.DetachEntity(worldObjectEntity, dispose: true);
                _worldObjectEntities.Remove(obj.EntityIndex);
            }
            obj.Dispose();
        });
    }

    public override void Dispose()
    {
        DestroyAll();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
