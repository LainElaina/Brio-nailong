using Brio.Capabilities.Actor;
using Brio.Capabilities.Posing;
using Brio.Entities.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.GPose;
using Brio.Game.WorldObjects;
using Brio.Game.WorldObjects.Objects;
using Brio.Resources;
using Brio.Resources.Extra;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ActionSheet = Lumina.Excel.Sheets.Action;

namespace Brio.Game.Actor;

// One performance per scene. Only the framework update advances the schedule.
// No combat action, live target selection, or delayed callbacks to stale actors.
internal sealed class SkillPlaybackService : IDisposable
{
    private readonly WorldObjectService _world;
    private readonly IFramework _framework;
    private readonly IClientState _client;
    private readonly GPoseService _pose;
    private readonly GameDataProvider _game;
    private readonly IDataManager _data;
    private readonly List<(ActorVfxObject Effect, SkillStage Stage)> _instances = [];
    private readonly Dictionary<ActorEntity, HashSet<ushort>> _played = [];
    private readonly Dictionary<ushort, SkillTimeline> _cache = [];
    private readonly SkillClock _clock = new();
    private ActorEntity? _caster, _target;
    private SkillPerformance? _running;
    private Quaternion? _original, _applied;
    private bool _hadOverride;
    private int _failed;

    public bool Active => _running != null;
    public string Status { get; private set; } = "";
    public bool InPose => _client.IsGPosing && _pose.IsGPosing && !_framework.IsFrameworkUnloading;
    public bool CanSpawn => _world.ActorVfxLifecycleAvailable;
    public IEnumerable<ActorEntity> Actors => _world.VfxActors.Where(a =>
        a.GameObject.IsGPose() && a.TryGetCapability<ActionTimelineCapability>(out _));

    public SkillPlaybackService(WorldObjectService world, IFramework framework, IClientState client,
        GPoseService pose, GameDataProvider game, IDataManager data)
    {
        _world = world;
        _framework = framework;
        _client = client;
        _pose = pose;
        _game = game;
        _data = data;
        framework.Update += Tick;
        pose.OnGPoseStateChange += PoseChanged;
    }

    public SkillPerformance Prepare(uint id, SkillOptions options)
    {
        if(!_game.GetExcelSheet<ActionSheet>().TryGetRow(id, out var row))
            throw new InvalidOperationException("当前国服技能表中没有这个技能。");
        ushort Resolve(uint key) => key is > 0 and <= ushort.MaxValue &&
            _game.ActionTimelines.TryGetRow(key, out var tl) && !string.IsNullOrWhiteSpace(tl.Key.ToString())
            ? (ushort)key : (ushort)0;
        bool Available(string p) => _game.PathDatabase.Vfx.Contains(p) && _data.FileExists(p);
        return SkillPerformance.FromAction(row, options, Resolve, ReadTimeline, Available, DualBoundVfx.Contains);
    }

    private SkillTimeline ReadTimeline(ushort id)
    {
        if(_cache.TryGetValue(id, out var parsed)) return parsed;
        var key = _game.ActionTimelines[id].Key.ToString();
        try
        {
            parsed = SkillTimeline.Read(_data.GetFile($"chara/action/{key}.tmb")?.Data);
        }
        catch(Exception ex)
        {
            Brio.Log.Warning(ex, $"无法读取技能时间轴 {key}");
            parsed = SkillTimeline.Empty;
        }
        if(_cache.Count >= 256) _cache.Clear();
        return _cache[id] = parsed;
    }

    public void Play(SkillPerformance plan, ActorEntity caster, ActorEntity target)
    {
        Stop();
        if(!Valid(caster) || !Valid(target))
        {
            Status = "演员已离场，请重新选择。";
            return;
        }
        _running = plan;
        _caster = caster;
        _target = target;
        _failed = 0;
        _clock.Start(Environment.TickCount64);
        Status = $"播放中 · {plan.Name} #{plan.ActionId}" + (plan.Options.Loop ? " · 循环" : "");
    }

    // Entity equality compares table IDs. A newly spawned actor can reuse an
    // old slot, so require the original entity instance before touching it.
    private bool Valid(ActorEntity actor) => InPose &&
        actor.EntityManager.TryGetEntity(actor.Id, out var live) && ReferenceEquals(live, actor) &&
        actor.GameObject.Address != 0 && actor.GameObject.IsValid() && actor.GameObject.IsGPose() &&
        actor.TryGetCapability<ActionTimelineCapability>(out _);

