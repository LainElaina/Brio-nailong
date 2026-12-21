using Brio.Entities;
using Brio.Entities.Actor;
using Brio.Game.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Types;
using Brio.UI.Widgets.Actor;
using Dalamud.Game.ClientState.Objects.Types;
using Microsoft.Extensions.DependencyInjection;
using System;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace Brio.Capabilities.Actor;

public unsafe class CompanionCapability : ActorCharacterCapability
{
    public ModeType Mode { get; }

    private readonly ActorSpawnService _actorSpawnService;
    private readonly EntityManager _entityManager;

    public CompanionCapability(ActorEntity parent, ModeType mode, ActorSpawnService actorSpawnService, EntityManager entityManager) : base(parent)
    {
        _actorSpawnService = actorSpawnService;
        _entityManager = entityManager;

        Mode = mode;
        Widget = new CompanionWidget(this);
    }

    internal bool CanPreview => Mode == ModeType.Owner && _actorSpawnService.IsInGPose &&
        Actor.IsAttached && Character.IsValid() && Character.HasCompanionSlot();

    private CompanionContainer? _beforePreview;
    private CompanionContainer _preview;
    private (CharacterModes Mode, byte Param)? _beforeRiding;
    internal bool HasPreview => _beforePreview.HasValue;

    internal void LoadRide(ushort id)
    {
        if (!CanPreview || id == 0 || id > short.MaxValue) return;
        var current = Character.GetCompanionInfo();
        var next = new CompanionContainer(CompanionKind.Mount, id);
        if (current == next) return;
        LeaveRiding();
        _beforePreview ??= current;
        _preview = next;
        _actorSpawnService.CreateCompanion(Character, next);
    }

    internal ActionTimelineCapability? ReadyMount(ushort id)
    {
        if (!CanPreview || Character.GetCompanionInfo() != new CompanionContainer(CompanionKind.Mount, id) ||
            GetCompanionAsEntity() is not ActorEntity mount || !mount.IsAttached ||
            !mount.TryGetCapability<ActionTimelineCapability>(out var animation) ||
            !animation.Character.IsValid() || animation.Character.Native() != Character.Native()->Mount.MountObject ||
            !animation.Character.Native()->GameObject.IsReadyToDraw() || animation.Character.Native()->GameObject.DrawObject == null)
            return null;
        return animation;
    }

    internal bool EnterRiding(ushort id)
    {
        if (ReadyMount(id) == null) return false;
        var rider = Character.Native();
        if (rider->Mode is not (CharacterModes.Normal or CharacterModes.Mounted))
        {
            Brio.NotifyError("请先停止基础动作或其他占用骑手的动作。");
            return false;
        }
        _preview = new CompanionContainer(CompanionKind.Mount, id);
        _beforePreview ??= _preview;
        _beforeRiding ??= (rider->Mode, rider->ModeParam);
        rider->SetMode(CharacterModes.Mounted, 0);
        return true;
    }

    private void LeaveRiding()
    {
        if (_beforeRiding is not { } original) return;
        _beforeRiding = null;
        if (!CanPreview || Character.GetCompanionInfo() != _preview) return;
        var rider = Character.Native();
        if (rider->Mode == CharacterModes.Mounted && original.Mode != CharacterModes.Mounted)
            rider->SetMode(original.Mode, original.Param);
    }

    internal void RestoreRide()
    {
        if (!CanPreview || _beforePreview is not { } old) return;
        var current = Character.GetCompanionInfo();
        LeaveRiding();
        _beforePreview = null;
        if (current == old || (current != _preview && current != CompanionContainer.None)) return;
        _actorSpawnService.CreateCompanion(Character, old);
    }

    public void DestroyCompanion()
    {
        SetCompanion(CompanionContainer.None);
    }

    public void SetCompanion(CompanionContainer container)
    {
        LeaveRiding();
        _beforePreview = null;
        _actorSpawnService.CreateCompanion(Character, container);
    }

    public unsafe Entities.Core.Entity? GetCompanionAsEntity()
    {
        if(Character.HasSpawnedCompanion())
        {
            if(_entityManager.TryGetEntity(&((FFXIVClientStructs.FFXIV.Client.Game.Character.Companion*)Character.Native()->ChildObject)->Character.GameObject, out Entities.Core.Entity? actor))
            {
                return actor;
            }
        }

        return null;
    }

    public static CompanionCapability? CreateIfEligible(IServiceProvider provider, ActorEntity entity)
    {
        if(entity.GameObject is ICharacter character && character.HasCompanionSlot())
            return ActivatorUtilities.CreateInstance<CompanionCapability>(provider, entity, ModeType.Owner);

        if(entity.Parent is ActorEntity parentEntity && parentEntity.GameObject is ICharacter parentCharacter && parentCharacter.HasCompanionSlot())
            return ActivatorUtilities.CreateInstance<CompanionCapability>(provider, parentEntity, ModeType.Companion);

        return null;
    }

    public enum ModeType
    {
        Owner,
        Companion
    }
}
