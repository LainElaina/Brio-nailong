using Brio.Entities.Actor;
using Brio.Game.WorldObjects.Objects;
using Brio.Config;
using Brio.Game.Core;
using Brio.Game.GPose;
using Brio.Game.WorldObjects;
using Brio.Resources;
using Brio.Resources.Extra;
using Brio.Services;
using Brio.UI.Controls.Stateless;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace Brio.UI.Windows;

public class CatalogWindow : Window, IDisposable
{
    private const string AccessStore = "catalog";

    private readonly GPoseService _gPoseService;
    private readonly WorldObjectService _worldObjectService;
    private readonly ConfigurationService _configurationService;
    private readonly QuickAccessService _quickAccess;

    private readonly ModelPreviewService _previews;
    private readonly ITextureProvider _textures;
    private FViewerPreview? _viewer;
    private bool _showViewer, _lockEffect, _pauseEffect, _mannequins = true;
    private float _angle = -15, _radius = 7, _distance = 3;
    private string? _hoveredEffect, _candidate;
    private long _hoverStart;
    private bool PreviewEnabled(ObjectPathKind kind) => kind switch
    {
        ObjectPathKind.Model => _configurationService.Configuration.Interface.OnlineModelPreviews,
        ObjectPathKind.SharedGroup => _configurationService.Configuration.Interface.OnlineGroupPreviews,
        ObjectPathKind.VFX => _configurationService.Configuration.Interface.OnlineVfxPreviews,
        _ => false
    };
    private string _spawnPath = string.Empty;
    private int categorySelection = 0;

    private bool _pathsLoaded = false;
    private bool _pathsLoading = false;
    private string _pathsError = string.Empty;

    private readonly record struct ListRowRef(int Index, string? Header);
    private readonly record struct FurnitureGridRow(string? Header, int Start, int Count);

    private List<FurnitureDatabase.FurnitureInfo> _allFurnishings = [];
    private List<FurnitureDatabase.FurnitureInfo> _filteredFurnishings = [];
    private List<ListRowRef> _furnitureRows = [];
    private List<FurnitureGridRow> _furnitureGridRows = [];
    private int _furnitureGridCols = -1;
    private bool _isLoading = false;
    private bool _loaded = false;
    private string _furnituresearch = string.Empty;
    private HashSet<string> _furnitureSelectedCategories = [];
    private List<string> _FurnitureCategoryOptions = [];
    private CatalogDisplayMode _furnitureDisplayMode = CatalogDisplayMode.Compact;

    private List<GamePathInfo> _filteredGroups = [];
    private List<ListRowRef> _groupRows = [];
    private string _groupSearch = string.Empty;
    private CatalogDisplayMode _groupDisplayMode = CatalogDisplayMode.Compact;

    private List<GamePathInfo> _allModels = [];
    private List<GamePathInfo> _filteredModels = [];
    private List<ListRowRef> _modelRows = [];
    private string _modelSearch = string.Empty;
    private HashSet<string> _selectedModelExpansions = [];
    private HashSet<string> _selectedModelSubtypes = [];
    private HashSet<string> _selectedModelAssets = [];
    private List<string> _modelExpansionOptions = [];
    private List<string> _modelSubtypeOptions = [];
    private List<string> _modelAssetOptions = [];
    private CatalogDisplayMode _modelDisplayMode = CatalogDisplayMode.Compact;

    private List<GamePathInfo> _allVfx = [];
    private List<GamePathInfo> _dualBoundVfx = [];
    private bool _onlyDualBoundVfx;
    private List<GamePathInfo> VfxSource => _onlyDualBoundVfx ? _dualBoundVfx : _allVfx;
    private List<GamePathInfo> _filteredVfx = [];
    private List<ListRowRef> _vfxRows = [];
    private string _vfxSearch = string.Empty;
    private HashSet<string> _selectedVfxExpansions = [];
    private HashSet<string> _selectedVfxAssets = [];
    private List<string> _vfxExpansionOptions = [];
    private List<string> _vfxAssetOptions = [];
    private CatalogDisplayMode _vfxDisplayMode = CatalogDisplayMode.Compact;

    private readonly PathMetadataService _pathMetadata;
    private readonly IClientState _clientState;

    private PathTarget _metaTarget = PathTarget.User;
    private ObjectPathKind _metaKind = ObjectPathKind.Model;
    private string _metaSelectedPath = string.Empty;
    private GamePathInfo? _metaSelectedInfo;
    private PathData? _metaEditing;
    private string _metaSubtypeInput = string.Empty;
    private string _metaAssetInput = string.Empty;
    private string _metaTagInput = string.Empty;
    private string _metaTerritoryInput = string.Empty;
    private string _metaLastExport = string.Empty;
    private IWorldObject? _metaPreview;

