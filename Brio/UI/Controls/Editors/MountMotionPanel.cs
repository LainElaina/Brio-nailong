using Brio.Capabilities.Actor;
using Brio.Config;
using Brio.Entities.Actor;
using Brio.Game.Actor.Extensions;
using Brio.Game.Types;
using Brio.Resources;
using Brio.Resources.Extra;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Controls.Editors;

internal sealed class MountMotionPanel
{
    private static readonly Lazy<Task<MountMotionCatalog>> Catalog =
        new(() => Task.Run(() => new MountMotionCatalog(GameDataProvider.Instance)));
    private static readonly string[] Categories = ["全部", "地面", "飞行", "水中", "专属"];
    private static readonly string[] Targets = ["按动作推荐", "骑手", "坐骑"];
    private string _rideQuery = "";
    private string _motionQuery = "";
    private bool _favoritesOnly;
    private int _group;
    private int _target;
    private ushort _ride;
    private ActorEntity? _lastOwner;

    internal void Draw(ActionTimelineCapability current)
    {
        if(!ImGui.CollapsingHeader("坐骑动画")) return;
        using var id = ImRaii.PushId("mount_motion");
        var task = Catalog.Value;
        if(!task.IsCompletedSuccessfully)
        {
            ImGui.TextDisabled(task.IsFaulted ? "坐骑数据加载失败，请检查游戏版本。" : "正在读取坐骑和技能…");
            return;
        }
        var catalog = task.Result;
        if(catalog.Rides.Count == 0)
        {
            ImGui.TextDisabled("没有可用坐骑。");
            return;
        }

        var owner = current.Actor.Parent as ActorEntity ?? current.Actor;
        owner.TryGetCapability<CompanionCapability>(out var companion);
        if(companion?.CanPreview != true) companion = null;
        var active = companion?.Character.GetCompanionInfo() ?? CompanionContainer.None;
        var activeId = active.Kind == CompanionKind.Mount ? active.Id : (ushort)0;
        if(!ReferenceEquals(owner, _lastOwner))
        {
            _lastOwner = owner;
            _ride = activeId;
            _rideQuery = _motionQuery = "";
        }

        var favorites = ConfigurationService.Instance.FavoriteMounts;
        var ride = catalog.Rides.Find(r => r.Id == _ride) ?? catalog.Rides[0];
        ImGui.SetNextItemWidth(-1);
        using(var combo = ImRaii.Combo("###mount_picker", ride.Label))
        {
            if(combo.Success)
            {
                if(ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("###filter_mount", "坐骑名、编号或模型码", ref _rideQuery, 100);
                ImGui.Checkbox("只看收藏", ref _favoritesOnly);
                bool found = false;
                foreach(var option in catalog.Rides)
                {
                    if(_favoritesOnly && !favorites.Contains(option.Id)) continue;
                    if(!option.Label.Contains(_rideQuery.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                    found = true;
                    if(ImGui.Selectable(option.Label, option.Id == ride.Id))
                    {
                        _ride = option.Id;
                        ride = option;
                        _rideQuery = "";
                        _target = 0;
                    }
                }
                if(!found) ImGui.TextDisabled("无匹配坐骑");
            }
        }

        if(ImGui.SmallButton(favorites.Contains(ride.Id) ? "取消收藏" : "收藏骑姿"))
        {
            if(!favorites.Add(ride.Id)) favorites.Remove(ride.Id);
            ConfigurationService.Instance.SaveEmoteFavorites();
        }
        ImGui.SameLine();
        ImGui.TextDisabled($"主座 · 共 {ride.Seats + 1} 座");
        var mount = companion?.ReadyMount(ride.Id);
        owner.TryGetCapability<ActionTimelineCapability>(out var rider);
        bool ready = mount != null && rider != null;
        if(companion == null)
            ImGui.TextWrapped("仅检索。请在集体动作中选用预留了宠物栏位的演员。");
        else if(activeId != ride.Id)
            ImGui.TextWrapped(active.Id == 0 ? "先加载坐骑，再选择骑姿。" : "加载会替换当前宠物、坐骑或配饰。");
        else if(!ready)
            ImGui.TextDisabled("正在等待坐骑模型就绪…");
        else
            ImGui.TextDisabled($"骑手 · {owner.FriendlyName}   坐骑 #{ride.Id}");

        using(ImRaii.Disabled(companion == null || activeId == ride.Id))
            if(ImGui.Button("加载坐骑"))
            {
                companion!.LoadRide(ride.Id);
                return;
            }
        ImGui.SameLine();
        using(ImRaii.Disabled(!ready))
            if(ImGui.Button("原生骑姿") && companion!.EnterRiding(ride.Id))
            {
                // The mount chooses the actual pose. Resolve the shared idle by key, never by Mount.RowId.
                var idle = catalog.Motions.Find(m => m.Key == "mount/mount_idle");
                if(idle != null) Play(rider!, idle.Id);
            }
        ImGui.SameLine();
        using(ImRaii.Disabled(companion?.HasPreview != true))
            if(ImGui.Button("还原坐骑"))
            {
                companion!.RestoreRide();
                return;
            }

        if(ready)
        {
            DrawActorButtons("骑手", rider!);
            DrawActorButtons("坐骑", mount!);
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("###motion_search", "动画 ID、技能名或资源键", ref _motionQuery, 120);
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.39f);
        ImGui.Combo("###motion_group", ref _group, Categories, Categories.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.Combo("###motion_target", ref _target, Targets, Targets.Length);
        ImGui.TextDisabled("点击播放 · 悬停查看资源键");
        using var list = ImRaii.Child("###mount_motions", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 8), true);
        if(!list.Success) return;
        bool any = false;
        var query = _motionQuery.Trim();
        foreach(var motion in catalog.Motions)
        {
            if(!motion.Matches(ride, _group, query)) continue;
            any = true;
            bool onRider = _target == 0 ? motion.Rider : _target == 1;
            var label = (onRider ? "[骑手] " : "[坐骑] ") + motion.Label;
            using(ImRaii.Disabled(!ready))
                if(ImGui.Selectable(label) && ready)
                {
                    if(!onRider || companion!.EnterRiding(ride.Id))
                        Play(onRider ? rider! : mount!, motion.Id);
                }
            if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip($"{label}\n{motion.Key}");
        }
        if(!any) ImGui.TextDisabled("当前坐骑和分类下没有匹配的动作。");
    }

    private static void Play(ActionTimelineCapability actor, ushort id)
    {
        if(!actor.Character.IsValid() || actor.IsPaused) return;
        if(actor.SpeedMultiplier == 0) actor.SetOverallSpeedOverride(1);
        actor.SlotedBlendAnimation = id;
        actor.BlendTimeline(id);
    }

    private static void DrawActorButtons(string name, ActionTimelineCapability actor)
    {
        using var id = ImRaii.PushId(name);
        ImGui.TextUnformatted(name);
        ImGui.SameLine();
        bool stopped = actor.SpeedMultiplier == 0f;
        if(ImGui.SmallButton(stopped ? "继续" : "暂停"))
            actor.SetOverallSpeedOverride(stopped ? 1f : 0f);
        if(actor.Actor.TryGetCapability<ActorAppearanceCapability>(out var appearance))
        {
            ImGui.SameLine();
            if(ImGui.SmallButton(appearance.IsHidden ? "显示" : "隐藏"))
                _ = appearance.ToggleHide();
        }
    }
}
