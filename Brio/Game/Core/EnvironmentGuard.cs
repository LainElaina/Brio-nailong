using System;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Brio.Game.Types;
using Brio.Game.World;
using Dalamud.Plugin.Services;

namespace Brio.Game.Core;

public sealed class EnvironmentGuard
{
    [Flags]
    private enum Section
    {
        None = 0,
        Sky = 1,
        Lighting = 2,
        Stars = 4,
        Fog = 8,
        Clouds = 0x10,
        Rain = 0x20,
        Particles = 0x40,
        Wind = 0x80,
        Weather = 0x100,
        Time = 0x200,
        Override = 0x400
    }

    private readonly record struct Baseline(EnvState Env, EnvironmentOverrideState Override, bool FullOverride, bool WeatherOverrideEnabled, byte WeatherId, bool TimeFrozen, long EorzeaTime);

    private const float FloatEpsilon = 0.001f;

    private const float FloatRelativeEpsilon = 0.0001f;

    private const long EorzeaTimeEpsilon = 30L;

    private const Section AllSections = Section.Sky | Section.Lighting | Section.Stars | Section.Fog | Section.Clouds | Section.Rain | Section.Particles | Section.Wind | Section.Weather | Section.Time;

    private readonly EnvironmentService _environment;

    private readonly TimeService _time;

    private readonly IFramework _framework;

    private Baseline _baseline;

    private bool _hasBaseline;

    private Section _lastChanged;

    private static readonly (Section Section, EnvironmentOverrideState Flag)[] FlagMap = new (Section, EnvironmentOverrideState)[8]
    {
        (Section.Sky, EnvironmentOverrideState.Sky),
        (Section.Lighting, EnvironmentOverrideState.EnvironmentLighting),
        (Section.Stars, EnvironmentOverrideState.Stars),
        (Section.Fog, EnvironmentOverrideState.Fog),
        (Section.Clouds, EnvironmentOverrideState.Clouds),
        (Section.Rain, EnvironmentOverrideState.Rain),
        (Section.Particles, EnvironmentOverrideState.Particles),
        (Section.Wind, EnvironmentOverrideState.Wind)
    };

    public string LastChangedSections { get; private set; } = "无";

    public int RestoreCount { get; private set; }

    public bool Active => _hasBaseline;

    public bool MissingOverrideFlagDetected { get; private set; }

    public EnvironmentGuard(EnvironmentService environmentService, TimeService timeService, IFramework framework)
    {
        _environment = environmentService;
        _time = timeService;
        _framework = framework;
    }

    public unsafe void Capture()
    {
        try
        {
            BrioEnvManager* ptr = BrioEnvManager.Instance();
            if (ptr == null)
            {
                _hasBaseline = false;
                Brio.Log.Warning("[环境守护] 取不到环境管理器（EnvManager.Instance() 为空），本轮不锁定环境");
                return;
            }
            _baseline = new Baseline(ptr->EnvState, _environment.EnvironmentOverrideState, _environment.IsEnvironmentOverride, _environment.WeatherOverrideEnabled, _environment.CurrentWeather.Id, _time.IsTimeFrozen, _time.EorzeaTime);
            _hasBaseline = true;
            RestoreCount = 0;
            MissingOverrideFlagDetected = false;
            _lastChanged = Section.None;
            LastChangedSections = "无";
        }
        catch (Exception exception)
        {
            _hasBaseline = false;
            Brio.Log.Error(exception, "[环境守护] 记录基准失败，本轮不锁定环境（拍摄继续）");
        }
    }

    public unsafe bool VerifyAndRestore()
    {
        if (!_hasBaseline)
        {
            return false;
        }
        try
        {
            BrioEnvManager* ptr = BrioEnvManager.Instance();
            if (ptr == null)
            {
                return false;
            }
            Section section = DetectChanges(ptr);
            if (section == Section.None)
            {
                return false;
            }
            ApplyBaseline(ptr, section);
            RestoreCount++;
            _lastChanged = section;
            LastChangedSections = SectionNames(section);
            if (!IsCoveredByOverride(section))
            {
                MissingOverrideFlagDetected = true;
                Brio.Log.Warning($"[环境守护] 已写回 {SectionNames(section)}，但基准里没有对应的覆盖标志（EnvironmentOverrideState={_baseline.Override}，IsEnvironmentOverride={_baseline.FullOverride}）→ " + "游戏可能再次覆盖；如果要长期钉住，先在「环境光 / 环境 / 时间与天气」面板里锁定对应属性");
            }
            return true;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 比对/写回环境失败（拍摄继续）");
            return false;
        }
    }