    public CatalogWindow(GPoseService gPoseService, WorldObjectService worldObjectService, ConfigurationService configurationService, QuickAccessService quickAccess, PathMetadataService pathMetadata, IClientState clientState, ITextureProvider textures) : base($"{Brio.Name} - 目录###brio_furniture_catalog_window")
    {
        Namespace = "brio_furniture_catalog_namespace";

        _gPoseService = gPoseService;
        _worldObjectService = worldObjectService;
        _configurationService = configurationService;
        _quickAccess = quickAccess;
        _pathMetadata = pathMetadata;
        _clientState = clientState;
        _previews = new(textures);
        _textures = textures;

        this.AllowBackgroundBlur = false;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500, 250),
            MaximumSize = new Vector2(910, 910),
        };

        _gPoseService.OnGPoseStateChange += OnGPoseStateChange;
    }

    public override void Draw()
    {
        _previews.Update();
        _hoveredEffect = null;
        ImBrio.BlurWindow();

        float iconSize = 48 * ImGuiHelpers.GlobalScale;

        var favClicked = ImBrio.DrawRecentsStrip("收藏", _quickAccess.GetFavorites(AccessStore), iconSize);
        if(favClicked is not null)
            SpawnEntry(favClicked);

        var recentClicked = ImBrio.DrawRecentsStrip("最近生成", _quickAccess.GetRecents(AccessStore), iconSize);
        if(recentClicked is not null)
            SpawnEntry(recentClicked);

        List<string> items = ["家具", "世界物体", "特效", "按路径生成", "场景组"];
        if(ConfigurationService.Instance.IsDebug)
            items.Add("元数据");

        if(ImBrio.ButtonSelectorStrip("emote_category_filter", Vector2.Zero, ref categorySelection, [.. items]))
        {

        }

        switch(categorySelection)
        {
            case 0:
                {
                    if(!_loaded && !_isLoading)
                        LoadFurnitureAsync();

                    DrawFurnitureFilters();

                    if(_isLoading)
                        ImGui.TextUnformatted("正在加载家具数据...");
                    if(_furnitureDisplayMode == CatalogDisplayMode.Grid)
                        DrawFurnitureGrid();
                    else
                        DrawFurnitureList();
                }
                break;
            case 1:
                {
                    loadPaths();

                    if(_pathsLoaded)
                    {
                        DrawModelFilters();

                        if(_modelDisplayMode == CatalogDisplayMode.Grid)
                            DrawWorldGrid(_filteredModels, ObjectPathKind.Model, "model");
                        else
                            DrawWorldList(_filteredModels, _modelRows, ObjectPathKind.Model, "model");
                    }
                }
                break;
            case 2:
                {

                    loadPaths();

                    if(_pathsLoaded)
                    {
                        DrawVfxFilters();

                        if(_vfxDisplayMode == CatalogDisplayMode.Grid)
                            DrawWorldGrid(_filteredVfx, ObjectPathKind.VFX, "vfx");
                        else
                            DrawWorldList(_filteredVfx, _vfxRows, ObjectPathKind.VFX, "vfx");
                    }
                }
                break;
            case 3:
                {
                    DrawSpawnTab();
                }
                break;
            case 4:
                {
                    loadPaths();
                    if(_pathsLoaded)
                    {
                        if(DrawSearchAndViewMode(ref _groupSearch, ref _groupDisplayMode, "sgb_view"))
                            ApplyGroupFilter();
                        DrawPreviewToggle(ObjectPathKind.SharedGroup);
                        ImGui.TextUnformatted($"场景组（.sgb） · {_filteredGroups.Count:N0} 条");
                        if(_groupDisplayMode == CatalogDisplayMode.Grid)
                            DrawWorldGrid(_filteredGroups, ObjectPathKind.SharedGroup, "sgb");
                        else
                            DrawWorldList(_filteredGroups, _groupRows, ObjectPathKind.SharedGroup, "sgb");
                    }
                }
                break;
            case 5:
                {
                    loadPaths();

                    if(_pathsLoaded)
                        DrawMetadataTab();
                }
                break;
        }

        if (categorySelection == 2 && _showViewer)
            DrawViewer();
        else if (_viewer != null)
            StopViewer();

        void loadPaths()
        {
            if(_pathsLoaded)
                return;

            if(_pathsLoading)
            {
                ImGui.TextUnformatted("正在加载路径...");
                return;
            }
            else if(!string.IsNullOrEmpty(_pathsError))
                ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), _pathsError);

            LoadPathsAsync();
        }
    }

    private ActorEntity? _vfxCaster;
    private ActorEntity? _vfxReceiver;
    private int _vfxMode;
    private static readonly string[] VfxModes = ["自动识别", "角色特效", "状态特效", "目标特效"];

    private void DrawVfxMode()
    {
        ImGui.SetNextItemWidth(-1);
        ImGui.Combo("###vfx_mode", ref _vfxMode, VfxModes, VfxModes.Length);
        if (_vfxMode == 3 && _worldObjectService.ActorVfxLifecycleAvailable)
        {
            var actors = _worldObjectService.VfxActors.ToList();
            if (VfxActorPicker.Draw("施放者", "跟随目标（自身）", actors, _vfxCaster, out var caster,
                _vfxCaster != null && !actors.Contains(_vfxCaster) ? "重新选择" : null))
                _vfxCaster = caster;
            if (VfxActorPicker.Draw("目标", $"当前选择 · {_worldObjectService.ActorVfxTargetName}", actors,
                _vfxReceiver, out var receiver, _vfxReceiver != null && !actors.Contains(_vfxReceiver) ? "重新选择" : null))
                _vfxReceiver = receiver;
            ImGui.TextDisabled("连线或投射效果请分别选择两名演员。");
            return;
        }
        ImGui.TextDisabled(_worldObjectService.ActorVfxLifecycleAvailable
            ? $"特效绑定目标：{_worldObjectService.ActorVfxTargetName}"
            : "当前客户端无法管理绑定特效，仅可使用静态特效");
    }

    private void DrawSpawnTab()
    {
        float buttonWidth = 110 * ImGuiHelpers.GlobalScale;

        DrawVfxMode();
        ImGui.TextUnformatted("输入游戏路径（.mdl、.avfx 等）");

        ImBrio.HorizontalPadding(2);

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - (buttonWidth + 5));
        ImGui.InputTextWithHint("###spawn_path", "e.g. bgcommon/hou/indoor/general/0001/asset/fun_b0_m0001.sgb", ref _spawnPath, 512);

        ImGui.SameLine();

        using(ImRaii.Disabled(string.IsNullOrWhiteSpace(_spawnPath)))
            if(ImGui.Button("生成物体", new Vector2(buttonWidth, 0)))
            {
                var objectPath = new ObjectPath(_spawnPath);
                if(objectPath.IsValid)
                    Spawn(objectPath.GetPathKind(), _spawnPath.Trim(), _spawnPath.Trim(), 0, objectPath);
            }
    }

    private void DrawMetadataTab()
    {
        DrawMetadataToolbar();

        if(_metaKind == ObjectPathKind.Model)
            DrawModelFilters();
        else
            DrawVfxFilters();

        float listWidth = ImGui.GetContentRegionAvail().X * 0.42f;
        var height = ImBrio.GetRemainingHeight();

        using(var left = ImRaii.Child("###meta_list", new Vector2(listWidth, height), true))
        {
            if(left.Success)
                DrawMetadataList();
        }

        ImGui.SameLine();

        using(var right = ImRaii.Child("###meta_editor", new Vector2(0, height), true))
        {
            if(right.Success)
                DrawMetadataEditor();
        }
    }

    //

    private void DrawMetadataToolbar()
    {
        if(ImBrio.ToggelFontIconButton("meta_target_user", FontAwesomeIcon.User, new Vector2(24, 5), _metaTarget == PathTarget.User, tooltip: "编辑用户库"))
            SetMetaTarget(PathTarget.User);

        ImGui.SameLine();

        if(ImBrio.ToggelFontIconButton("meta_target_plugin", FontAwesomeIcon.Box, new Vector2(24, 5), _metaTarget == PathTarget.Plugin, tooltip: "编辑插件库"))
            SetMetaTarget(PathTarget.Plugin);

        ImGui.SameLine(0, 12 * ImGuiHelpers.GlobalScale);

        if(ImBrio.ToggelFontIconButton("meta_kind_model", FontAwesomeIcon.Cube, new Vector2(24, 5), _metaKind == ObjectPathKind.Model, tooltip: "模型"))
            _metaKind = ObjectPathKind.Model;

        ImGui.SameLine();

        if(ImBrio.ToggelFontIconButton("meta_kind_vfx", FontAwesomeIcon.Fire, new Vector2(24, 5), _metaKind == ObjectPathKind.VFX, tooltip: "特效"))
            _metaKind = ObjectPathKind.VFX;

        ImGui.SameLine(0, 12 * ImGuiHelpers.GlobalScale);

        if(ImBrio.FontIconButton("meta_export", FontAwesomeIcon.FileExport, "将当前库导出为文件"))
            ExportMetadata();

        ImGui.SameLine();

        if(ImBrio.FontIconButton("meta_import", FontAwesomeIcon.FileImport, "将文件导入当前库"))
            ImportMetadata();

        ImGui.SameLine();

        bool canReveal = !string.IsNullOrEmpty(_metaLastExport) && File.Exists(_metaLastExport);
        if(ImBrio.FontIconButton("meta_reveal", FontAwesomeIcon.FolderOpen, "打开导出文件位置", canReveal))
            RevealExport();
    }

    private unsafe void DrawMetadataList()
    {
        var items = _metaKind == ObjectPathKind.Model ? _filteredModels : _filteredVfx;
        var rows = _metaKind == ObjectPathKind.Model ? _modelRows : _vfxRows;
        var store = _pathMetadata.StoreFor(_metaTarget);

        if(rows.Count == 0)
        {
            ImGui.TextUnformatted("没有符合当前筛选条件的项目。");
            return;
        }

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(rows.Count);
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                var row = rows[r];
                if(row.Header is not null)
                {
                    ImBrio.SeparatorText(row.Header);
                    continue;
                }


                var model = items[row.Index];
                string key = $"meta_{row.Index}";

                bool isSelected = model.Path == _metaSelectedPath;
                var metadata = _pathMetadata.PathDatabase.GetPathDataByPath(model.Path);

                var name = metadata is not null ? $"{metadata.Name} ({model.DisplayName})" : model.DisplayName;

                string label = metadata is not null ? $"* {name}" : model.DisplayName;
                if(ImGui.Selectable($"{label}###{key}", isSelected))
                    LoadMetaEditing(model.Path, model);

                if(ImGui.IsItemHovered())
                    ImBrio.AttachToolTip($"{name}{ImBrio.TooltipSeparator}{model.Path}");
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private void DrawMetadataEditor()
    {
        if(_metaEditing is null || string.IsNullOrEmpty(_metaSelectedPath))
        {
            ImGui.TextUnformatted("选择路径以编辑其元数据。");
            return;
        }

        if(ImBrio.FontIconButton("meta_preview_spawn", FontAwesomeIcon.PlusCircle, "生成预览"))
            SpawnMetaPreview();

        ImGui.SameLine();

        using(ImRaii.Disabled(_metaPreview is not { IsValid: true }))
        {
            if(ImBrio.FontIconButton("meta_preview_destroy", FontAwesomeIcon.Ban, "销毁预览"))
            {
                _worldObjectService.Destroy(_metaPreview!);
                _metaPreview = null;
            }
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButton("meta_preview_destroy_all", FontAwesomeIcon.Bomb, "销毁所有世界物体"))
        {
            _worldObjectService.DestroyAll();
            _metaPreview = null;
        }

        ImGui.Separator();

        ImGui.TextWrapped(_metaSelectedPath);
        ImGui.Separator();

        var name = _metaEditing.Name;
        ImGui.TextUnformatted("名称");
        ImGui.SetNextItemWidth(-1);
        if(ImGui.InputText("###meta_name", ref name, 256))
            _metaEditing.Name = name;

        var description = _metaEditing.Description;
        ImGui.TextUnformatted("描述");
        if(ImGui.InputTextMultiline("###meta_desc", ref description, 1024, new Vector2(-1, 60 * ImGuiHelpers.GlobalScale)))
            _metaEditing.Description = description;

        var expansion = _metaEditing.Expansion;
        ImGui.TextUnformatted("资料片");
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 32 * ImGuiHelpers.GlobalScale);
        if(ImGui.InputTextWithHint("###meta_exp", "e.g. Dawntrail", ref expansion, 64))
            _metaEditing.Expansion = expansion;

        var pathExpansion = _metaSelectedInfo?.Expansion;
        ImGui.SameLine();
        if(ImBrio.FontIconButton("###meta_expansion_from_path", FontAwesomeIcon.FileImport, $"Set from path ({pathExpansion})", !string.IsNullOrWhiteSpace(pathExpansion)))
            _metaEditing.Expansion = pathExpansion!.Trim();

        if(_metaKind == ObjectPathKind.VFX)
        {
            ImBrio.SeparatorText("特效播放");

            int length = _metaEditing.Length;
            ImGui.SetNextItemWidth(120 * ImGuiHelpers.GlobalScale);
            if(ImGui.InputInt("长度###meta_length", ref length))
                _metaEditing.Length = length;

            bool repeats = _metaEditing.Repeats;
            if(ImGui.Checkbox("循环###meta_repeats", ref repeats))
                _metaEditing.Repeats = repeats;

            bool requiresRefresh = _metaEditing.RequiresRefresh;
            if(ImGui.Checkbox("需要刷新###meta_requires_refresh", ref requiresRefresh))
                _metaEditing.RequiresRefresh = requiresRefresh;
        }

        ImBrio.SeparatorText("子类型");
        DrawStringListEditor("meta_sub", _metaEditing.Subtypes, ref _metaSubtypeInput, _metaSelectedInfo?.Subtype);

        ImBrio.SeparatorText("资产类型");
        DrawStringListEditor("meta_asset", _metaEditing.AssetType, ref _metaAssetInput, _metaSelectedInfo?.AssetType);

        ImBrio.SeparatorText("标签");
        DrawStringListEditor("meta_tag", _metaEditing.Tags, ref _metaTagInput);

        ImBrio.SeparatorText("已知区域");
        DrawTerritoryEditor();

        ImGui.Separator();

        bool exists = _pathMetadata.StoreFor(_metaTarget).Entries.ContainsKey(PathData.Hash(_metaSelectedPath));

        if(ImBrio.FontIconButton("###meta_save", FontAwesomeIcon.Save, "保存"))
        {
            _pathMetadata.Set(_metaTarget, _metaSelectedPath, _metaEditing);
            LoadMetaEditing(_metaSelectedPath, _metaSelectedInfo);
        }

        ImGui.SameLine();

        using(ImRaii.Disabled(!exists))
        {
            if(ImBrio.FontIconButton("###meta_delete", FontAwesomeIcon.Trash, "删除"))
            {
                _pathMetadata.Remove(_metaTarget, _metaSelectedPath);
                LoadMetaEditing(_metaSelectedPath, _metaSelectedInfo);
            }
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButton("###meta_revert", FontAwesomeIcon.Undo, "还原未保存的更改"))
            LoadMetaEditing(_metaSelectedPath, _metaSelectedInfo);
    }

    private static void DrawStringListEditor(string id, List<string> values, ref string input, string? suggestion = null)
    {
        float trailing = string.IsNullOrWhiteSpace(suggestion) ? 32 : 60;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - trailing * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint($"###{id}_input", "添加...", ref input, 64);
        bool confirmed = ImBrio.IsItemConfirmed();

        ImGui.SameLine();

        bool add = ImBrio.FontIconButton($"###{id}_add", FontAwesomeIcon.Plus, "Add", !string.IsNullOrWhiteSpace(input));

        if((add || confirmed) && !string.IsNullOrWhiteSpace(input))
        {
            var value = input.Trim();
            if(!values.Contains(value))
                values.Add(value);
            input = string.Empty;
        }

        if(!string.IsNullOrWhiteSpace(suggestion))
        {
            ImGui.SameLine();
            if(ImBrio.FontIconButton($"##{id}_from_path", FontAwesomeIcon.FileImport, $"Add from path ({suggestion})"))
            {
                var value = suggestion.Trim();
                if(!values.Contains(value))
                    values.Add(value);
            }
        }

        for(int i = 0; i < values.Count; i++)
        {
            if(ImBrio.FontIconButton($"###{id}_del_{i}", FontAwesomeIcon.Minus, "移除"))
            {
                values.RemoveAt(i);
                break;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted(values[i]);
        }
    }

    private void DrawTerritoryEditor()
    {
        var values = _metaEditing!.KnownTerritoryLocations;

        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 60 * ImGuiHelpers.GlobalScale);
        ImGui.InputTextWithHint("###meta_terr_input", "Territory Id...", ref _metaTerritoryInput, 16);
        bool confirmed = ImBrio.IsItemConfirmed();

        ImGui.SameLine();

        bool add = ImBrio.FontIconButton("###meta_terr_add", FontAwesomeIcon.Plus, "Add", int.TryParse(_metaTerritoryInput, out _));
        if((add || confirmed) && int.TryParse(_metaTerritoryInput, out var parsed))
        {
            if(!values.Contains(parsed))
                values.Add(parsed);
            _metaTerritoryInput = string.Empty;
        }

        ImGui.SameLine();

        if(ImBrio.FontIconButton("##meta_terr_current", FontAwesomeIcon.MapMarkerAlt, "添加当前区域"))
        {
            int current = (int)_clientState.TerritoryType;
            if(!values.Contains(current))
                values.Add(current);
        }

        for(int i = 0; i < values.Count; i++)
        {
            if(ImBrio.FontIconButton($"###meta_terr_del_{i}", FontAwesomeIcon.Minus, "移除"))
            {
                values.RemoveAt(i);
                break;
            }
            ImGui.SameLine();

            string place = GameDataProvider.Instance.GetExcelSheet<TerritoryType>().TryGetRow((uint)values[i], out var tt)
                ? tt.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty
                : string.Empty;

            ImGui.TextUnformatted(string.IsNullOrEmpty(place) ? $"{values[i]}" : $"{values[i]} - {place}");
        }
    }

    private async void SpawnMetaPreview()
    {
        if(string.IsNullOrEmpty(_metaSelectedPath))
            return;

        _metaPreview = _metaKind == ObjectPathKind.Model
            ? await _worldObjectService.SpawnBgObjectAsync(_metaSelectedPath)
            : await _worldObjectService.SpawnStaticVfxAsync(_metaSelectedPath);
    }

    private void SetMetaTarget(PathTarget target)
    {
        _metaTarget = target;
        if(!string.IsNullOrEmpty(_metaSelectedPath))
            LoadMetaEditing(_metaSelectedPath, _metaSelectedInfo);
    }

    private void LoadMetaEditing(string path, GamePathInfo? info = null)
    {
        if(_metaPreview is { IsValid: true } && path != _metaSelectedPath)
        {
            _worldObjectService.Destroy(_metaPreview);
            _metaPreview = null;
        }

        _metaSelectedPath = path;
        _metaSelectedInfo = info;
        _metaEditing = _pathMetadata.StoreFor(_metaTarget).Entries.TryGetValue(PathData.Hash(path), out var data)
            ? data.Clone()
            : new PathData { Path = path };
        _metaEditing.Path = path;
    }

    private void ExportMetadata()
    {
        UIManager.Instance.FileDialogManager.SaveFileDialog(
            "导出路径元数据###export_path_meta", "Brio 路径库 (*.briopdb){.briopdb}", "paths", ".briopdb",
            (success, path) =>
            {
                if(!success)
                    return;

                _pathMetadata.Export(_metaTarget, path);
                _metaLastExport = path;
            });
    }

    private void RevealExport()
    {
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{_metaLastExport}\"");
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "Failed to open exported file location");
        }
    }

    private void ImportMetadata()
    {
        UIManager.Instance.FileDialogManager.OpenFileDialog(
            "Import Path Metadata###import_path_meta", "Brio 路径库 (*.briopdb){.briopdb}",
            (success, path) =>
            {
                if(!success)
                    return;

                try
                {
                    var result = _pathMetadata.Import(_metaTarget, path);
                    Brio.NotifyInfo($"Imported path metadata ({result}).");
                    if(!string.IsNullOrEmpty(_metaSelectedPath))
                        LoadMetaEditing(_metaSelectedPath, _metaSelectedInfo);
                }
                catch(Exception ex)
                {
                    Brio.Log.Error(ex, "Failed to import path metadata");
                    Brio.NotifyError("Failed to import path metadata.");
                }
            });
    }

    private bool DrawSearchAndViewMode(ref string searchText, ref CatalogDisplayMode mode, string id)
    {
        bool applay = false;

        float buttonWidth = 49 * ImGuiHelpers.GlobalScale;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float reservedWidth = (buttonWidth * 2) + (spacing * 2);

        ImGui.SetNextItemWidth(ImBrio.GetRemainingWidth() - reservedWidth);
        if(ImGui.InputTextWithHint($"###{id}_search", "搜索...", ref searchText, 256))
            applay = true;

        ImGui.SameLine();

        if(ImBrio.ToggelFontIconButton($"{id}_compact", FontAwesomeIcon.List, new Vector2(24, 5), mode == CatalogDisplayMode.Compact, tooltip: "紧凑视图"))
            mode = CatalogDisplayMode.Compact;

        ImGui.SameLine();

        if(ImBrio.ToggelFontIconButton($"###{id}_grid", FontAwesomeIcon.BorderAll, new Vector2(24, 5), mode == CatalogDisplayMode.Grid, tooltip: "网格视图"))
            mode = CatalogDisplayMode.Grid;

        return applay;
    }

    //

    private void DrawFurnitureFilters()
    {
        if(DrawSearchAndViewMode(ref _furnituresearch, ref _furnitureDisplayMode, "furniture_view"))
            ApplyFurnishingFilter();

        if(ImBrio.MultiComboBox("###furniture_cat", _FurnitureCategoryOptions, ref _furnitureSelectedCategories, 220 * ImGuiHelpers.GlobalScale))
            ApplyFurnishingFilter();

        ImGui.SameLine();
        ImGui.TextUnformatted($"{_filteredFurnishings.Count:N0} of {_allFurnishings.Count:N0} items");
    }
    private void DrawModelFilters()
    {
        if(DrawSearchAndViewMode(ref _modelSearch, ref _modelDisplayMode, "model_view"))
            ApplyModelFilter();

        float third = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X * 2) / 3f;
        if(ImBrio.MultiComboBox("###model_exp", _modelExpansionOptions, ref _selectedModelExpansions, third, "全部资料片"))
            ApplyModelFilter();

        ImGui.SameLine();

        if(ImBrio.MultiComboBox("###model_sub", _modelSubtypeOptions, ref _selectedModelSubtypes, third, "全部子类型"))
            ApplyModelFilter();

        ImGui.SameLine();

        if(ImBrio.MultiComboBox("###model_asset", _modelAssetOptions, ref _selectedModelAssets, third, "全部资产类型"))
            ApplyModelFilter();

        DrawPreviewToggle(ObjectPathKind.Model);
        ImGui.TextDisabled($"{_filteredModels.Count:N0} / {_allModels.Count:N0}");
    }
    private void DrawPreviewToggle(ObjectPathKind kind)
    {
        bool online = PreviewEnabled(kind);
        if (ImGui.Checkbox($"在线预览 · XIV-preview##{kind}", ref online))
        {
            var settings = _configurationService.Configuration.Interface;
            switch (kind)
            {
                case ObjectPathKind.Model: settings.OnlineModelPreviews = online; break;
                case ObjectPathKind.SharedGroup: settings.OnlineGroupPreviews = online; break;
                case ObjectPathKind.VFX: settings.OnlineVfxPreviews = online; break;
            }
            _configurationService.Save();
        }
        ImBrio.AttachToolTip("实验功能。仅本页生效。悬停时向 xiv-preview.top 请求对应的预览，地址可能包含资源路径。站点限流时暂停。"
            + (kind == ObjectPathKind.VFX ? "\nWebP 动图直接播放。MP4 使用本机 PATH 中的 FFmpeg，无可用解码器时尝试显示封面。" : ""));
        ImGui.SameLine();
    }

    private void DrawVfxFilters()
    {
        DrawVfxMode();
        if(DrawSearchAndViewMode(ref _vfxSearch, ref _vfxDisplayMode, "vfx_view"))
            ApplyVfxFilter();

        float half = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) / 2f;
        if(ImBrio.MultiComboBox("###vfx_exp", _vfxExpansionOptions, ref _selectedVfxExpansions, half, "全部资料片"))
            ApplyVfxFilter();

        ImGui.SameLine();

        if(ImBrio.MultiComboBox("###vfx_asset", _vfxAssetOptions, ref _selectedVfxAssets, half, "全部资产类型"))
            ApplyVfxFilter();

        if(ImGui.Checkbox("仅显示双端绑定特效", ref _onlyDualBoundVfx))
            ApplyVfxFilter();
        ImBrio.AttachToolTip("按内置清单筛选同一绑定器同时引用施放者和目标的特效。\n仅筛选列表，不切换生成模式。实际效果取决于资源和时间轴。");
        if(_onlyDualBoundVfx && _vfxMode != 3 && _worldObjectService.ActorVfxLifecycleAvailable)
        {
            ImGui.SameLine();
            ImGui.TextDisabled("选「目标特效」可指定两名演员");
        }
        DrawPreviewToggle(ObjectPathKind.VFX);
        ImGui.TextUnformatted($"{_filteredVfx.Count:N0} / {VfxSource.Count:N0} 条");
        if (categorySelection == 2)
        {
            ImGui.Checkbox("实时预览 · FViewer（实验）", ref _showViewer);
            ImBrio.AttachToolTip("悬停查看本机 AVFX，不在场景中生成。首次从 GitHub 获取播放器，之后使用缓存。\n需要 WebView2 和 .NET 10 桌面运行时。与在线样片开关独立。");
        }
    }

    private void DrawViewer()
    {
        if (_candidate != _hoveredEffect)
        {
            _candidate = _hoveredEffect;
            _hoverStart = Environment.TickCount64;
        }
        if (!_lockEffect && _candidate != null && _candidate != _viewer?.Current &&
            Environment.TickCount64 - _hoverStart >= 300)
        {
            _viewer ??= new(_textures, Brio.DataManager.GameData.DataPath.FullName);
            _viewer.Select(_candidate);
            _pauseEffect = false;
        }

        var scale = ImGuiHelpers.GlobalScale;
        var pos = ImGui.GetWindowPos();
        var width = 350 * scale;
        var right = pos.X + ImGui.GetWindowWidth() + 6;
        var left = right + width < ImGui.GetIO().DisplaySize.X ? right : Math.Max(0, pos.X - width - 6);
        ImGui.SetNextWindowPos(new Vector2(left, pos.Y), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(width, 545 * scale), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("特效实时预览 · FViewer###brio_fviewer", ref _showViewer, ImGuiWindowFlags.NoCollapse))
        {
            if (_viewer == null)
            {
                ImGui.TextWrapped("将鼠标停在特效名称或图标上约 0.3 秒。只看预览无需点击，左键仍会在场景中生成特效。");
                ImGui.TextWrapped("首次使用从 GitHub 下载播放器。仅需本机实时渲染时，可关闭 XIV-preview 在线样片。");
            }
            else if (_viewer.Failed)
            {
                ImGui.TextWrapped(_viewer.Status);
                if (ImGui.Button("重新检测并重试"))
                {
                    var path = _viewer.Current;
                    _viewer.Dispose();
                    _viewer = new(_textures, Brio.DataManager.GameData.DataPath.FullName);
                    if (path != null) _viewer.Select(path);
                    _viewer.Send(FormattableString.Invariant($"view {_angle} {_radius} {_distance} {(_mannequins ? 1 : 0)}"));
                    _pauseEffect = false;
                }
                else
                {
                    ImGui.SameLine();
                    if (ImGui.Button("复制诊断信息"))
                        ImGui.SetClipboardText(_viewer.Diagnostic);
                    if (_viewer.HelpUrl is { } url && ImGui.Button(_viewer.HelpLabel!))
                    {
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
                        catch { ImGui.SetClipboardText(url); }
                    }
                    ImBrio.AttachToolTip("打开修复页面。浏览器无法启动时会复制网址。");
                }
            }
            else
            {
                _viewer.Update();
                ImGui.TextUnformatted(Path.GetFileName(_viewer.Current) ?? "");
                ImBrio.AttachToolTip(_viewer.Current ?? "");
                if (_viewer.Image is { } image)
                    ImGui.Image(image.Handle, new Vector2(Math.Min(400 * scale, ImGui.GetContentRegionAvail().X)));
                ImGui.TextWrapped(_viewer.Status);
                ImGui.Checkbox("锁定当前", ref _lockEffect);
                ImGui.SameLine();
                if (ImGui.Button(_pauseEffect ? "继续" : "暂停"))
                {
                    _pauseEffect = !_pauseEffect;
                    _viewer.Send(_pauseEffect ? "pause" : "play");
                }
                ImGui.SameLine();
                if (ImGui.Button("重播"))
                {
                    _pauseEffect = false;
                    _viewer.Send("restart");
                }
                var changed = ImGui.Checkbox("显示人偶", ref _mannequins);
                ImGui.SameLine();
                if (ImGui.Button("重置视角"))
                {
                    _angle = -15;
                    _radius = 7;
                    _distance = 3;
                    changed = true;
                }
                changed |= ImGui.SliderFloat("视角", ref _angle, -180, 180, "%.0f°");
                changed |= ImGui.SliderFloat("镜头距离", ref _radius, 1, 40, "%.1f");
                changed |= ImGui.SliderFloat("人偶间距", ref _distance, 0, 20, "%.1f");
                if (changed)
                    _viewer.Send(FormattableString.Invariant($"view {_angle} {_radius} {_distance} {(_mannequins ? 1 : 0)}"));
            }
        }
        ImGui.End();
        if (!_showViewer) StopViewer();
    }

    public override void OnClose() => StopViewer();

    private void StopViewer()
    {
        _viewer?.Dispose();
        _viewer = null;
        _showViewer = _lockEffect = _pauseEffect = false;
        _candidate = null;
        _mannequins = true;
        _angle = -15;
        _radius = 7;
        _distance = 3;
    }

    private unsafe void DrawWorldList(List<GamePathInfo> items, List<ListRowRef> rows, ObjectPathKind kind, string idPrefix)
    {
        var availHeight = ImBrio.GetRemainingHeight();

        using var child = ImRaii.Child($"###{idPrefix}_list", new Vector2(0, availHeight), true);
        if(!child.Success)
            return;

        if(rows.Count == 0)
        {
            ImGui.TextUnformatted("没有符合当前筛选条件的项目。");
            return;
        }

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(rows.Count);
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                var row = rows[r];
                if(row.Header is not null)
                {
                    ImBrio.SeparatorText(row.Header);
                    continue;
                }

                var model = items[row.Index];
                string key = $"{idPrefix}_{row.Index}";
                var metadata = _pathMetadata.PathDatabase.GetPathDataByPath(model.Path);

                var name = metadata is not null ? $"{metadata.Name} ({model.DisplayName})" : model.DisplayName;

                if(ImBrio.FavoriteStar(key, IsFav(kind, model.Path)))
                    ToggleFav(kind, model.Path, name, 0);
                ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);

                if(ImGui.Selectable($"{name}###{key}"))
                    Spawn(kind, model.Path, name, 0);

                if(ImGui.IsItemHovered())
                    DrawPathTooltip(kind, metadata?.Name ?? model.DisplayName, model.Path);

                IconRightClick($"###rightclick_{key}", kind, model.Path, name, 0);
            }
        }
        clipper.End();
        clipper.Destroy();
    }
    private unsafe void DrawWorldGrid(List<GamePathInfo> items, ObjectPathKind kind, string idPrefix)
    {
        var availHeight = ImBrio.GetRemainingHeight();

        using var child = ImRaii.Child($"###{idPrefix}_grid", new Vector2(0, availHeight), true);
        if(!child.Success)
            return;

        if(items.Count == 0)
        {
            ImGui.TextUnformatted("没有符合当前筛选条件的项目。");
            return;
        }

        float iconSize = 64 * ImGuiHelpers.GlobalScale;
        using var gridSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(4 * ImGuiHelpers.GlobalScale, 4 * ImGuiHelpers.GlobalScale));

        float approxTileW = iconSize * (148f / 135f) + ImGui.GetStyle().ItemSpacing.X;
        int numCols = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / approxTileW));
        int rowCount = (items.Count + numCols - 1) / numCols;
        float rowHeight = iconSize * (148f / 135f) + ImGui.GetTextLineHeightWithSpacing();

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(rowCount, rowHeight);
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                for(int c = 0; c < numCols; c++)
                {
                    int idx = r * numCols + c;
                    if(idx >= items.Count) break;
                    if(c > 0) ImGui.SameLine();

                    var model = items[idx];
                    DrawGameIcon($"{idPrefix}_{idx}", 0, model.DisplayName, model.Path, kind, iconSize);
                }
            }
        }
        clipper.End();
        clipper.Destroy();
    }

    private unsafe void DrawFurnitureList()
    {
        var availH = ImBrio.GetRemainingHeight();
        using var child = ImRaii.Child("###furn_list", new Vector2(0, availH), true);
        if(!child.Success) return;

        if(_furnitureRows.Count == 0)
        {
            ImGui.TextUnformatted("没有符合当前筛选条件的项目。");
            return;
        }

        var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper());
        clipper.Begin(_furnitureRows.Count);
        while(clipper.Step())
        {
            for(int r = clipper.DisplayStart; r < clipper.DisplayEnd; r++)
            {
                var row = _furnitureRows[r];
                if(row.Header is not null)
                {
                    ImBrio.SeparatorText(row.Header);
                    continue;
                }

                var f = _filteredFurnishings[row.Index];
                var path = f.GetPath();
                string key = $"furn_{f.ModelKey}_{f.Indoors}";

                if(ImBrio.FavoriteStar(key, IsFav(ObjectPathKind.SharedGroup, path)))
                    ToggleFav(ObjectPathKind.SharedGroup, path, f.Name, f.IconId);
                ImGui.SameLine(0, 4 * ImGuiHelpers.GlobalScale);

                if(ImGui.Selectable($"{f.Name}###{key}"))
                    Spawn(ObjectPathKind.SharedGroup, path, f.Name, f.IconId);

                if(ImGui.IsItemHovered())
                    ImBrio.AttachToolTip($"{f.Name}{ImBrio.TooltipSeparator}{path}");

                IconRightClick($"###clcik_{key}", ObjectPathKind.SharedGroup, path, f.Name, f.IconId);
            }
        }
        clipper.End();
        clipper.Destroy();
    }
    private void DrawFurnitureGrid()
    {
        var availH = ImBrio.GetRemainingHeight();
        using var child = ImRaii.Child("###furn_grid", new Vector2(0, availH), true);
        if(!child.Success) return;

        if(_filteredFurnishings.Count == 0)
        {
            ImGui.TextUnformatted("没有符合当前筛选条件的项目。");
            return;
        }

        float iconSize = 64 * ImGuiHelpers.GlobalScale;
        using var gridSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(4 * ImGuiHelpers.GlobalScale, 4 * ImGuiHelpers.GlobalScale));
        float approxTileW = iconSize * (148f / 135f) + ImGui.GetStyle().ItemSpacing.X;
        int numCols = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / approxTileW));

        if(numCols != _furnitureGridCols)
        {
            _furnitureGridCols = numCols;
            _furnitureGridRows = BuildFurnitureGridRows(_filteredFurnishings, numCols);
        }

        foreach(var gridRow in _furnitureGridRows)
        {
            if(gridRow.Header is not null)
            {
                ImBrio.SeparatorText(gridRow.Header);
                continue;
            }

            for(int c = 0; c < gridRow.Count; c++)
            {
                if(c > 0) ImGui.SameLine();
                var item = _filteredFurnishings[gridRow.Start + c];
                DrawGameIcon($"furn_{item.ModelKey}_{(item.Indoors ? 1 : 0)}", item.IconId, item.Name, item.GetPath(), ObjectPathKind.SharedGroup, iconSize);
            }
        }
    }

    // UI shit (TODO)
    // I want to move some of this out of here, but I want to get the Favorite/QA stuff in a better place then just here

    private void DrawPathTooltip(ObjectPathKind kind, string name, string path)
    {
        if (!PreviewEnabled(kind) && kind != ObjectPathKind.VFX)
        {
            ImBrio.AttachToolTip($"{name}{ImBrio.TooltipSeparator}{path}");
            return;
        }
        using var tooltip = ImRaii.Tooltip();
        ImGui.TextUnformatted(name);
        ImGui.TextUnformatted(path);
        if (kind == ObjectPathKind.VFX)
        {
            _hoveredEffect = path;
            ImGui.TextDisabled(AvfxTimeline.Describe(path));
        }
        if (!PreviewEnabled(kind)) return;
        var image = _previews.Hover(_pathMetadata.PathDatabase, path, ImGui.GetFrameCount(), out var status);
        if(image != null)
        {
            var size = 300f * ImGuiHelpers.GlobalScale / Math.Max(image.Width, image.Height);
            ImGui.Image(image.Handle, new Vector2(image.Width * size, image.Height * size));
        }
        ImGui.TextDisabled(status);
    }

    private void DrawGameIcon(string key, uint iconId, string name, string path, ObjectPathKind kind, float iconSize)
    {
        bool clicked;
        using(ImRaii.Group())
        {
            var preview = PreviewEnabled(kind) ? _previews.Cached(path) : null;
            if(kind == ObjectPathKind.Model && PreviewEnabled(kind) && iconId == 0) iconId = _pathMetadata.PathDatabase.PreviewIcon(path);
            clicked = preview == null
                ? ImBrio.BorderedGameIcon(key, iconId, "Images.UnknownIcon.png", size: new Vector2(iconSize))
                : ImBrio.BorderedGameIcon(key, preview, size: new Vector2(iconSize));

            float tileW = ImGui.GetItemRectSize().X;
            float starW = ImGui.GetTextLineHeight();

            if(ImBrio.FavoriteStar(key, IsFav(kind, path), new Vector2(starW)))
                ToggleFav(kind, path, name, iconId);
            ImGui.SameLine(0, 2 * ImGuiHelpers.GlobalScale);

            ImBrio.TruncatedText(name, tileW - starW - 4 * ImGuiHelpers.GlobalScale);
        }

        if(ImGui.IsItemHovered())
            DrawPathTooltip(kind, name, path);

        if(clicked)
            Spawn(kind, path, name, iconId);

        IconRightClick($"###rightclick_{key}", kind, path, name, iconId);
    }

    private void IconRightClick(string id, ObjectPathKind kind, string path, string name, uint iconId)
    {
        if(ImGui.BeginPopupContextItem(id))
        {
            bool fav = IsFav(kind, path);
            if(ImGui.MenuItem(fav ? "移除收藏" : "添加收藏"))
                ToggleFav(kind, path, name, iconId);
            if(ImGui.MenuItem("复制路径"))
                ImGui.SetClipboardText(path);
            ImGui.EndPopup();
        }
    }

    private static string EntryId(ObjectPathKind kind, string path) => $"{(int)kind}:{path}";

    private static QuickAccessEntry MakeEntry(ObjectPathKind kind, string path, string name, uint iconId)
        => new(AccessStore, EntryId(kind, path), name, iconId, $"{(int)kind}|{path}");

    private bool IsFav(ObjectPathKind kind, string path) => _quickAccess.IsFavorite(AccessStore, EntryId(kind, path));

    private void ToggleFav(ObjectPathKind kind, string path, string name, uint iconId)
        => _quickAccess.ToggleFavorite(MakeEntry(kind, path, name, iconId));

    //

    private void Spawn(ObjectPathKind kind, string path, string name, uint iconId, ObjectPath? objectPath = null)
    {
        if(objectPath == null) 
            objectPath = new ObjectPath(path);

        if(objectPath.Value.IsValid == false)
        {
            // This text doesn't quite make sense for all of the cases this would catch TODO
            Brio.NotifyError("无效路径。请输入有效的游戏路径。");
            return;
        }

        switch(kind)
        {
            case ObjectPathKind.SharedGroup: _worldObjectService.SpawnFurniture(path); break;
            case ObjectPathKind.Model: _worldObjectService.SpawnBgObject(path); break;
            case ObjectPathKind.VFX:
                if(_vfxMode == 0) _worldObjectService.SpawnStaticVfx(path);
                else if(_vfxMode == 3) _worldObjectService.SpawnTargetVfx(path, _vfxCaster, _vfxReceiver);
                else _worldObjectService.SpawnActorVfx(path, _vfxMode switch
                {
                    2 => ActorVfxObject.ActorVfxKind.Status,
                    _ => ActorVfxObject.ActorVfxKind.Actor
                });
                break;
        }

        _quickAccess.PushRecent(MakeEntry(kind, path, name, iconId));
    }
    private void SpawnEntry(QuickAccessEntry entry)
    {
        // We shouldn't asume this is a valid path, but we can for now

        var parts = entry.Data.Split('|', 2);
        if(parts.Length != 2 || !int.TryParse(parts[0], out var k)) return;
        Spawn((ObjectPathKind)k, parts[1], entry.DisplayName, entry.IconId);
    }

    // Filter logic

    private bool MatchesSearch(GamePathInfo info, string search)
    {
        if(info.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase)
            || info.Path.Contains(search, StringComparison.OrdinalIgnoreCase))
            return true;

        var metadata = _pathMetadata.PathDatabase.GetPathDataByPath(info.Path);
        if(metadata is null)
            return false;

        if(metadata.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach(var tag in metadata.Tags)
            if(tag.Contains(search, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private void ApplyFurnishingFilter()
    {
        var items = _allFurnishings.AsEnumerable();

        if(_furnitureSelectedCategories.Count > 0) items = items.Where(f => _furnitureSelectedCategories.Contains(f.Category));
        if(!string.IsNullOrWhiteSpace(_furnituresearch))
            items = items.Where(f => f.Name.Contains(_furnituresearch, StringComparison.OrdinalIgnoreCase));

        _filteredFurnishings = [.. items];
        _furnitureRows = BuildRows(_filteredFurnishings, f => f.Category);
        _furnitureGridCols = -1;
    }

    private void ApplyGroupFilter()
    {
        var groups = GameDataProvider.Instance.PathDatabase.SharedGroups.Paths;
        _filteredGroups = [.. groups.Where(g => string.IsNullOrWhiteSpace(_groupSearch) || MatchesSearch(g, _groupSearch))
            .OrderBy(g => g.Expansion).ThenBy(g => g.Path, StringComparer.Ordinal)];
        _groupRows = BuildRows(_filteredGroups, g => g.Expansion);
    }

    private void ApplyModelFilter()
    {
        var items = _allModels.AsEnumerable();

        if(_selectedModelExpansions.Count > 0) items = items.Where(m => _selectedModelExpansions.Contains(m.Expansion));
        if(_selectedModelSubtypes.Count > 0) items = items.Where(m => _selectedModelSubtypes.Contains(m.Subtype));
        if(_selectedModelAssets.Count > 0) items = items.Where(m => _selectedModelAssets.Contains(m.AssetType));
        if(!string.IsNullOrWhiteSpace(_modelSearch))
            items = items.Where(m => MatchesSearch(m, _modelSearch));

        _filteredModels = [.. items];
        _modelRows = BuildRows(_filteredModels, m => m.AssetType);
    }
    private static List<GamePathInfo> LoadDualBoundVfx(IEnumerable<GamePathInfo> catalog)
    {
        // Keep client availability and the same sort order as the full catalog.
        return [.. catalog.Where(entry => DualBoundVfx.Contains(entry.Path))];
    }

    private void ApplyVfxFilter()
    {
        var items = VfxSource.AsEnumerable();

        if(_selectedVfxExpansions.Count > 0) items = items.Where(m => _selectedVfxExpansions.Contains(m.Expansion));
        if(_selectedVfxAssets.Count > 0) items = items.Where(m => _selectedVfxAssets.Contains(m.AssetType));
        if(!string.IsNullOrWhiteSpace(_vfxSearch))
            items = items.Where(m => MatchesSearch(m, _vfxSearch));

        _filteredVfx = [.. items];
        _vfxRows = BuildRows(_filteredVfx, m => m.AssetType);
    }

    //

    private static List<ListRowRef> BuildRows<T>(List<T> items, Func<T, string> category)
    {
        var rows = new List<ListRowRef>(items.Count + 64);
        string? last = null;
        for(int i = 0; i < items.Count; i++)
        {
            var cat = category(items[i]);
            if(cat != last)
            {
                rows.Add(new ListRowRef(-1, cat));
                last = cat;
            }
            rows.Add(new ListRowRef(i, null));
        }
        return rows;
    }
    private static List<FurnitureGridRow> BuildFurnitureGridRows(List<FurnitureDatabase.FurnitureInfo> items, int numCols)
    {
        var rows = new List<FurnitureGridRow>();
        int i = 0;
        while(i < items.Count)
        {
            var cat = items[i].Category;
            rows.Add(new FurnitureGridRow(cat, 0, 0));

            int start = i;
            while(i < items.Count && items[i].Category == cat)
                i++;

            for(int s = start; s < i; s += numCols)
                rows.Add(new FurnitureGridRow(null, s, Math.Min(numCols, i - s)));
        }
        return rows;
    }

    //

    private async void LoadPathsAsync()
    {
        if(_pathsLoading) return;
        _pathsLoading = true;
        _pathsError = string.Empty;

        try
        {
            var pathDatabase = GameDataProvider.Instance.PathDatabase;

            await Task.Run(() =>
            {
                AvfxTimeline.WarmUp();
                _allModels = [.. pathDatabase.Models.Paths
                    .OrderBy(m => m.AssetType)
                    .ThenBy(m => m.DisplayName)];
                _allVfx = [.. pathDatabase.Vfx.Paths
                    .OrderBy(m => m.AssetType)
                    .ThenBy(m => m.DisplayName)];
                _dualBoundVfx = LoadDualBoundVfx(_allVfx);

                _modelExpansionOptions = [.. _allModels.Select(m => m.Expansion).Distinct().Order()];
                _modelSubtypeOptions = [.. _allModels.Select(m => m.Subtype).Distinct().Order()];
                _modelAssetOptions = [.. _allModels.Select(m => m.AssetType).Distinct().Order()];
                _vfxExpansionOptions = [.. _allVfx.Select(m => m.Expansion).Distinct().Order()];
                _vfxAssetOptions = [.. _allVfx.Select(m => m.AssetType).Distinct().Order()];
            });

            ApplyGroupFilter();
            _pathsLoaded = true;
            ApplyModelFilter();
            ApplyVfxFilter();
        }
        catch(Exception e)
        {
            _pathsError = $"Error: {e.Message}";
            Brio.Log.Error(e, "Failed to load paths catalog");
        }
        finally
        {
            _pathsLoading = false;
        }
    }
    private async void LoadFurnitureAsync()
    {
        _isLoading = true;
        _loaded = true;

        try
        {
            await Task.Run(() =>
            {
                var database = GameDataProvider.Instance.FurnitureDatabase;
                _allFurnishings = [.. database.GetAll()];
                _FurnitureCategoryOptions = [.. database.GetCategories()];
            });

            ApplyFurnishingFilter();
        }
        catch(Exception e)
        {
            Brio.Log.Error(e, "Failed to load furniture catalog");
        }
        finally
        {
            _isLoading = false;
        }
    }

    //

    private void OnGPoseStateChange(bool newState)
    {
        if(!newState)
        {
            _vfxCaster = _vfxReceiver = null;
            StopViewer();
            IsOpen = false;
        }
    }

    public void Dispose()
    {
        _gPoseService.OnGPoseStateChange -= OnGPoseStateChange;
        _previews.Dispose();
        StopViewer();
    }
}

public enum CatalogDisplayMode
{
    Compact, Grid
}
