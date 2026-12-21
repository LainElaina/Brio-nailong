using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Brio.Capabilities.WorldObjects;
using Brio.Entities.Actor;
using Brio.Game.Actor.Appearance;
using Brio.Game.Types;
using Brio.Game.WorldObjects.Objects;
using Brio.Input;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.UI.Controls.Editors;
using Brio.UI.Controls.Selectors;
using Brio.UI.Controls.Stateless;
using Brio.UI.Widgets.Core;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using Lumina.Excel.Sheets;
using OneOf.Types;

namespace Brio.UI.Widgets.WorldObjects;

public class WorldObjectWidget(WorldObjectTransformCapability worldcap) : Widget<WorldObjectTransformCapability>(worldcap)
{
    private readonly ITransformableEditor _transformableEditor = new ITransformableEditor();

    private int _selector;

    private const ActorEquipSlot _propSlots = ActorEquipSlot.Prop;

    private const ActorEquipSlot _weaponSlots = ActorEquipSlot.MainHand | ActorEquipSlot.OffHand;

    private static readonly DyeSelector _dye0Selector = new DyeSelector("dye_0_selector");

    private static readonly DyeSelector _dye1Selector = new DyeSelector("dye_1_selector");

    private static readonly GearSelector _gearSelector = new GearSelector("gear_selector");

    private static readonly FurnitureSelector _furnitureSelector = new FurnitureSelector("furniture_selector");

    private static readonly WorldObjectSelector _worldObjectSelector = new WorldObjectSelector("world_object_selector");

    private static readonly VfxSelector _vfxSelector = new VfxSelector("vfx_selector");

    public override string HeaderName => "物体编辑";

    public override WidgetFlags Flags => WidgetFlags.DefaultOpen | WidgetFlags.DrawBody | WidgetFlags.HasAdvanced | WidgetFlags.CanHide;

    private Vector2 IconSize => new Vector2(ImGui.GetTextLineHeight() * 3.9f);

    public override void ToggleAdvancedWindow()
    {
        UIManager.Instance.ToggleCatalogWindow();
    }

