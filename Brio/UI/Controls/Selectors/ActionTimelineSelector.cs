using Brio.Config;
using Brio.Entities.Actor;
using Brio.Resources;
using Brio.Resources.Sheets;
using Brio.Resources.Extra;
using Brio.Services;
using Brio.UI.Controls.Core;
using Brio.UI.Controls.Stateless;
using Brio.UI.Theming;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Lumina.Excel.Sheets;
using System;
using System.Numerics;
using System.Collections.Generic;
using System.Linq;
using static Brio.Game.Actor.ActionTimelineService;
using ActionSheet = Lumina.Excel.Sheets.Action;

namespace Brio.UI.Controls.Selectors;

public class ActionTimelineSelector(string id) : Selector<ActionTimelineSelectorEntry>(id)
{
    private readonly SkillPlaybackPanel _performance = new();
    internal ActorEntity? CurrentActor { get; set; }
    internal bool PickingSkill => !ExpressionsOnly && !_showFavorites && _showActions && _performance.Expanded;
    protected override ImGuiSelectableFlags EntryFlags => PickingSkill ? ImGuiSelectableFlags.DontClosePopups : base.EntryFlags;
    protected override Vector2 MinimumListSize => PickingSkill ? new(360, 150) : new(300, 300);

    protected override float EntrySize => _twoColumnLayout
        ? ImGui.GetTextLineHeight() * 2.2f
        : ImGui.GetTextLineHeight() * 3.2f;

    protected virtual Vector2 IconSize => _twoColumnLayout
        ? new(ImGui.GetTextLineHeight() * 2f)
        : new(ImGui.GetTextLineHeight() * 3f);

    protected override SelectorFlags Flags { get; } = SelectorFlags.AllowSearch | SelectorFlags.ShowOptions | SelectorFlags.AdaptiveSizing;

    protected override int Columns => _twoColumnLayout ? 2 : 1;

    protected override float EntryButtonWidth
    {
        get
        {
            if(_showFavorites || _showEmotes || ExpressionsOnly)
                return ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;

            return 0f;
        }
    }

    protected override float SearchRightReservedWidth
        => (25f * ImGuiHelpers.GlobalScale + ImGui.GetStyle().ItemSpacing.X) * 2f;

    private bool _showRaw = true;
    private int _skillFilter;
    private const int MountSkills = 3;
    private readonly Dictionary<int, List<ActionTimelineSelectorEntry>> _skills = [];
    private bool _showEmotes = true;
    private bool _showActions = false;
    private bool _showFavorites = true;

    private bool _twoColumnLayout
    {
        get => ConfigurationService.Instance.TwoColumnLayout;
        set => ConfigurationService.Instance.TwoColumnLayout = value;
    }

    private bool _hideStartAnimations
    {
        get => ConfigurationService.Instance.HideStartAnimations;
        set => ConfigurationService.Instance.HideStartAnimations = value;
    }
    private bool _hoveringFavoriteButton = false;
    private bool _showBlendable = true;

    private bool _filterByDrawsWeapon = false;
    private bool _drawsWeaponValue = false;

    private bool _filterByEmoteCategory = false;
    private int _emoteCategoryValue = 0;

    private bool _showNonBlendInBlendMode = false;

    private bool _isPinned = false;
    private bool _isWindowOpen = false;

    public bool IsPinned => _isPinned;

    //TODO(KEN) at some point make all of them use `field`

    public bool AllowBlending
    {
        get => _showBlendable;
        set
        {
            _showBlendable = value;
            UpdateList();
        }
    }

    public bool ExpressionsOnly
    {
        get => field;
        set
        {
            field = value;
            UpdateList();
        }
    }

    public void TogglePin()
    {
        _isPinned = !_isPinned;
        if(_isPinned)
        {
            _isWindowOpen = true;
        }
    }

    public void DrawAsWindow()
    {
        if(!_isPinned)
            return;

        ImGui.SetNextWindowSize(new Vector2(420, 640), ImGuiCond.FirstUseEver);

        if(ImGui.Begin($"动画搜索选择器 ###{_id}_window2", ref _isWindowOpen, ImGuiWindowFlags.NoCollapse))
        {
            if(!_isWindowOpen)
            {
                _isPinned = false;
                ImGui.End();
                return;
            }

            ImBrio.BlurWindow(ImGuiWindowFlags.None);

            DrawPinButton();

            // Use available window space instead of adaptive sizing
            _useAvailableSpace = true;
            base.Draw();
            _useAvailableSpace = false;
        }
        ImGui.End();
    }