    public unsafe void Restore()
    {
        if (!_hasBaseline)
        {
            return;
        }
        try
        {
            BrioEnvManager* ptr = BrioEnvManager.Instance();
            if (ptr != null)
            {
                ApplyBaseline(ptr, LockedSections());
                _lastChanged = LockedSections();
                LastChangedSections = SectionNames(_lastChanged);
            }
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 收尾恢复环境失败（拍摄已结束）");
        }
    }

    public unsafe string Describe()
    {
        try
        {
            if (!_hasBaseline)
            {
                return "未记录基准";
            }
            BrioEnvManager* ptr = BrioEnvManager.Instance();
            StringBuilder stringBuilder = new StringBuilder(384);
            stringBuilder.Append("基准[").Append(DescribeState(_baseline.Env, _baseline.WeatherId, _baseline.EorzeaTime, _baseline.TimeFrozen));
            stringBuilder.Append(" 覆盖=").Append(_baseline.Override);
            stringBuilder.Append(" 全量覆盖=").Append(_baseline.FullOverride);
            stringBuilder.Append(" 天气钩子=").Append(_baseline.WeatherOverrideEnabled).Append(']');
            if (ptr != null)
            {
                stringBuilder.Append(" 当前[").Append(DescribeState(ptr->EnvState, _environment.CurrentWeather.Id, _time.EorzeaTime, _time.IsTimeFrozen));
                stringBuilder.Append(" 覆盖=").Append(_environment.EnvironmentOverrideState);
                stringBuilder.Append(" 天气钩子=").Append(_environment.WeatherOverrideEnabled).Append(']');
            }
            else
            {
                stringBuilder.Append(" 当前[环境管理器不可用]");
            }
            stringBuilder.Append(" 已恢复=").Append(RestoreCount).Append("次");
            if (_lastChanged != Section.None)
            {
                stringBuilder.Append(" 最近变化=").Append(LastChangedSections);
            }
            if (MissingOverrideFlagDetected)
            {
                stringBuilder.Append("（存在缺少覆盖标志的分量）");
            }
            return stringBuilder.ToString();
        }
        catch (Exception ex)
        {
            return "诊断摘要生成失败：" + ex.Message;
        }
    }

    public async Task CaptureAsync()
    {
        try
        {
            if (_framework.IsInFrameworkUpdateThread)
            {
                Capture();
                return;
            }
            await _framework.RunOnFrameworkThread(() =>
            {
                Capture();
            });
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 切线程记录基准失败（拍摄继续）");
        }
    }

    public async Task<bool> VerifyAndRestoreAsync()
    {
        try
        {
            if (_framework.IsInFrameworkUpdateThread)
            {
                return VerifyAndRestore();
            }
            bool restored = false;
            await _framework.RunOnFrameworkThread(() =>
            {
                restored = VerifyAndRestore();
            });
            return restored;
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 切线程比对/写回环境失败（拍摄继续）");
            return false;
        }
    }

    public async Task RestoreAsync()
    {
        try
        {
            if (_framework.IsInFrameworkUpdateThread)
            {
                Restore();
                return;
            }
            await _framework.RunOnFrameworkThread(() =>
            {
                Restore();
            });
        }
        catch (Exception exception)
        {
            Brio.Log.Error(exception, "[环境守护] 切线程收尾恢复失败");
        }
    }

    public async Task<string> DescribeAsync()
    {
        try
        {
            if (_framework.IsInFrameworkUpdateThread)
            {
                return Describe();
            }
            string text = string.Empty;
            await _framework.RunOnFrameworkThread(() =>
            {
                text = Describe();
            });
            return text;
        }
        catch (Exception ex)
        {
            return "诊断摘要生成失败：" + ex.Message;
        }
    }