    public override void DrawBody()
    {
        bool overlayOpen = Capability.OverlayOpen;
        if (ImBrio.FontIconButton($"overlay_{Capability.Entity.Id}", overlayOpen ? FontAwesomeIcon.EyeSlash : FontAwesomeIcon.Eye, overlayOpen ? "关闭叠加层" : "打开叠加层"))
        {
            Capability.OverlayOpen = !overlayOpen;
        }
        ImBrio.VerticalSeparator(24f);
        if (ImBrio.FontIconButton($"undo_{Capability.Entity.Id}", FontAwesomeIcon.Reply, "撤销", Capability.CanUndo) || (InputManagerService.ActionKeysPressedLastFrame(InputAction.Posing_Undo) && Capability.CanUndo))
        {
            Capability.Undo();
        }
        ImGui.SameLine();
        if (ImBrio.FontIconButton($"redo_{Capability.Entity.Id}", FontAwesomeIcon.Share, "重做", Capability.CanRedo) || (InputManagerService.ActionKeysPressedLastFrame(InputAction.Posing_Redo) && Capability.CanRedo))
        {
            Capability.Redo();
        }
        if (Capability.GameBgObject is StaticVfxObject staticVfxObject)
        {
            ImBrio.VerticalSeparator(24f);
            float speed = staticVfxObject.Speed;
            if (ImBrio.ToggelFontIconButton($"vfx_play_pause_{Capability.Entity.Id}", (speed == 0f) ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, Vector2.Zero, speed == 0f, 0u, (speed == 0f) ? "继续" : "暂停"))
            {
                if (speed == 0f)
                {
                    staticVfxObject.Resume();
                    staticVfxObject.SetSpeed(1f);
                }
                else
                {
                    staticVfxObject.Pause();
                    staticVfxObject.SetSpeed(0f);
                }
            }
            ImBrio.VerticalSeparator(24f);
            if (ImBrio.ToggelFontIconButton($"vfx_should_resume_{Capability.Entity.Id}", FontAwesomeIcon.LocationPinLock, Vector2.Zero, staticVfxObject.ShouldResume, 0u, staticVfxObject.ShouldResume ? "应更新：开" : "应更新：关"))
            {
                staticVfxObject.ShouldResume = !staticVfxObject.ShouldResume;
            }
            ImBrio.AttachToolTip("\n部分特效需要启用此项才会运行！\n但启用后可能导致特效闪烁，因为会重新启动。\n\n若禁用此项，更新位置时特效可能不会运行。\n若出现此情况，可点击「更新」按钮修复。");
            ImGui.SameLine();
            if (ImBrio.ToggelFontIconButton($"vfx_should_start_without_speed_{Capability.Entity.Id}", FontAwesomeIcon.Gauge, Vector2.Zero, staticVfxObject.ShouldStartWithoutSpeed, 0u, staticVfxObject.ShouldStartWithoutSpeed ? "无速度启动：开" : "无速度启动：关"))
            {
                staticVfxObject.ShouldStartWithoutSpeed = !staticVfxObject.ShouldStartWithoutSpeed;
            }
            ImBrio.AttachToolTip("\n启用后特效将以零速度启动！\n可点击「更新」按钮重新播放特效。");
            ImGui.SameLine();
            if (ImBrio.ToggelFontIconButton($"vfx_looping_{Capability.Entity.Id}", FontAwesomeIcon.Repeat, Vector2.Zero, staticVfxObject.IsLooping, 0u, staticVfxObject.IsLooping ? "循环：开" : "循环：关"))
            {
                staticVfxObject.Expires = DateTime.Now.AddSeconds(staticVfxObject.VfxRefreshIntervalSeconds);
                staticVfxObject.IsLooping = !staticVfxObject.IsLooping;
            }
            ImBrio.AttachToolTip("\n启用后特效将在指定时间后重新启动！");
        }
        else if (Capability.GameBgObject is ActorVfxObject actorVfxObject)
        {
            ImBrio.VerticalSeparator(24f);
            if (ImBrio.ToggelFontIconButton($"actorvfx_visible_{Capability.Entity.Id}", actorVfxObject.IsVisible ? FontAwesomeIcon.Eye : FontAwesomeIcon.EyeSlash, Vector2.Zero, !actorVfxObject.IsVisible, 0u, actorVfxObject.IsVisible ? "隐藏" : "显示"))
            {
                actorVfxObject.IsVisible = !actorVfxObject.IsVisible;
            }
            ImBrio.AttachToolTip("隐藏/显示该角色特效。显示时会重新生成特效。");
            ImBrio.VerticalSeparator(24f);
            if (ImBrio.ToggelFontIconButton($"actorvfx_play_pause_{Capability.Entity.Id}", actorVfxObject.IsPaused ? FontAwesomeIcon.Play : FontAwesomeIcon.Pause, Vector2.Zero, actorVfxObject.IsPaused, 0u, actorVfxObject.IsPaused ? "继续（重新运行特效）" : "暂停"))
            {
                if (actorVfxObject.IsPaused)
                {
                    actorVfxObject.Resume();
                }
                else
                {
                    actorVfxObject.Pause();
                }
            }
            ImBrio.AttachToolTip("\n暂停：与 Brio 原本（静态特效）一致 —— 冻结特效实例并把速度归零。\n继续：让特效重新运行（与原本对静态特效的做法相同，会从头播放）。\n资源实例稍后就绪也会自动生效。");
            ImBrio.VerticalSeparator(24f);
            if (ImBrio.ToggelFontIconButton($"actorvfx_looping_{Capability.Entity.Id}", FontAwesomeIcon.Repeat, Vector2.Zero, actorVfxObject.IsLooping, 0u, actorVfxObject.IsLooping ? "循环：开" : "循环：关"))
            {
                actorVfxObject.IsLooping = !actorVfxObject.IsLooping;
            }
            ImBrio.AttachToolTip("\n循环：开启后特效播完会自动在同一个目标实体上重新生成（适合拍照取景）。\n关闭只是停止自动重生成，不会删除当前特效与列表条目。");
            ImGui.SameLine();
            string text = ActorVfxStatusText(actorVfxObject);
            ImGui.TextColored(ActorVfxStatusColor(actorVfxObject), text);
        }
        ImBrio.SeparatorText("变换");
        _transformableEditor.Draw($"light_transform_{Capability.Entity.Id}", Capability.BgObjectEntity, 0.1f);
        if (Capability.GameBgObject is BrioPropObject brioPropObject)
        {
            ImBrio.VerticalPadding(5f);
            ImBrio.SeparatorText("道具属性");
            ImBrio.VerticalPadding(5f);
            ImBrio.ButtonSelectorStrip("importTypeStrip", new Vector2(ImBrio.GetRemainingWidth(), 25f), ref _selector, new string[2] { "道具", "武器" });
            WeaponModelId equip = new WeaponModelId
            {
                Id = brioPropObject.ModelSetId,
                Type = brioPropObject.SecondaryId,
                Variant = brioPropObject.Variant,
                Stain0 = brioPropObject.PrimaryDye,
                Stain1 = brioPropObject.SecondaryDye
            };
            bool flag = false;
            string text2 = string.Empty;
            switch (_selector)
            {
            case 0:
            {
                bool item2 = DrawPropSlot(ref equip, ActorEquipSlot.Prop).didChange;
                flag = item2;
                text2 = GameDataProvider.Instance.ModelDatabase.GetModelById(equip, ActorEquipSlot.Prop)?.Name ?? string.Empty;
                break;
            }
            case 1:
            {
                bool item = DrawWeaponSlot(ref equip, ActorEquipSlot.MainHand | ActorEquipSlot.OffHand).didChange;
                flag = item;
                text2 = GameDataProvider.Instance.ModelDatabase.GetModelById(equip, ActorEquipSlot.MainHand | ActorEquipSlot.OffHand)?.Name ?? string.Empty;
                break;
            }
            }
            if (flag)
            {
                if (!string.IsNullOrEmpty(text2))
                {
                    brioPropObject.SetName(text2);
                }
                brioPropObject.WeaponInfo = new WeaponCreateInfo
                {
                    WeaponModelId = equip
                };
                brioPropObject.ModelSetId = equip.Id;
                brioPropObject.SecondaryId = equip.Type;
                brioPropObject.Variant = equip.Variant;
                brioPropObject.IsDirty = true;
            }
        }
        if (Capability.GameBgObject is BGOObject bgoObject)
        {
            ImBrio.VerticalPadding(5f);
            ImBrio.SeparatorText("世界物体属性");
            ImBrio.VerticalPadding(5f);
            DrawWorldObjectSelector(bgoObject);
        }
        if (Capability.GameBgObject is StaticVfxObject staticVfxObject2)
        {
            ImBrio.VerticalPadding(5f);
            ImBrio.SeparatorText("特效属性");
            ImBrio.VerticalPadding(5f);
            ImU8String label = new ImU8String(2, 0);
            label.AppendLiteral("更新");
            if (ImGui.Button(label, new Vector2(-1f, 24f * ImGuiHelpers.GlobalScale)))
            {
                staticVfxObject2.Resume();
            }
            DrawVFXSelector(staticVfxObject2);
            using (ImRaii.Disabled(!staticVfxObject2.IsLooping))
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled("刷新间隔：");
                ImBrio.CenterNextElementWithPadding(5f);
                int v = staticVfxObject2.VfxRefreshIntervalSeconds;
                if (ImGui.DragInt("###vfx_refresh_interval", ref v, 0.1f, 0, 60, "%d 秒"))
                {
                    staticVfxObject2.VfxRefreshIntervalSeconds = v;
                    staticVfxObject2.Expires = DateTime.Now.AddSeconds(staticVfxObject2.VfxRefreshIntervalSeconds);
                }
                if (!staticVfxObject2.IsLooping)
                {
                    ImBrio.AttachToolTip("必须启用循环后才能使用！\n");
                }
                ImBrio.AttachToolTip("VFX刷新间隔（秒）。");
            }
            float v2 = staticVfxObject2.Speed;
            if (ImBrio.SeparatorTextButton("速度", FontAwesomeIcon.Undo, "重置速度", v2 != 1f))
            {
                staticVfxObject2.SetSpeed(1f);
                staticVfxObject2.Resume();
            }
            ImGui.SetNextItemWidth(-1f);
            if (ImGui.SliderFloat("###vfx_speed", ref v2, 0f, 4f))
            {
                staticVfxObject2.SetSpeed(v2);
            }
            if (ImBrio.SeparatorTextButton("强度", FontAwesomeIcon.Undo, "重置强度", staticVfxObject2.Intensity != Vector3.One))
            {
                staticVfxObject2.SetIntensity(Vector3.One);
            }
            ImGui.SetNextItemWidth(-1f);
            Vector3 v3 = staticVfxObject2.Intensity;
            if (ImGui.SliderFloat3("###vfx_intensity", ref v3, 0f, 4f))
            {
                staticVfxObject2.SetIntensity(v3);
            }
        }
        if (Capability.GameBgObject is ActorVfxObject actorVfxObject2)
        {
            ImBrio.VerticalPadding(5f);
            ImBrio.SeparatorText(actorVfxObject2.FriendlyName + "属性（绑定实体）");
            ImBrio.VerticalPadding(5f);
            DrawActorVfxTargetCombo(actorVfxObject2);
            ImU8String text3 = new ImU8String(0, 1);
            text3.AppendFormatted(actorVfxObject2.FriendlyPath);
            ImGui.TextDisabled(text3);
            if (ImGui.IsItemHovered())
            {
                ImBrio.AttachToolTip(actorVfxObject2.Path);
            }
            ImGui.TextColored(ActorVfxStatusColor(actorVfxObject2), ActorVfxStatusText(actorVfxObject2));
            bool v4 = actorVfxObject2.IsLooping;
            if (ImGui.Checkbox("循环（播完自动在同一目标重新生成）###actorvfx_loop_check", ref v4))
            {
                actorVfxObject2.IsLooping = v4;
                if (v4)
                {
                    actorVfxObject2.Reload();
                }
            }
            ImBrio.AttachToolTip("关闭后不会删除当前特效/条目，只是不再自动重生成。");
            if (ImGui.Button("重新生成###actorvfx_reload_button", new Vector2(-1f, 24f * ImGuiHelpers.GlobalScale)))
            {
                actorVfxObject2.Reload();
            }
            ImBrio.AttachToolTip("立即重新生成当前特效（特效消失/卡住/暂停后无法恢复时使用）。");
            bool canControlInstance = actorVfxObject2.CanControlInstance;
            using (ImRaii.Disabled(!canControlInstance))
            {
                ImGui.TextDisabled(canControlInstance ? string.Empty : "（尚未定位到特效资源实例：速度/强度/颜色稍后会自动可用）");
                float v5 = actorVfxObject2.Speed;
                if (ImBrio.SeparatorTextButton("速度", FontAwesomeIcon.Undo, "重置速度", canControlInstance && v5 != 1f))
                {
                    actorVfxObject2.SetSpeed(1f);
                    actorVfxObject2.Resume();
                }
                ImGui.SetNextItemWidth(-1f);
                if (ImGui.SliderFloat("###actorvfx_speed", ref v5, 0f, 4f))
                {
                    actorVfxObject2.SetSpeed(v5);
                }
                if (ImBrio.SeparatorTextButton("强度", FontAwesomeIcon.Undo, "重置强度", canControlInstance && actorVfxObject2.Intensity != Vector3.One))
                {
                    actorVfxObject2.SetIntensity(Vector3.One);
                }
                ImGui.SetNextItemWidth(-1f);
                Vector3 v6 = actorVfxObject2.Intensity;
                if (ImGui.SliderFloat3("###actorvfx_intensity", ref v6, 0f, 4f))
                {
                    actorVfxObject2.SetIntensity(v6);
                }
                ImBrio.SeparatorText("颜色");
                ImBrio.CenterNextElementWithPadding(5f);
                Vector4 col = actorVfxObject2.Color;
                if (ImGui.ColorEdit4("###actorvfx_color", ref col, ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.Float))
                {
                    actorVfxObject2.Color = col;
                }
                ImBrio.AttachToolTip("颜色会每帧重新应用，并会随循环重生成一起保留。");
            }
        }
        if (Capability.GameBgObject is FurnitureObject furniture)
        {
            DrawFurnitureControls(furniture);
        }
    }

    private (bool didChange, string name) DrawPropSlot(ref WeaponModelId equip, ActorEquipSlot slot)
    {
        bool flag = false;
        string equipSlotFallback = slot.GetEquipSlotFallback();
        int data = equip.Id;
        int data2 = equip.Variant;
        int data3 = equip.Type;
        ModelDatabase.ModelInfo? modelById = GameDataProvider.Instance.ModelDatabase.GetModelById(equip, ActorEquipSlot.Prop);
        using (ImRaii.PushId("DrawPropSlot"))
        {
            ImU8String text = new ImU8String(0, 1);
            text.AppendFormatted(modelById?.Name ?? "未知");
            ImGui.Text(text);
            if (ImBrio.BorderedGameIcon("##icon", modelById?.Icon ?? 0, equipSlotFallback, null, ImGuiButtonFlags.MouseButtonLeft, IconSize))
            {
                _gearSelector.SetGearSelect(modelById, ActorEquipSlot.Prop);
                ImGui.OpenPopup("gear_popup");
            }
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##id", ref data, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Id = (ushort)data;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##type", ref data3, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Type = (ushort)data3;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##variant", ref data2, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Variant = (byte)data2;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("gear_popup");
                try
                {
                    if (popupDisposable.Success)
                    {
                        _gearSelector.Draw();
                        if (_gearSelector.SoftSelectionChanged && _gearSelector.SoftSelected != null)
                        {
                            equip.Value = _gearSelector.SoftSelected.ModelId;
                            flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                        }
                        if (_gearSelector.SelectionChanged)
                        {
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
                finally
                {
                    popupDisposable.Dispose();
                }
            }
        }
        return (didChange: flag, name: modelById?.Name ?? "未知");
    }

    private (bool didChange, string name) DrawWeaponSlot(ref WeaponModelId equip, ActorEquipSlot slot)
    {
        bool flag = false;
        string equipSlotFallback = slot.GetEquipSlotFallback();
        int data = equip.Id;
        int data2 = equip.Variant;
        int data3 = equip.Type;
        DyeUnion dyeUnion = new DyeId(equip.Stain0);
        DyeUnion dyeUnion2 = new DyeId(equip.Stain1);
        (byte, string, uint) tuple = dyeUnion.Match((Stain dye) => ((byte)dye.RowId, dye.Name.ToString(), ImBrio.ARGBToABGR(dye.Color)), (None none) => ((byte, string, uint))(0, "无", 0u));
        byte item = tuple.Item1;
        string item2 = tuple.Item2;
        uint item3 = tuple.Item3;
        (byte, string, uint) tuple2 = dyeUnion2.Match((Stain dye) => ((byte)dye.RowId, dye.Name.ToString(), ImBrio.ARGBToABGR(dye.Color)), (None none) => ((byte, string, uint))(0, "无", 0u));
        byte item4 = tuple2.Item1;
        string item5 = tuple2.Item2;
        uint item6 = tuple2.Item3;
        ModelDatabase.ModelInfo? modelById = GameDataProvider.Instance.ModelDatabase.GetModelById(equip, ActorEquipSlot.MainHand | ActorEquipSlot.OffHand);
        using (ImRaii.PushId(slot.ToString()))
        {
            ImU8String text = new ImU8String(0, 1);
            text.AppendFormatted(modelById?.Name ?? "未知");
            ImGui.Text(text);
            if (ImBrio.BorderedGameIcon("##icon", modelById?.Icon ?? 0, equipSlotFallback, null, ImGuiButtonFlags.MouseButtonLeft, IconSize))
            {
                _gearSelector.SetGearSelect(modelById, ActorEquipSlot.MainHand | ActorEquipSlot.OffHand);
                ImGui.OpenPopup("gear_popup");
            }
            ImGui.SameLine();
            using (ImRaii.Group())
            {
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##id", ref data, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Id = (ushort)data;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##type", ref data3, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Type = (ushort)data3;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(ImGui.CalcTextSize("XXXXX").X);
                if (ImGui.InputInt("##variant", ref data2, 0, 0, default, ImGuiInputTextFlags.EnterReturnsTrue))
                {
                    equip.Variant = (byte)data2;
                    flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                }
                if (ImBrio.DrawLabeledColor("dye0", item3, item.ToString(), $"{item2} ({item})"))
                {
                    _dye0Selector.Select(dyeUnion);
                    ImGui.OpenPopup("gear_dye_0_popup");
                }
                ImGui.SameLine();
                if (ImBrio.DrawLabeledColor("dye1", item6, item4.ToString(), $"{item5} ({item4})"))
                {
                    _dye1Selector.Select(dyeUnion2);
                    ImGui.OpenPopup("gear_dye_1_popup");
                }
                ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("gear_dye_0_popup");
                try
                {
                    if (popupDisposable.Success)
                    {
                        _dye0Selector.Draw();
                        if (_dye0Selector.SoftSelectionChanged && _dye0Selector.SoftSelected != null)
                        {
                            equip.Stain0 = (DyeId)_dye0Selector.SoftSelected;
                            flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                        }
                        if (_dye0Selector.SelectionChanged)
                        {
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
                finally
                {
                    popupDisposable.Dispose();
                }
                ImRaii.PopupDisposable popupDisposable2 = ImRaii.Popup("gear_dye_1_popup");
                try
                {
                    if (popupDisposable2.Success)
                    {
                        _dye1Selector.Draw();
                        if (_dye1Selector.SoftSelectionChanged && _dye1Selector.SoftSelected != null)
                        {
                            equip.Stain1 = (DyeId)_dye1Selector.SoftSelected;
                            flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                        }
                        if (_dye1Selector.SelectionChanged)
                        {
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
                finally
                {
                    popupDisposable2.Dispose();
                }
                ImRaii.PopupDisposable popupDisposable3 = ImRaii.Popup("gear_popup");
                try
                {
                    if (popupDisposable3.Success)
                    {
                        ImBrio.VerticalPadding(3f);
                        if (ImBrio.FontIconButton("erase_equipment_popup", FontAwesomeIcon.Eraser, "移除装备"))
                        {
                            switch (slot)
                            {
                            case ActorEquipSlot.MainHand:
                                equip = SpecialAppearances.EmperorsMainHand;
                                break;
                            case ActorEquipSlot.OffHand:
                                equip = SpecialAppearances.EmperorsOffHand;
                                break;
                            }
                            flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                            ImGui.CloseCurrentPopup();
                        }
                        ImBrio.VerticalPadding(3f);
                        _gearSelector.Draw();
                        if (_gearSelector.SoftSelectionChanged && _gearSelector.SoftSelected != null)
                        {
                            equip.Value = _gearSelector.SoftSelected.ModelId;
                            equip.Stain0 = item;
                            equip.Stain1 = item4;
                            flag = (byte)((flag ? 1u : 0u) | 1u) != 0;
                        }
                        if (_gearSelector.SelectionChanged)
                        {
                            ImGui.CloseCurrentPopup();
                        }
                    }
                }
                finally
                {
                    popupDisposable3.Dispose();
                }
            }
        }
        return (didChange: flag, name: modelById?.Name ?? "未知");
    }

    private void DrawWorldObjectSelector(BGOObject bgoObject)
    {
        PathData? pathMeta = bgoObject.PathMeta;
        string text = ((pathMeta != null) ? pathMeta.Name : bgoObject.FriendlyPath);
        if (ImBrio.BorderedGameIcon("##icon", 0u, "Images.UnknownIcon.png", null, ImGuiButtonFlags.MouseButtonLeft, IconSize))
        {
            GamePathInfo info = GameDataProvider.Instance.PathDatabase.Models.Paths.FirstOrDefault((GamePathInfo p) => p.Path == bgoObject.Path);
            _worldObjectSelector.Select(string.IsNullOrEmpty(info.Path) ? null : new GamePathEntry(info), shouldScroll: true, shouldUpdate: true, shouldClear: true);
            ImGui.OpenPopup("world_object_selector_popup");
        }
        if (ImGui.IsItemHovered())
        {
            ImBrio.AttachToolTip(bgoObject.Path);
        }
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImGui.AlignTextToFramePadding();
            ImGui.Text(text);
        }
        ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("world_object_selector_popup");
        try
        {
            if (popupDisposable.Success)
            {
                _worldObjectSelector.Draw();
                if (_worldObjectSelector.SoftSelectionChanged)
                {
                    GamePathEntry? softSelected = _worldObjectSelector.SoftSelected;
                    if (softSelected is not null && softSelected.Info.Path != bgoObject.Path)
                    {
                        bgoObject.Recreate(softSelected.Info.Path);
                        PathData? pathDataByPath = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(softSelected.Info.Path);
                        bgoObject.SetName((pathDataByPath != null) ? pathDataByPath.Name : softSelected.Info.DisplayName);
                    }
                }
                if (_worldObjectSelector.SelectionChanged)
                {
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        finally
        {
            popupDisposable.Dispose();
        }
        ImBrio.VerticalPadding(5f);
    }

    private unsafe void DrawVFXSelector(StaticVfxObject staticVfx)
    {
        PathData? pathMeta = staticVfx.PathMeta;
        string label = ((pathMeta != null) ? pathMeta.Name : staticVfx.FriendlyPath);
        if (ImBrio.BorderedGameIcon("##icon", 0u, "Images.UnknownIcon.png", null, ImGuiButtonFlags.MouseButtonLeft, IconSize))
        {
            GamePathInfo info = GameDataProvider.Instance.PathDatabase.Vfx.Paths.FirstOrDefault((GamePathInfo p) => p.Path == staticVfx.Path);
            _vfxSelector.Select(string.IsNullOrEmpty(info.Path) ? null : new GamePathEntry(info), shouldScroll: true, shouldUpdate: true, shouldClear: true);
            ImGui.OpenPopup("vfx_selector_popup");
        }
        if (ImGui.IsItemHovered())
        {
            ImBrio.AttachToolTip(staticVfx.Path);
        }
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImBrio.VerticalPadding(2f);
            if (!staticVfx.IsValid || staticVfx.VFX == null) return;
            Vector4 col = staticVfx.VFX->Color;
            if (ImBrio.SeparatorTextButton(label, FontAwesomeIcon.Undo, "重置颜色", col != Vector4.One))
            {
                staticVfx.VFX->Color = Vector4.One;
            }
            ImBrio.CenterNextElementWithPadding(5f);
            if (ImGui.ColorEdit4("###Color", ref col, ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.Float))
            {
                staticVfx.VFX->Color = col;
            }
        }
        ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("vfx_selector_popup");
        try
        {
            if (!popupDisposable.Success)
            {
                return;
            }
            _vfxSelector.Draw();
            if (_vfxSelector.SoftSelectionChanged)
            {
                GamePathEntry? softSelected = _vfxSelector.SoftSelected;
                if (softSelected is not null && softSelected.Info.Path != staticVfx.Path)
                {
                    staticVfx.Recreate(softSelected.Info.Path);
                    PathData? pathDataByPath = GameDataProvider.Instance.PathDatabase.GetPathDataByPath(softSelected.Info.Path);
                    staticVfx.SetName((pathDataByPath != null) ? pathDataByPath.Name : softSelected.Info.DisplayName);
                }
            }
            if (_vfxSelector.SelectionChanged)
            {
                ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            popupDisposable.Dispose();
        }
    }

    private static string ActorVfxStatusText(ActorVfxObject actorVfx)
    {
        if (actorVfx.IsHidden)
        {
            return "已隐藏（显示时会重新生成）";
        }
        if (actorVfx.IsPaused)
        {
            return "已暂停";
        }
        if (actorVfx.HasEnded)
        {
            if (!actorVfx.IsLooping)
            {
                return "已结束（循环已关闭，可点「重新生成」）";
            }
            return "已结束（自动重生成中…）";
        }
        if (actorVfx.IsRespawning)
        {
            return "正在重生成…";
        }
        return "运行中";
    }

    private static Vector4 ActorVfxStatusColor(ActorVfxObject actorVfx)
    {
        if (actorVfx.IsHidden)
        {
            return new Vector4(0.7f, 0.7f, 0.7f, 1f);
        }
        if (actorVfx.IsPaused || actorVfx.IsRespawning)
        {
            return new Vector4(0.6f, 0.8f, 1f, 1f);
        }
        if (actorVfx.HasEnded)
        {
            return new Vector4(1f, 0.7f, 0.3f, 1f);
        }
        return new Vector4(0.6f, 1f, 0.6f, 1f);
    }

    private void DrawActorVfxTargetCombo(ActorVfxObject actorVfx)
    {
        List<ActorEntity> list = Capability.Entity.EntityManager.TryGetAllActors().ToList();
        nint num = actorVfx.TargetObject?.Address ?? IntPtr.Zero;
        int num2 = -1;
        for (int i = 0; i < list.Count; i++)
        {
            IGameObject gameObject = list[i].GameObject;
            if (gameObject != null && gameObject.Address == num)
            {
                num2 = i;
                break;
            }
        }
        string text = ((num2 >= 0) ? list[num2].FriendlyName : actorVfx.TargetName);
        if (string.IsNullOrEmpty(text))
        {
            text = "（无目标）";
        }
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("目标实体：");
        ImGui.SetNextItemWidth(-1f);
        ImRaii.ComboDisposable comboDisposable = ImRaii.Combo("###actorvfx_target_combo", text);
        try
        {
            if (comboDisposable.Success)
            {
                for (int j = 0; j < list.Count; j++)
                {
                    string text2 = list[j].FriendlyName;
                    if (string.IsNullOrEmpty(text2))
                    {
                        text2 = $"实体 {j}";
                    }
                    ImU8String label = new ImU8String(15, 2);
                    label.AppendFormatted(text2);
                    label.AppendLiteral("##actor_target_");
                    label.AppendFormatted(j);
                    if (ImGui.Selectable(label, j == num2) && j != num2)
                    {
                        IGameObject gameObject2 = list[j].GameObject;
                        if (gameObject2 != null && gameObject2.Address != IntPtr.Zero)
                        {
                            actorVfx.Retarget(gameObject2, text2);
                        }
                    }
                }
                if (list.Count == 0)
                {
                    ImGui.TextDisabled("实体列表中没有演员实体。");
                }
            }
        }
        finally
        {
            comboDisposable.Dispose();
        }
        ImBrio.AttachToolTip("将特效改挂到实体列表中的任意演员实体上（会自动重新生成）。");
    }

    private static void DrawFurnitureControls(FurnitureObject furniture)
    {
        if (ImBrio.SeparatorTextButton("家具属性", FontAwesomeIcon.Undo, null, furniture.IsCustomColor || furniture.StainID != 0 || furniture.Transparency != 0f))
        {
            if (furniture.IsCustomColor || furniture.StainID != 0)
            {
                furniture.ClearColor();
            }
            if (furniture.Transparency != 0f)
            {
                furniture.SetTransparency(0f);
            }
        }
        ImBrio.VerticalPadding(5f);
        FurnitureDatabase.FurnitureInfo? byPath = GameDataProvider.Instance.FurnitureDatabase.GetByPath(furniture.Path);
        if (DrawFurnitureIcon("###furniture_tile", furniture, byPath?.IconId ?? 0, byPath?.Name ?? "未知", 64f))
        {
            _furnitureSelector.Select(byPath, shouldScroll: true, shouldUpdate: true, shouldClear: true);
            ImGui.OpenPopup("furniture_selector_popup");
        }
        if (string.IsNullOrEmpty(furniture.FriendlyName))
        {
            if (string.IsNullOrEmpty(byPath?.Name))
            {
                furniture.SetName("未知家具");
            }
            else
            {
                furniture.SetName(byPath.Name);
            }
        }
        ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("furniture_selector_popup");
        try
        {
            if (popupDisposable.Success)
            {
                _furnitureSelector.Draw();
                if (_furnitureSelector.SoftSelectionChanged)
                {
                    FurnitureDatabase.FurnitureInfo? softSelected = _furnitureSelector.SoftSelected;
                    if (softSelected is not null && softSelected.GetPath() != furniture.Path)
                    {
                        furniture.Recreate(softSelected.GetPath());
                        furniture.SetName(softSelected.Name);
                    }
                }
                if (_furnitureSelector.SelectionChanged)
                {
                    ImGui.CloseCurrentPopup();
                }
            }
        }
        finally
        {
            popupDisposable.Dispose();
        }
        bool v = furniture.IsCustomColor;
        if (ImGui.Checkbox("使用自定义颜色###furniture_use_custom_color", ref v))
        {
            if (v)
            {
                furniture.SetCustomColor(furniture.CustomColor);
            }
            else
            {
                furniture.ClearColor();
            }
        }
        if (furniture.IsCustomColor)
        {
            Vector4 col = furniture.CustomColor;
            if (ImGui.ColorEdit4("###furniture_custom_color", ref col, ImGuiColorEditFlags.NoAlpha | ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel))
            {
                furniture.SetCustomColor(col);
            }
            ImGui.SameLine();
            ImGui.Text("自定义颜色");
        }
        ImBrio.SeparatorText("透明度");
        ImBrio.CenterNextElementWithPadding(5f);
        float v2 = 1f - furniture.Transparency;
        if (ImGui.SliderFloat("###furniture_transparency", ref v2, 1f, 0f, "%.2f"))
        {
            furniture.SetTransparency(1f - v2);
        }
        ImBrio.AttachToolTip("透明度");
    }

    private static bool DrawFurnitureIcon(string key, FurnitureObject furniture, uint iconId, string name, float iconSize)
    {
        DyeUnion dyeUnion = new DyeId(furniture.StainID);
        (byte, string, uint) tuple = dyeUnion.Match((Stain dye) => ((byte)dye.RowId, dye.Name.ToString(), ImBrio.ARGBToABGR(dye.Color)), (None none) => ((byte, string, uint))(0, "无", 0u));
        byte item = tuple.Item1;
        string item2 = tuple.Item2;
        uint item3 = tuple.Item3;
        bool result = ImBrio.BorderedGameIcon(key, iconId, "Images.UnknownIcon.png", null, ImGuiButtonFlags.MouseButtonLeft, new Vector2(iconSize));
        if (ImGui.IsItemHovered())
        {
            ImBrio.AttachToolTip(name + "--SEP--" + furniture.Path);
        }
        ImGui.SameLine();
        using (ImRaii.Group())
        {
            ImGui.Text(name);
            if (ImBrio.DrawLabeledColor("dye0", item3, item.ToString(), $"{item2} ({item})"))
            {
                _dye0Selector.Select(dyeUnion);
                ImGui.OpenPopup("gear_dye_0_popup");
            }
            ImRaii.PopupDisposable popupDisposable = ImRaii.Popup("gear_dye_0_popup");
            try
            {
                if (popupDisposable.Success)
                {
                    _dye0Selector.Draw();
                    if (_dye0Selector.SoftSelectionChanged && _dye0Selector.SoftSelected != null)
                    {
                        furniture.SetStain((DyeId)_dye0Selector.SoftSelected);
                    }
                    if (_dye0Selector.SelectionChanged)
                    {
                        ImGui.CloseCurrentPopup();
                    }
                }
            }
            finally
            {
                popupDisposable.Dispose();
            }
            return result;
        }
    }
}