    private void DrawPinButton()
    {
        var pinIcon = _isPinned ? FontAwesomeIcon.Thumbtack : FontAwesomeIcon.Thumbtack;
        var pinColor = _isPinned ? UIConstants.GizmoRed : ThemeManager.CurrentTheme.Text.Text;

        var tooltip = _isPinned ? "取消固定 (关闭窗口)" : "固定以保持打开";

        if(ImBrio.FontIconButton($"pin_toggle_{_id}", pinIcon, tooltip, true, true, pinColor))
        {
            TogglePin();
        }

        ImGui.SameLine();
    }

    public new void Draw()
    {
        if(_isPinned)
        {
            ImGui.TextDisabled("(选择器固定为单独窗口)");
            return;
        }

        DrawPinButton();

        base.Draw();
    }

    protected override void PopulateList()
    {
        var game = GameDataProvider.Instance;
        var mounts = ActionTimelineLookup.MountsByModel(game.FilteredMounts, game.GetExcelSheet<ModelChara>());
        foreach(var timeline in game.ActionTimelines)
        {
            var key = timeline.Key.ToString();
            if(timeline.RowId is 0 or > ushort.MaxValue || string.IsNullOrWhiteSpace(key))
                continue;

            AddItem(new ActionTimelineSelectorEntry(
                ActionTimelineLookup.Describe(key, mounts),
                (ushort)timeline.RowId, timeline.RowId, key,
                ActionTimelineSelectorEntry.OriginalType.Raw,
                ActionTimelineSelectorEntry.AnimationPurpose.Unknown,
                (ActionTimelineSlots)timeline.Slot, 0, false, 0));
        }

        foreach(var emote in GameDataProvider.Instance.GetExcelSheet<Emote>())
        {
            BrioActionTimeline timeline;
            bool drawsWeapon = emote.DrawsWeapon;
            byte emoteCategory = (byte)emote.EmoteCategory.RowId;

            // Loop
            if(emote.ActionTimeline[0].RowId != 0 && GameDataProvider.Instance.ActionTimelines.TryGetRow(emote.ActionTimeline[0].RowId, out timeline))
            {
                AddItem(new ActionTimelineSelectorEntry(
                    emote.Name.ToString(),
                    (ushort)timeline.RowId,
                    emote.RowId,
                    timeline.Key.ToString(),
                    ActionTimelineSelectorEntry.OriginalType.Emote,
                    ActionTimelineSelectorEntry.AnimationPurpose.Standard,
                    (ActionTimelineSlots)timeline.Slot,
                    emote.Icon,
                    drawsWeapon,
                    emoteCategory));
            }

            // Intro
            if(emote.ActionTimeline[1].RowId != 0 && GameDataProvider.Instance.ActionTimelines.TryGetRow(emote.ActionTimeline[1].RowId, out timeline))
            {
                AddItem(new ActionTimelineSelectorEntry(
                    emote.Name.ToString(),
                    (ushort)timeline.RowId,
                    emote.RowId,
                    timeline.Key.ToString(),
                    ActionTimelineSelectorEntry.OriginalType.Emote,
                    ActionTimelineSelectorEntry.AnimationPurpose.Intro,
                    (ActionTimelineSlots)timeline.Slot,
                    emote.Icon,
                    drawsWeapon,
                    emoteCategory));
            }

            // Ground
            if(emote.ActionTimeline[2].RowId != 0 && GameDataProvider.Instance.ActionTimelines.TryGetRow(emote.ActionTimeline[2].RowId, out timeline))
            {
                AddItem(new ActionTimelineSelectorEntry(
                    emote.Name.ToString(),
                    (ushort)timeline.RowId,
                    emote.RowId,
                    timeline.Key.ToString(),
                    ActionTimelineSelectorEntry.OriginalType.Emote,
                    ActionTimelineSelectorEntry.AnimationPurpose.Ground,
                    (ActionTimelineSlots)timeline.Slot,
                    emote.Icon,
                    drawsWeapon,
                    emoteCategory));
            }

            // Chair
            if(emote.ActionTimeline[3].RowId != 0 && GameDataProvider.Instance.ActionTimelines.TryGetRow(emote.ActionTimeline[3].RowId, out timeline))
            {
                AddItem(new ActionTimelineSelectorEntry(
                    emote.Name.ToString(),
                    (ushort)timeline.RowId,
                    emote.RowId,
                    timeline.Key.ToString(),
                    ActionTimelineSelectorEntry.OriginalType.Emote,
                    ActionTimelineSelectorEntry.AnimationPurpose.Chair,
                    (ActionTimelineSlots)timeline.Slot,
                    emote.Icon,
                    drawsWeapon,
                    emoteCategory));
            }

            // Upper Body
            if(emote.ActionTimeline[4].RowId != 0 && GameDataProvider.Instance.ActionTimelines.TryGetRow(emote.ActionTimeline[4].RowId, out timeline))
            {
                AddItem(new ActionTimelineSelectorEntry(
                    emote.Name.ToString(),
                    (ushort)timeline.RowId,
                    emote.RowId,
                    timeline.Key.ToString(),
                    ActionTimelineSelectorEntry.OriginalType.Emote,
                    ActionTimelineSelectorEntry.AnimationPurpose.Blend,
                    (ActionTimelineSlots)timeline.Slot,
                    emote.Icon,
                    drawsWeapon,
                    emoteCategory));
            }
        }
    }