    private unsafe Section DetectChanges(BrioEnvManager* env)
    {
        EnvState* num = &env->EnvState;
        EnvState env2 = _baseline.Env;
        Section section = Section.None;
        if (num->SkyTextureID != env2.SkyTextureID)
        {
            section |= Section.Sky;
        }
        if (!IsSameLighting(in num->EnvironmentLighting, in env2.EnvironmentLighting))
        {
            section |= Section.Lighting;
        }
        if (!IsSameStars(in num->Stars, in env2.Stars))
        {
            section |= Section.Stars;
        }
        if (!IsSameFog(in num->Fog, in env2.Fog))
        {
            section |= Section.Fog;
        }
        if (!IsSameClouds(in num->Clouds, in env2.Clouds))
        {
            section |= Section.Clouds;
        }
        if (!IsSameRain(in num->Rain, in env2.Rain))
        {
            section |= Section.Rain;
        }
        if (!IsSameParticles(in num->Particles, in env2.Particles))
        {
            section |= Section.Particles;
        }
        if (!IsSameWind(in num->Wind, in env2.Wind))
        {
            section |= Section.Wind;
        }
        if (_environment.CurrentWeather.Id != _baseline.WeatherId || _environment.WeatherOverrideEnabled != _baseline.WeatherOverrideEnabled)
        {
            section |= Section.Weather;
        }
        if (_baseline.TimeFrozen && (!_time.IsTimeFrozen || Math.Abs(_time.EorzeaTime - _baseline.EorzeaTime) > 30))
        {
            section |= Section.Time;
        }
        if (_environment.EnvironmentOverrideState != _baseline.Override || _environment.IsEnvironmentOverride != _baseline.FullOverride)
        {
            section |= Section.Override;
        }
        return section;
    }

    private unsafe void ApplyBaseline(BrioEnvManager* env, Section sections)
    {
        EnvState env2 = _baseline.Env;
        if (sections.HasFlag(Section.Sky))
        {
            env->EnvState.SkyTextureID = env2.SkyTextureID;
        }
        if (sections.HasFlag(Section.Lighting))
        {
            env->EnvState.EnvironmentLighting = env2.EnvironmentLighting;
        }
        if (sections.HasFlag(Section.Stars))
        {
            env->EnvState.Stars = env2.Stars;
        }
        if (sections.HasFlag(Section.Fog))
        {
            env->EnvState.Fog = env2.Fog;
        }
        if (sections.HasFlag(Section.Clouds))
        {
            env->EnvState.Clouds = env2.Clouds;
        }
        if (sections.HasFlag(Section.Rain))
        {
            env->EnvState.Rain = env2.Rain;
        }
        if (sections.HasFlag(Section.Particles))
        {
            env->EnvState.Particles = env2.Particles;
        }
        if (sections.HasFlag(Section.Wind))
        {
            env->EnvState.Wind = env2.Wind;
        }
        if (_environment.EnvironmentOverrideState != _baseline.Override)
        {
            _environment.EnvironmentOverrideState = _baseline.Override;
        }
        if (_environment.IsEnvironmentOverride != _baseline.FullOverride)
        {
            _environment.IsEnvironmentOverride = _baseline.FullOverride;
        }
        if (sections.HasFlag(Section.Weather))
        {
            if (_environment.CurrentWeather.Id != _baseline.WeatherId)
            {
                _environment.CurrentWeather = new WeatherId(_baseline.WeatherId);
            }
            if (_environment.WeatherOverrideEnabled != _baseline.WeatherOverrideEnabled)
            {
                _environment.WeatherOverrideEnabled = _baseline.WeatherOverrideEnabled;
            }
        }
        if (sections.HasFlag(Section.Time))
        {
            if (!_time.IsTimeFrozen || Math.Abs(_time.EorzeaTime - _baseline.EorzeaTime) > 30)
            {
                _time.EorzeaTime = _baseline.EorzeaTime;
            }
            if (_time.IsTimeFrozen != _baseline.TimeFrozen)
            {
                _time.IsTimeFrozen = _baseline.TimeFrozen;
            }
        }
    }

