using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Brio.Resources.Extra;

internal readonly record struct SkillOptions(bool Face, bool Cast, bool Effects, bool Hit, bool Loop,
    int HitDelayMs = -1, int PauseMs = 500);

internal enum SkillStage { Cast, Main, Hit }

internal sealed class SkillClock
{
    internal enum State { Playing, Rest, Finished }
    private long _start;
    private int _next;

    public void Start(long now)
    {
        _start = now;
        _next = 0;
    }

    public State Advance(SkillPerformance plan, long now, Action<SkillCue> play)
    {
        long elapsed = now - _start;
        if(elapsed < 0) return State.Playing;
        // After a stalled frame never replay a backlog of missed cycles.
        if(elapsed >= plan.LengthMs)
        {
            if(!plan.Options.Loop) return State.Finished;
            Start(now + Math.Clamp(plan.Options.PauseMs, 0, 10000));
            return State.Rest;
        }
        while(_next < plan.Cues.Length && plan.Cues[_next].TimeMs <= elapsed)
            play(plan.Cues[_next++]);
        return State.Playing;
    }
}

internal readonly record struct SkillCue(int TimeMs, SkillStage Stage, ushort Animation,
    string? Path = null, bool FromTarget = false, bool ToCaster = false, bool Dual = false);

internal sealed record SkillPerformance(uint ActionId, string Name, SkillOptions Options,
    SkillCue[] Cues, int LengthMs, int HitMs, int MainMs, bool EstimatedHit, bool MissingMainFile)
{
    public static SkillPerformance FromAction(Lumina.Excel.Sheets.Action row, SkillOptions options,
        Func<uint, ushort> resolve, Func<ushort, SkillTimeline> read, Func<string, bool> available, Func<string, bool> dual)
    {
        var start = resolve(row.AnimationStart.ValueNullable?.Name.RowId ?? 0);
        var main = resolve(row.AnimationEnd.RowId);
        var hit = resolve(row.ActionTimelineHit.RowId);
        var cast = row.VFX.ValueNullable?.VFX.ValueNullable?.Location.ToString();
        string? path = string.IsNullOrWhiteSpace(cast) ? null : $"vfx/common/eff/{cast}.avfx".ToLowerInvariant();
        return Build(row.RowId, row.Name.ToString(), options, row.Cast100ms * 100,
            path, start, main, hit, read, available, dual);
    }

    public static SkillPerformance Build(uint id, string name, SkillOptions options, int castMs,
        string? castPath, ushort start, ushort main, ushort hit, Func<ushort, SkillTimeline> read,
        Func<string, bool> available, Func<string, bool> dual)
    {
        if(main == 0) throw new ArgumentException("技能没有可用的主动作");
        var cues = new List<SkillCue>();
        int offset = options.Cast ? Math.Clamp(castMs, 0, 60000) : 0;
        var motion = read(main);
        int delay = options.HitDelayMs < 0 ? motion.ImpactMs ?? 600 : Math.Clamp(options.HitDelayMs, 0, 60000);
        int impact = offset + delay;
        int finish = offset + Math.Max(motion.LengthMs, 1000);

        void AddEffects(SkillTimeline part, SkillStage stage, int time)
        {
            if(!options.Effects) return;
            foreach(var fx in part.Effects)
            {
                if(stage == SkillStage.Cast && fx.TimeMs >= offset) continue;
                bool onHit = fx.TargetTrack || stage == SkillStage.Hit;
                if(onHit && !options.Hit) continue;
                if(!available(fx.Path)) continue;
                int at = time + fx.TimeMs;
                if(stage == SkillStage.Main && fx.TargetTrack && options.HitDelayMs >= 0)
                    at = impact + Math.Max(0, fx.TimeMs - (motion.ImpactMs ?? fx.TimeMs));
                bool twoEnds = dual(fx.Path);
                cues.Add(new(at, onHit ? SkillStage.Hit : stage, 0, fx.Path,
                    fx.Origin == 2 || (stage == SkillStage.Hit && !twoEnds), fx.Goal == 1, twoEnds));
            }
        }

        if(offset > 0)
        {
            if(start != 0 && start != main)
            {
                cues.Add(new(0, SkillStage.Cast, start));
                AddEffects(read(start), SkillStage.Cast, 0);
            }
            if(options.Effects && castPath != null && available(castPath) && !cues.Any(c => c.Path == castPath))
                cues.Add(new(0, SkillStage.Cast, 0, castPath, ToCaster: true));
        }
        cues.Add(new(offset, SkillStage.Main, main));
        AddEffects(motion, SkillStage.Main, offset);
        if(options.Hit && hit != 0)
        {
            var reaction = read(hit);
            cues.Add(new(impact, SkillStage.Hit, hit));
            AddEffects(reaction, SkillStage.Hit, impact);
            finish = Math.Max(finish, impact + Math.Max(800, reaction.LengthMs));
        }
        var ordered = cues.Distinct().OrderBy(c => c.TimeMs).ThenBy(c => c.Path != null).ToArray();
        finish = Math.Max(finish, ordered[^1].TimeMs + 1000);
        return new(id, name, options, ordered, finish, impact, offset, options.HitDelayMs < 0,
            motion == SkillTimeline.Empty);
    }

    public static Quaternion? Facing(Vector3 a, Vector3 b)
    {
        var d = b - a;
        if(!float.IsFinite(d.X) || !float.IsFinite(d.Z) || d.X * d.X + d.Z * d.Z < 0.0001f) return null;
        return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(d.X, d.Z));
    }
}