    protected override IEnumerable<ActionTimelineSelectorEntry> GetSourceItems()
    {
        // Don't materialize tens of thousands of skill rows for the expression
        // picker or when browsing emotes. Each stage is built once on demand.
        var items = base.GetSourceItems();
        if(ExpressionsOnly || _showFavorites || !_showActions) return items;

        var filter = _skillFilter;
        if(!_skills.TryGetValue(filter, out var skills))
        {
            skills = BuildSkills(filter);
            _skills[filter] = skills;
        }
        return items.Concat(skills);
    }

    private static List<ActionTimelineSelectorEntry> BuildSkills(int filter)
    {
        var game = GameDataProvider.Instance;
        List<ActionTimelineSelectorEntry> results = [];
        var mounts = ActionTimelineLookup.MountsByAction(game.FilteredMounts, game.GetExcelSheet<MountAction>());
        var casts = game.GetExcelSheet<ActionCastTimeline>();
        foreach(var action in game.GetExcelSheet<ActionSheet>())
        {
            mounts.TryGetValue(action.RowId, out var mountNames);
            if(filter == MountSkills && mountNames == null) continue;
            foreach(var (id, phase) in ActionTimelineLookup.Stages(action, casts))
            {
                if(filter != MountSkills && filter != (int)phase) continue;
                if(id > ushort.MaxValue || !game.ActionTimelines.TryGetRow(id, out var timeline))
                    continue;
                var key = timeline.Key.ToString();
                if(string.IsNullOrWhiteSpace(key)) continue;
                var purpose = phase switch
                {
                    ActionTimelineLookup.Stage.Cast => ActionTimelineSelectorEntry.AnimationPurpose.Cast,
                    ActionTimelineLookup.Stage.Hit => ActionTimelineSelectorEntry.AnimationPurpose.Hit,
                    _ => ActionTimelineSelectorEntry.AnimationPurpose.Action
                };
                var name = action.Name.ToString();
                var label = string.IsNullOrWhiteSpace(name) ? key : name;
                if(phase == ActionTimelineLookup.Stage.Cast) label = $"[起手] {label}";
                if(phase == ActionTimelineLookup.Stage.Hit) label = $"[命中] {label}";
                if(mountNames != null) label = $"{label} · {mountNames}";
                results.Add(new ActionTimelineSelectorEntry(
                    label, (ushort)id, action.RowId, key,
                    ActionTimelineSelectorEntry.OriginalType.Action, purpose,
                    (ActionTimelineSlots)timeline.Slot, action.Icon, false, 0));
            }
        }
        return results;
    }