    private Section LockedSections()
    {
        Section section = Section.Weather;
        if (_baseline.FullOverride)
        {
            return Section.Sky | Section.Lighting | Section.Stars | Section.Fog | Section.Clouds | Section.Rain | Section.Particles | Section.Wind | Section.Weather | Section.Time;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Sky))
        {
            section |= Section.Sky;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.EnvironmentLighting))
        {
            section |= Section.Lighting;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Stars))
        {
            section |= Section.Stars;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Fog))
        {
            section |= Section.Fog;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Clouds))
        {
            section |= Section.Clouds;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Rain))
        {
            section |= Section.Rain;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Particles))
        {
            section |= Section.Particles;
        }
        if (_baseline.Override.HasFlag(EnvironmentOverrideState.Wind))
        {
            section |= Section.Wind;
        }
        if (_baseline.TimeFrozen)
        {
            section |= Section.Time;
        }
        return section;
    }

    private bool IsCoveredByOverride(Section sections)
    {
        if (_baseline.FullOverride)
        {
            return true;
        }
        sections &= ~Section.Override;
        if (sections == Section.None)
        {
            return true;
        }
        (Section, EnvironmentOverrideState)[] flagMap = FlagMap;
        for (int i = 0; i < flagMap.Length; i++)
        {
            var (section, environmentOverrideState) = flagMap[i];
            if (sections.HasFlag(section) && !_baseline.Override.HasFlag(environmentOverrideState))
            {
                return false;
            }
        }
        if (sections.HasFlag(Section.Weather) && !_baseline.WeatherOverrideEnabled)
        {
            return false;
        }
        if (sections.HasFlag(Section.Time) && !_baseline.TimeFrozen)
        {
            return false;
        }
        return true;
    }

    private static string SectionNames(Section sections)
    {
        if (sections == Section.None)
        {
            return "无";
        }
        StringBuilder stringBuilder = new StringBuilder(64);
        (Section, string)[] array = new (Section, string)[11]
        {
            (Section.Sky, "天空"),
            (Section.Lighting, "环境光"),
            (Section.Stars, "星空"),
            (Section.Fog, "雾/太阳可见度"),
            (Section.Clouds, "云"),
            (Section.Rain, "雨"),
            (Section.Particles, "粒子"),
            (Section.Wind, "风"),
            (Section.Weather, "天气"),
            (Section.Time, "时间"),
            (Section.Override, "覆盖标志")
        };
        for (int i = 0; i < array.Length; i++)
        {
            var (section, value) = array[i];
            if (sections.HasFlag(section))
            {
                if (stringBuilder.Length > 0)
                {
                    stringBuilder.Append('+');
                }
                stringBuilder.Append(value);
            }
        }
        return stringBuilder.ToString();
    }

    private static string DescribeState(EnvState state, byte weatherId, long eorzeaTime, bool timeFrozen)
    {
        StringBuilder stringBuilder = new StringBuilder(192);
        stringBuilder.Append("天空ID=").Append(state.SkyTextureID);
        stringBuilder.Append(" 粒子(ID=").Append(state.Particles.TextureId).Append(",强度=")
            .Append(F(state.Particles.Intensity))
            .Append(",大小=")
            .Append(F(state.Particles.Size))
            .Append(",颜色=")
            .Append(V4(state.Particles.Color))
            .Append(')');
        stringBuilder.Append(" 雾(颜色=").Append(V4(state.Fog.Color)).Append(",天空不透明度=")
            .Append(F(state.Fog.SkyOpacity))
            .Append(",太阳可见度=")
            .Append(F(state.Fog.SunVisibility))
            .Append(')');
        stringBuilder.Append(" 云(纹理=").Append(state.Clouds.CloudTexture).Append(')');
        stringBuilder.Append(" 天气=").Append(weatherId);
        stringBuilder.Append(" 艾欧泽亚时间=").Append(eorzeaTime);
        if (timeFrozen)
        {
            int num = (int)((float)(eorzeaTime % 2764800 % 86400) / 60f);
            StringBuilder stringBuilder2 = stringBuilder.Append("(冻结 ");
            StringBuilder.AppendInterpolatedStringHandler handler = new StringBuilder.AppendInterpolatedStringHandler(1, 2, stringBuilder2);
            handler.AppendFormatted(num / 60, "D2");
            handler.AppendLiteral(":");
            handler.AppendFormatted(num % 60, "D2");
            stringBuilder2.Append(ref handler).Append(')');
        }
        return stringBuilder.ToString();
    }

    private static string F(float value)
    {
        return value.ToString("F3");
    }

    private static string V4(Vector4 value)
    {
        return $"({value.X:F3},{value.Y:F3},{value.Z:F3},{value.W:F3})";
    }

    private static bool Near(float a, float b)
    {
        if (a.Equals(b))
        {
            return true;
        }
        if (float.IsNaN(a) && float.IsNaN(b))
        {
            return true;
        }
        if (!float.IsFinite(a) || !float.IsFinite(b))
        {
            return false;
        }
        float num = MathF.Abs(a - b);
        if (num <= 0.001f)
        {
            return true;
        }
        return num <= MathF.Max(MathF.Abs(a), MathF.Abs(b)) * 0.0001f;
    }

    private static bool Near(Vector3 a, Vector3 b)
    {
        if (Near(a.X, b.X) && Near(a.Y, b.Y))
        {
            return Near(a.Z, b.Z);
        }
        return false;
    }

    private static bool Near(Vector4 a, Vector4 b)
    {
        if (Near(a.X, b.X) && Near(a.Y, b.Y) && Near(a.Z, b.Z))
        {
            return Near(a.W, b.W);
        }
        return false;
    }

    private static bool IsSameLighting(in EnvLighting a, in EnvLighting b)
    {
        if (Near(a.SunlightColor, b.SunlightColor) && Near(a.MoonlightColor, b.MoonlightColor) && Near(a.AmbientColor, b.AmbientColor) && Near(a.Unknown1, b.Unknown1) && Near(a.AmbientSaturation, b.AmbientSaturation) && Near(a.AmbientTemperature, b.AmbientTemperature) && Near(a.Unknown2, b.Unknown2) && Near(a.LightDistance, b.LightDistance))
        {
            return Near(a.Unknown4, b.Unknown4);
        }
        return false;
    }

    private static bool IsSameStars(in EnvStars a, in EnvStars b)
    {
        if (Near(a.ConstellationIntensity, b.ConstellationIntensity) && Near(a.ConstellationCount, b.ConstellationCount) && Near(a.StarCount, b.StarCount) && Near(a.GalaxyIntensity, b.GalaxyIntensity) && Near(a.StarIntensity, b.StarIntensity) && Near(a.MoonColor, b.MoonColor))
        {
            return Near(a.MoonBrightness, b.MoonBrightness);
        }
        return false;
    }

    private static bool IsSameFog(in EnvFog a, in EnvFog b)
    {
        if (Near(a.Color, b.Color) && Near(a.Distance, b.Distance) && Near(a.Thickness, b.Thickness) && Near(a.SkySmoothness, b.SkySmoothness) && Near(a.SkyOpacity, b.SkyOpacity) && Near(a.FogOpacity, b.FogOpacity))
        {
            return Near(a.SunVisibility, b.SunVisibility);
        }
        return false;
    }

    private static bool IsSameClouds(in EnvClouds a, in EnvClouds b)
    {
        if (Near(a.CloudColor1, b.CloudColor1) && Near(a.CloudColor2, b.CloudColor2) && Near(a.ShadowStop, b.ShadowStop) && Near(a.CloudHeight, b.CloudHeight) && a.CloudTexture == b.CloudTexture)
        {
            return a.CloudSideTexture == b.CloudSideTexture;
        }
        return false;
    }

    private static bool IsSameRain(in EnvRain a, in EnvRain b)
    {
        if (Near(a.Raindrops, b.Raindrops) && Near(a.Intensity, b.Intensity) && Near(a.Weight, b.Weight) && Near(a.Scatter, b.Scatter) && Near(a.Unknown1, b.Unknown1) && Near(a.Size, b.Size) && Near(a.Color, b.Color) && Near(a.Unknown2, b.Unknown2) && Near(a.Unknown3, b.Unknown3))
        {
            return a.Unknown4 == b.Unknown4;
        }
        return false;
    }

    private static bool IsSameParticles(in EnvParticles a, in EnvParticles b)
    {
        if (Near(a.Unknown1, b.Unknown1) && Near(a.Intensity, b.Intensity) && Near(a.Weight, b.Weight) && Near(a.Spread, b.Spread) && Near(a.Speed, b.Speed) && Near(a.Size, b.Size) && Near(a.Color, b.Color) && Near(a.Glow, b.Glow) && Near(a.Spin, b.Spin))
        {
            return a.TextureId == b.TextureId;
        }
        return false;
    }

    private static bool IsSameWind(in EnvWind a, in EnvWind b)
    {
        if (Near(a.Direction, b.Direction) && Near(a.Angle, b.Angle))
        {
            return Near(a.Speed, b.Speed);
        }
        return false;
    }
}
