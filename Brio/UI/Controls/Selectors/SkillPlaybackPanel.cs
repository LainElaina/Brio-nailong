using Brio.Entities.Actor;
using Brio.Game.Actor;
using Brio.Resources.Extra;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Linq;

namespace Brio.UI.Controls.Selectors;

internal sealed class SkillPlaybackPanel
{
    private ActorEntity? _caster, _target;
    private bool _face = true, _cast = true, _effects = true, _hit = true, _loop;
    private int _hitDelay = -1, _pause = 500;
    private SkillPerformance? _plan;
    private (uint, SkillOptions)? _prepared;
    private string _error = "";
    public bool Expanded { get; private set; }

    public bool Draw(ActorEntity? current, ActionTimelineSelectorEntry? entry)
    {
        bool previous = Expanded;
        Expanded = ImGui.CollapsingHeader("技能播放设置");
        if(!Expanded) return previous;
        if(!Brio.TryGetService<SkillPlaybackService>(out var service) || !service.InPose)
        {
            ImGui.TextDisabled("请先进入集体动作。");
            return !previous;
        }

        var actors = service.Actors.ToList();
        var fallback = actors.FirstOrDefault(a => ReferenceEquals(a, current));
        var missingCaster = _caster != null && !actors.Any(a => ReferenceEquals(a, _caster));
        var missingTarget = _target != null && !actors.Any(a => ReferenceEquals(a, _target));
        VfxActorPicker.Draw("施放者", fallback == null ? "请选择演员" : $"当前 · {fallback.FriendlyName}",
            actors, _caster, out _caster, missingCaster ? "重新选择" : null);
        VfxActorPicker.Draw("技能目标", null, actors, _target, out _target, missingTarget ? "重新选择" : null);
        var caster = _caster ?? fallback;

        ImGui.Checkbox("自动朝向目标", ref _face);
        ImGui.SameLine();
        ImGui.Checkbox("播放施法动作", ref _cast);
        ImBrio.AttachToolTip("有读条的技能按国服技能表播放起手。关闭可直接播放主动作。");
        ImGui.Checkbox("播放关联特效", ref _effects);
        ImBrio.AttachToolTip("按技能时间轴补播 AVFX。若原动作自带的特效重叠，可关闭此项。");
        ImGui.SameLine();
        ImGui.Checkbox("播放目标命中效果", ref _hit);
        ImBrio.AttachToolTip("在目标上播放命中动画。补播特效开启时，也会播放目标轨道特效。");
        ImGui.Checkbox("循环播放", ref _loop);
        ImGui.SameLine();
        if(ImGui.SmallButton("调整时间")) ImGui.OpenPopup("skill_timing");
        using(var popup = ImRaii.Popup("skill_timing"))
        {
            if(popup.Success)
            {
                ImGui.TextDisabled("从主动作开始计时，-1 为自动估算");
                ImGui.InputInt("命中延迟（毫秒）", ref _hitDelay, 50, 250);
                _hitDelay = Math.Clamp(_hitDelay, -1, 60000);
                if(ImGui.SmallButton("恢复自动估算")) _hitDelay = -1;
                ImGui.InputInt("循环间隔（毫秒）", ref _pause, 100, 500);
                _pause = Math.Clamp(_pause, 0, 10000);
            }
        }

        uint id = entry?.TimelineType == ActionTimelineSelectorEntry.OriginalType.Action ? entry.SecondaryId : 0;
        var options = new SkillOptions(_face, _cast, _effects, _hit, _loop, _hitDelay, _pause);
        if(_prepared != (id, options))
        {
            _prepared = (id, options);
            _plan = null;
            _error = "";
            if(id != 0)
            {
                try { _plan = service.Prepare(id, options); }
                catch(Exception ex)
                {
                    _error = "技能缺少主动作或读取失败，请换一项。";
                    Brio.Log.Warning(ex, $"无法准备技能 #{id}");
                }
            }
        }
        if(_plan is { } plan)
        {
            ImGui.TextUnformatted($"{plan.Name} #{id} · 特效 {plan.Cues.Count(c => c.Path != null)} · 双端 {plan.Cues.Count(c => c.Dual)}");
            if(ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted($"总时长约 {plan.LengthMs / 1000f:0.00} 秒 · 命中延迟{(plan.EstimatedHit ? "估算" : "手动")} {plan.HitMs - plan.MainMs} 毫秒");
                foreach(var cue in plan.Cues)
                {
                    string stage = cue.Stage switch { SkillStage.Cast => "起手", SkillStage.Main => "主动作", _ => "命中" };
                    ImGui.TextUnformatted($"{cue.TimeMs,5} ms  {stage}  {(cue.Dual ? "[双端] " : "")}{cue.Path ?? $"动画 #{cue.Animation}"}");
                }
                ImGui.EndTooltip();
            }
            if(plan.MissingMainFile) ImGui.TextDisabled("主时间轴文件缺失，按可用阶段演出");
            if(_hit && !plan.Cues.Any(c => c.Stage == SkillStage.Hit))
                ImGui.TextDisabled("没有独立的目标命中阶段");
            if(_effects && !service.CanSpawn) ImGui.TextDisabled("绑定接口不可用，跳过补播特效");
        }
        else ImGui.TextDisabled(id == 0 ? "单击下方技能，选择后再播放" : _error);

        using(ImRaii.Disabled(_plan == null || caster == null || _target == null || missingCaster || missingTarget))
            if(ImGui.Button("播放完整技能")) service.Play(_plan!, caster!, _target!);
        ImGui.SameLine();
        using(ImRaii.Disabled(!service.Active))
            if(ImGui.Button("停止")) service.Stop();
        if(service.Status.Length > 0) ImGui.TextUnformatted(service.Status);
        return !previous;
    }
}