    protected override void DrawItem(ActionTimelineSelectorEntry item, bool isSoftSelected)
    {
        bool isFavorite = IsFavorite(item);
        _hoveringFavoriteButton = false;

        var cursor = ImGui.GetCursorPos();
        string label = _twoColumnLayout ? FormatCompactLabel(item) : FormatListLabel(item);

        ImBrio.BorderedGameIcon("icon", item.Icon, "Images.ActionTimeline.png", label, flags: ImGuiButtonFlags.None, size: IconSize);

        if(item.TimelineType != ActionTimelineSelectorEntry.OriginalType.Emote)
            return;

        float starSize = ImGui.GetFrameHeight();
        float starX = cursor.X + CurrentSelectableSize.X + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetCursorPos(new Vector2(starX, cursor.Y + (EntrySize - starSize) * 0.5f));
        if(ImBrio.FavoriteStar(item.UniqueId, isFavorite, new Vector2(starSize)))
            ToggleFavorite(item);

        _hoveringFavoriteButton = ImGui.IsItemHovered();
    }

    protected override void DrawTooltip(ActionTimelineSelectorEntry item)
    {
        if(_hoveringFavoriteButton)
            return;

        var tooltip = _twoColumnLayout
            ? $"{item.Name}\n{item.SecondaryId} {item.TimelineType} {item.Slot} {item.Purpose}\n{item.TimelineId} {item.Key}"
            : $"{item.Name}\n{item.TimelineId} - {item.Key}";

        ImGui.SetTooltip(tooltip);
    }

    protected override void DrawOptions()
    {
        DrawFavoritesTabStrip();

        if(ExpressionsOnly)
            return;

        ImBrio.VerticalPadding(4);

        if(!_showFavorites && _showActions)
        {
            if(_performance.Draw(CurrentActor, SoftSelected)) UpdateList();
            if(ImBrio.ButtonSelectorStrip("skill_phase", Vector2.Zero, ref _skillFilter, ["主动作", "起手", "命中", "坐骑"]))
                UpdateList();
            ImBrio.VerticalPadding(4);
            if(PickingSkill) return;
        }

        if(_showBlendable)
        {
            if(ImGui.Checkbox("显示非混合动画", ref _showNonBlendInBlendMode))
                UpdateList();

            ImBrio.VerticalPadding(2);
        }

        if(!_showBlendable)
        {
            ImGui.Text("拔刀状态");
            ImBrio.VerticalPadding(1);

            int drawsWeaponSelection = !_filterByDrawsWeapon ? 0 : (_drawsWeaponValue ? 2 : 1);

            if(ImBrio.ButtonSelectorStrip("draws_weapon_filter", Vector2.Zero, ref drawsWeaponSelection, ["全部", "收起", "拔出"]))
            {
                switch(drawsWeaponSelection)
                {
                    case 0:
                        _filterByDrawsWeapon = false;
                        _drawsWeaponValue = false;
                        break;
                    case 1:
                        _filterByDrawsWeapon = true;
                        _drawsWeaponValue = false;
                        break;
                    case 2:
                        _filterByDrawsWeapon = true;
                        _drawsWeaponValue = true;
                        break;
                }

                UpdateList();
            }

            ImBrio.VerticalPadding(4);
        }

        ImGui.Text("情感动作分类");
        ImBrio.VerticalPadding(1);

        int emoteCategorySelection = _emoteCategoryValue;

        if(ImBrio.ButtonSelectorStrip("emote_category_filter", Vector2.Zero, ref emoteCategorySelection, ["全部", "通常", "特别", "表情"]))
        {
            _emoteCategoryValue = emoteCategorySelection;
            _filterByEmoteCategory = _emoteCategoryValue != 0;
            UpdateList();
        }

        ImBrio.VerticalPadding(3);
    }

    private void DrawFavoritesTabStrip()
    {
        if(ExpressionsOnly)
        {
            bool[] tabs = [_showFavorites, !_showFavorites];
            if(ImBrio.ToggleSelecterStrip("actiontimeline_favorites_selector", Vector2.Zero, ref tabs, ["收藏", "表情"]))
            {
                if(tabs[1] && _showFavorites)
                    _showFavorites = false;
                else
                    _showFavorites = tabs[0];

                UpdateList();
            }

            return;
        }

        bool[] typeTabs = [_showFavorites, !_showFavorites && _showEmotes, !_showFavorites && _showActions, !_showFavorites && _showRaw];
        if(ImBrio.ToggleSelecterStrip("actiontimeline_filters_selector", Vector2.Zero, ref typeTabs, ["收藏", "情感动作", "技能", "时间线"]))
        {
            if(typeTabs[0] && !_showFavorites)
            {
                _showFavorites = true;
            }
            else
            {
                _showFavorites = false;
                _showEmotes = typeTabs[1];
                _showActions = typeTabs[2];
                _showRaw = typeTabs[3];

                if(!_showEmotes && !_showActions && !_showRaw)
                    _showEmotes = true;
            }

            UpdateList();
        }
    }