    private void Tick(IFramework framework)
    {
        if(_running is not { } plan || _caster is not { } a || _target is not { } b) return;
        try
        {
            if(!Valid(a) || !Valid(b))
            {
                Stop("演员已离场，演出已停止。");
                return;
            }
            if(!Ready(a) || (plan.Options.Hit && !Ready(b)))
            {
                Stop("演员动画已暂停，请恢复速度后重播。");
                return;
            }
            if(plan.Options.Face && a != b) Face(a, b);
            var state = _clock.Advance(plan, Environment.TickCount64, PlayCue);
            if(state == SkillClock.State.Finished) Stop($"播放完成 · {plan.Name}{FailureText}");
            else if(state == SkillClock.State.Rest)
            {
                ClearEffects();
                StopAnimations();
            }
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "本地技能演出已中断");
            Stop("技能演出中断，请检查演员和资源。");
        }
    }

    private static bool Ready(ActorEntity actor) => actor.TryGetCapability<ActionTimelineCapability>(out var cap)
        && !cap.IsPaused && cap.SpeedMultiplier > 0;

    private void Face(ActorEntity a, ActorEntity b)
    {
        if(!a.TryGetCapability<ModelPosingCapability>(out var model) ||
           !b.TryGetCapability<ModelPosingCapability>(out var other)) return;
        var transform = model.Transform;
        if(SkillPerformance.Facing(transform.Position, other.Transform.Position) is not { } facing) return;
        if(_original == null)
        {
            _original = transform.Rotation;
            _hadOverride = model.HasOverride;
        }
        if(_applied == facing && transform.Rotation == facing) return;
        transform.Rotation = facing;
        model.Transform = transform;
        _applied = facing;
    }

    private string FailureText => _failed == 0 ? "" : $" · {_failed} 条特效未生成";

    private void PlayCue(SkillCue cue)
    {
        var a = _caster!;
        var b = _target!;
        if(cue.Path is { } path)
        {
            var effect = CanSpawn ? _world.SpawnSkillEffect(path, cue.FromTarget ? b : a, cue.ToCaster ? a : b) : null;
            if(effect != null) _instances.Add((effect, cue.Stage));
            else
            {
                _failed++;
                Status = $"播放中 · {_running!.Name}{FailureText}";
            }
            return;
        }
        if(cue.Stage == SkillStage.Main) ClearEffects(castOnly: true);
        var actor = cue.Stage == SkillStage.Hit ? b : a;
        if(!actor.TryGetCapability<ActionTimelineCapability>(out var animation)) return;
        if(!_played.TryGetValue(actor, out var ids)) _played[actor] = ids = [];
        ids.Add(cue.Animation);
        animation.BlendTimeline(cue.Animation);
    }

    private void ClearEffects(bool castOnly = false)
    {
        for(int i = _instances.Count - 1; i >= 0; i--)
        {
            if(castOnly && _instances[i].Stage != SkillStage.Cast) continue;
            _instances[i].Effect.Dispose();
            _instances.RemoveAt(i);
        }
    }

    public void Stop(string message = "已停止")
    {
        if(!Active) return;
        _running = null;
        Status = message;
        ClearEffects();
        try
        {
            StopAnimations();
            if(_caster != null && _original is { } original && Valid(_caster) &&
               _caster.TryGetCapability<ModelPosingCapability>(out var model) && model.HasOverride)
            {
                var t = model.Transform;
                if(t.Rotation == _applied)
                {
                    t.Rotation = original;
                    if(!_hadOverride && model.OriginalTransform.Position == t.Position && model.OriginalTransform.Scale == t.Scale)
                        model.ResetTransform();
                    else model.Transform = t;
                }
            }
        }
        catch(Exception ex) { Brio.Log.Warning(ex, "技能演出结束时演员状态已变化"); }
        _caster = _target = null;
        _original = _applied = null;
    }

    private void StopAnimations()
    {
        try
        {
            foreach(var (actor, ids) in _played)
                if(Valid(actor) && actor.TryGetCapability<ActionTimelineCapability>(out var animation))
                    animation.StopPerformance(ids);
        }
        finally { _played.Clear(); }
    }

    private void PoseChanged(bool active)
    {
        if(!active) Stop("已退出集体动作");
    }

    public void Dispose()
    {
        _framework.Update -= Tick;
        _pose.OnGPoseStateChange -= PoseChanged;
        Stop();
    }
}
