using Brio.Core;
using Brio.UI.Theming;
using Dalamud.Plugin;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace Brio.Config;

public class ConfigurationService : IDisposable
{

    public const string WorldOfEtheirysRepo = "https://raw.githubusercontent.com/etheirys/worldofetheirys/main/repo.json";
    public const string SeaOfStarsRepo = "https://raw.githubusercontent.com/ottermandias/seaofstars/main/repo.json";
    public const string BrioRepo = "https://raw.githubusercontent.com/lainelaina/brio-nailong/main/repo.json";

    public const string EmoteFavoritesFileName = "EmoteFavorites.json";

    public Configuration Configuration { get; private set; } = null!;

    public HashSet<string> EmoteFavorites => _emoteFavoritesFile.Favorites;

    public HashSet<ushort> FavoriteMounts => _emoteFavoritesFile.FavoriteMounts ??= [];

    public bool HideStartAnimations
    {
        get => _emoteFavoritesFile.HideStartAnimations;
        set => _emoteFavoritesFile.HideStartAnimations = value;
    }

    public bool TwoColumnLayout
    {
        get => _emoteFavoritesFile.TwoColumnLayout;
        set => _emoteFavoritesFile.TwoColumnLayout = value;
    }

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly string _emoteFavoritesPath;
    private EmoteFavoritesFile _emoteFavoritesFile = new();

    public delegate void OnConfigurationChangedDelegate();
    public event OnConfigurationChangedDelegate? OnConfigurationChanged;

    public static ConfigurationService Instance { get; private set; } = null!;

    public string ConfigDirectory => _pluginInterface.ConfigDirectory.FullName;

    public ConfigurationService(IDalamudPluginInterface pluginInterface)
    {
        Instance = this;
        _pluginInterface = pluginInterface;
        _emoteFavoritesPath = Path.Combine(ConfigDirectory, EmoteFavoritesFileName);
        Configuration = _pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        LoadEmoteFavorites();

        ThemeManager.SetThemeByName(Configuration.Appearance.Theme);
    }

    public void SaveEmoteFavorites()
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            File.WriteAllText(_emoteFavoritesPath, JsonSerializer.Serialize(_emoteFavoritesFile), Encoding.UTF8);
        }
        catch(Exception ex)
        {
            Brio.Log.Error(ex, "保存情感动作收藏失败");
        }
    }

    private void LoadEmoteFavorites()
    {
        try
        {
            if(File.Exists(_emoteFavoritesPath))
            {
                _emoteFavoritesFile = JsonSerializer.Deserialize<EmoteFavoritesFile>(File.ReadAllText(_emoteFavoritesPath, Encoding.UTF8));
                _emoteFavoritesFile.Favorites ??= [];
                return;
            }

            _emoteFavoritesFile = new EmoteFavoritesFile
            {
                Favorites = new HashSet<string>(Configuration.Emote.Favorites ?? [])
            };
            SaveEmoteFavorites();
            if(File.Exists(_emoteFavoritesPath) && EmoteFavorites.Count > 0)
                Brio.Log.Information($"已将 {EmoteFavorites.Count} 条情感动作收藏迁移到 {EmoteFavoritesFileName}");
        }
        catch(Exception ex)
        {
            _emoteFavoritesFile.Favorites ??= [];
            Brio.Log.Error(ex, "加载情感动作收藏失败");
        }
    }

    public void Save()
    {
        _pluginInterface.SavePluginConfig(Configuration);
    }

    public void ApplyChange(bool save = true)
    {
        if(save)
            Save();

        OnConfigurationChanged?.Invoke();
    }

    public void Reset()
    {
        Configuration = new Configuration();

        ApplyChange();
    }

    public void Dispose()
    {
        Save();
    }

    public static void OpenConfigFolder(IDalamudPluginInterface pluginInterface)
    {
        try
        {
            var path = pluginInterface.ConfigDirectory.FullName;

            if(!System.IO.Directory.Exists(path))
                System.IO.Directory.CreateDirectory(path);

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo()
            {
                FileName = path,
                UseShellExecute = true,
                Verb = "open"
            });
        }
        catch(Exception ex)
        {
            Brio.Log.Error($"Failed to open config folder: {ex}");
        }
    }

#if DEBUG
    private static bool s_isDebug => true;
#else
    private static bool s_isDebug => false;
#endif

    public static readonly string s_version = typeof(Brio).Assembly.GetName().Version?.ToString() ?? "(Unknown Version)";

    public bool IsDebug => s_isDebug || Configuration.ForceDebug;
    public string Version => IsDebug ? "(Debug)" : $"v{s_version}";
    public string CommitHash => GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "未知";

    public bool IsFromTrustedSource => !IsDebug || IsTrustedRepo(_pluginInterface);

    private static bool IsTrustedRepo(IDalamudPluginInterface pi) =>
        pi.SourceRepository?.Trim().ToLowerInvariant() switch
        {
            null => false,
            WorldOfEtheirysRepo => true,
            SeaOfStarsRepo => true,
            BrioRepo => true,
            _ => false,
        };
}