    protected override int Compare(ActionTimelineSelectorEntry itemA, ActionTimelineSelectorEntry itemB)
    {
        // Emotes first
        if(itemA.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote && itemB.TimelineType != ActionTimelineSelectorEntry.OriginalType.Emote)
            return -1;

        if(itemA.TimelineType != ActionTimelineSelectorEntry.OriginalType.Emote && itemB.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote)
            return 1;

        // Then Actions
        if(itemA.TimelineType == ActionTimelineSelectorEntry.OriginalType.Action && itemB.TimelineType != ActionTimelineSelectorEntry.OriginalType.Action)
            return -1;

        if(itemA.TimelineType != ActionTimelineSelectorEntry.OriginalType.Action && itemB.TimelineType == ActionTimelineSelectorEntry.OriginalType.Action)
            return 1;

        // Blank to last
        if(string.IsNullOrEmpty(itemA.Name) && !string.IsNullOrEmpty(itemB.Name))
            return 1;

        if(!string.IsNullOrEmpty(itemA.Name) && string.IsNullOrEmpty(itemB.Name))
            return -1;

        // Alphabetical
        var comp = string.Compare(itemA.Name, itemB.Name, StringComparison.InvariantCultureIgnoreCase);
        if(comp != 0)
            return comp;

        // Base Actions first
        if(itemA.Slot == ActionTimelineSlots.Base && itemB.Slot != ActionTimelineSlots.Base)
            return -1;

        if(itemA.Slot != ActionTimelineSlots.Base && itemB.Slot == ActionTimelineSlots.Base)
            return 1;

        return 0;
    }

    protected override bool Filter(ActionTimelineSelectorEntry item, string search)
    {
        if(_hideStartAnimations && IsStartKey(item.Key))
            return false;

        if(ExpressionsOnly)
        {
            if(item.TimelineType != ActionTimelineSelectorEntry.OriginalType.Emote || item.EmoteCategory != 3 || item.Purpose != ActionTimelineSelectorEntry.AnimationPurpose.Blend)
                return false;

            if(_showFavorites && !IsFavorite(item))
                return false;

            return Matches(item, search);
        }

        if(_showFavorites)
        {
            if(!IsFavorite(item))
                return false;
        }
        else if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote && !_showEmotes)
            return false;

        if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Action && !_showActions)
            return false;

        if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Raw && !_showRaw)
            return false;

        if(PickingSkill && item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Action)
            return Matches(item, search);

        if(item.Slot != ActionTimelineSlots.Base && !_showBlendable)
            return false;

        // When in blend mode, filter out non-blend animations unless option is enabled
        if(_showBlendable && !_showNonBlendInBlendMode)
        {
            if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote)
            {
                if(item.Purpose != ActionTimelineSelectorEntry.AnimationPurpose.Blend)
                    return false;
            }
        }

        if(_filterByDrawsWeapon)
        {
            if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote)
            {
                if(item.DrawsWeapon != _drawsWeaponValue)
                    return false;
            }
        }

        if(_filterByEmoteCategory)
        {
            if(item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote)
            {
                if(item.EmoteCategory != _emoteCategoryValue)
                    return false;
            }
        }

        return Matches(item, search);
    }

    private static bool Matches(ActionTimelineSelectorEntry item, string search)
        => string.IsNullOrEmpty(search) || item.SearchText.Contains(search, StringComparison.OrdinalIgnoreCase);

    private static bool IsFavorite(ActionTimelineSelectorEntry item)
        => item.TimelineType == ActionTimelineSelectorEntry.OriginalType.Emote
            && ConfigurationService.Instance.EmoteFavorites.Contains(item.UniqueId);

    private void ToggleFavorite(ActionTimelineSelectorEntry item)
    {
        if(item.TimelineType != ActionTimelineSelectorEntry.OriginalType.Emote)
            return;

        var favorites = ConfigurationService.Instance.EmoteFavorites;
        if(!favorites.Add(item.UniqueId))
            favorites.Remove(item.UniqueId);

        ConfigurationService.Instance.SaveEmoteFavorites();
        UpdateList();
    }

    protected override void DrawSearchRight()
    {
        uint filterColor = _hideStartAnimations
            ? ThemeManager.CurrentTheme.Text.Text
            : ThemeManager.CurrentTheme.Text.TextDisabled;
        string filterTip = _hideStartAnimations ? "正在隐藏起始动作，点击显示" : "隐藏 _start 起始动作";
        if(ImBrio.FontIconButton("hide_start", FontAwesomeIcon.Filter, filterTip, true, true, filterColor))
        {
            _hideStartAnimations = !_hideStartAnimations;
            ConfigurationService.Instance.SaveEmoteFavorites();
            UpdateList();
        }

        ImGui.SameLine();

        var tooltip = _twoColumnLayout
            ? "当前为两列模式，点击切换为单列模式"
            : "当前为单列模式，点击切换为两列模式";
        uint color = _twoColumnLayout
            ? ThemeManager.CurrentTheme.Text.Text
            : ThemeManager.CurrentTheme.Text.TextDisabled;

        if(ImBrio.FontIconButton("column_layout", (FontAwesomeIcon)0xF0DB, tooltip, true, true, color))
        {
            _twoColumnLayout = !_twoColumnLayout;
            ConfigurationService.Instance.SaveEmoteFavorites();
        }
    }

    private static bool IsStartKey(string key)
    {
        var file = GetKeyFileName(key);
        int dot = file.LastIndexOf('.');
        var stem = dot > 0 ? file[..dot] : file;
        return stem.EndsWith("_start", StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatListLabel(ActionTimelineSelectorEntry item)
        => $"{item.Name}\n{item.SecondaryId} {item.TimelineType} {item.Slot} {item.Purpose}\n{item.TimelineId} {item.Key}";

    private string FormatCompactLabel(ActionTimelineSelectorEntry item)
    {
        float textWidth = CurrentSelectableSize.X - IconSize.X - ImGui.GetStyle().ItemSpacing.X;
        string name = TruncateName(item.Name, textWidth);
        string keyName = TruncateName($"{item.TimelineId} {GetKeyFileName(item.Key)}", textWidth);
        return string.IsNullOrEmpty(keyName) ? name : $"{name}\n{keyName}";
    }

    private static string GetKeyFileName(string key)
    {
        if(string.IsNullOrEmpty(key))
            return string.Empty;

        int slash = key.LastIndexOf('/');
        return slash >= 0 && slash < key.Length - 1 ? key[(slash + 1)..] : key;
    }

    private static string TruncateName(string name, float maxWidth)
    {
        if(maxWidth <= 0 || ImGui.CalcTextSize(name).X <= maxWidth)
            return name;

        const string ellipsis = "…";
        while(name.Length > 0 && ImGui.CalcTextSize(name + ellipsis).X > maxWidth)
            name = name[..^1];

        return name.Length == 0 ? ellipsis : name + ellipsis;
    }
}

public record class ActionTimelineSelectorEntry(
    string Name,
    ushort TimelineId,
    uint SecondaryId,
    string Key,
    ActionTimelineSelectorEntry.OriginalType TimelineType,
    ActionTimelineSelectorEntry.AnimationPurpose Purpose,
    ActionTimelineSlots Slot,
    uint Icon,
    bool DrawsWeapon,
    byte EmoteCategory)
{
    public string SearchText { get; } = $"{Name} {TimelineId} {TimelineType} {Slot} {Purpose} {Key} {SecondaryId}";
    public string UniqueId => $"{TimelineType}-{SecondaryId}-{Purpose}-{TimelineId}";

    public enum AnimationPurpose
    {
        Unknown,
        Action,
        Standard,
        Intro,
        Ground,
        Chair,
        Blend,
        Cast,
        Hit,
    }

    public enum OriginalType
    {
        Raw,
        Emote,
        Action,
    }
}
