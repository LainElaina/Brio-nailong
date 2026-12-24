using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Brio.Services;

// The WebGL renderer and SqPack reader live outside the game. Only the UI thread
// swaps the displayed texture, and at most one snapshot is requested at a time.
internal sealed class FViewerPreview : IDisposable
{
    private readonly ITextureProvider textures;
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<string> commands = Channel.CreateUnbounded<string>();
    private readonly object sync = new();
    private IDalamudTextureWrap? next;
    private int selected, loaded;
    private long nextFrame;
    private bool ready, disposed, finished, paused;
    private bool refresh;
    private string? view;
    private volatile string status = "正在启动 Windows 播放器，首次使用需下载约 1.9 MB";
    public string Status => status;
    public string? HelpUrl { get; private set; }
    public string? HelpLabel { get; private set; }
    public string Diagnostic { get; private set; } = "";
    private volatile bool failed;
    public bool Failed => failed;
    public IDalamudTextureWrap? Image { get; private set; }
    public string? Current { get; private set; }

    public FViewerPreview(ITextureProvider textures, string sqpack)
    {
        this.textures = textures;
        _ = Task.Run(() => Run(sqpack));
    }

    public void Select(string path)
    {
        if (path == Current || !path.EndsWith(".avfx", StringComparison.OrdinalIgnoreCase)
            || path.Contains('\n') || path.Contains('\r')) return;
        lock (sync)
        {
            Current = path;
            paused = false;
            selected++;
            next?.Dispose();
            next = null;
            Image?.Dispose();
            Image = null;
            nextFrame = 0;
            if (ready) Open();
        }
    }

    private void Open()
    {
        status = "读取本机 AVFX 和贴图…";
        commands.Writer.TryWrite($"open {selected} {Current}");
        if (paused) commands.Writer.TryWrite("pause");
    }

    public void Send(string command)
    {
        lock (sync)
        {
            if (command.StartsWith("view ")) view = command;
            else paused = command == "pause";
            refresh = true;
            if (ready) commands.Writer.TryWrite(command);
        }
    }

    public void Update()
    {
        lock (sync)
        {
            if (!ready || selected == 0 || loaded != selected) return;
            if (next != null)
            {
                Image?.Dispose();
                Image = next;
                next = null;
                nextFrame = Environment.TickCount64 + 60;
            }
            var now = Environment.TickCount64;
            if (now >= nextFrame && (!paused || Image == null || refresh))
            {
                refresh = false;
                nextFrame = now + 2500; // retry if the renderer drops a request
                commands.Writer.TryWrite($"frame {selected}");
            }
        }
    }

    private static string FindLumina()
    {
        var loaded = typeof(Lumina.GameData).Assembly.Location;
        if (Path.IsPathFullyQualified(loaded) && File.Exists(loaded)) return loaded;
        var hooks = Path.GetDirectoryName(typeof(Dalamud.Plugin.IDalamudPluginInterface).Assembly.Location);
        if (!string.IsNullOrEmpty(hooks) && File.Exists(Path.Combine(hooks, "Lumina.dll")))
            return Path.Combine(hooks, "Lumina.dll");
        var cn = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "XIVLauncherCN", "addon", "Hooks", "dev", "Lumina.dll");
        if (File.Exists(cn)) return cn;
        throw new FileNotFoundException("未找到卫月的 Lumina.dll。请通过国服启动器更新卫月并重新启动游戏。");
    }

    private static string FindHost()
    {
        var root = Brio.PluginDirectory;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new DirectoryNotFoundException("卫月未提供插件安装位置。请在插件管理器停用并重新启用 Brio。");
        var folder = Path.Combine(root, "tools", "fviewer");
        foreach (var name in new[] { "FViewerHost.exe", "FViewerHost.dll", "FViewerHost.deps.json",
            "FViewerHost.runtimeconfig.json", "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.WinForms.dll",
            "runtimes/win-x64/native/WebView2Loader.dll" })
            if (!File.Exists(Path.Combine(folder, name)))
                throw new FileNotFoundException($"缺少 tools/fviewer/{name}。请在卫月重新安装奶龙版，或完整解压安装包。");
        return Path.Combine(folder, "FViewerHost.exe");
    }

    private void ReportFailure(Exception ex)
    {
        var detail = ex.Message.Trim();
        var text = ex switch
        {
            FileNotFoundException or DirectoryNotFoundException => detail,
            TimeoutException => "播放器启动超时。请检查网络后重试。",
            UnauthorizedAccessException => "无法访问播放器文件。请检查插件目录权限。",
            _ when detail.StartsWith("WEBVIEW:") => "未检测到 WebView2 运行时。请从微软安装后重试。",
            _ when detail.StartsWith("DOTNET:") => "请安装 .NET 10 桌面运行时 Windows x64，然后重试。",
            _ when detail.StartsWith("DOWNLOAD:") => "无法从 GitHub 获取或校验播放器。请检查网络后重试。",
            _ when detail.StartsWith("CACHE:") => "无法写入播放器缓存。请检查当前用户的本地应用数据目录权限。",
            _ when detail.Contains("WebGL", StringComparison.OrdinalIgnoreCase) => "WebGL 初始化失败。请检查显卡驱动及硬件加速。",
            _ => "播放器启动或运行失败。请先重试，仍失败时复制诊断信息。"
        };
        if (detail.StartsWith("WEBVIEW:"))
        {
            HelpLabel = "下载 WebView2";
            HelpUrl = "https://developer.microsoft.com/zh-cn/microsoft-edge/webview2/";
        }
        else if (detail.StartsWith("DOTNET:"))
        {
            HelpLabel = "下载桌面运行时";
            HelpUrl = "https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0";
        }
        else
        {
            HelpLabel = "查看修复说明";
            HelpUrl = "https://github.com/LainElaina/Brio-nailong#fviewer-help";
        }
        status = text;
        Diagnostic = $"Brio {typeof(Brio).Assembly.GetName().Version} · FViewer\n{text}\n{ex.GetType().Name} · {detail.Split('\n')[0]}";
        failed = true;
    }

    private async Task Run(string sqpack)
    {
        var token = stop.Token;
        try
        {
            var exe = FindHost();
            if (!Directory.Exists(sqpack))
                throw new DirectoryNotFoundException("找不到游戏 sqpack 目录，请检查国服启动器的游戏路径。");
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = new UTF8Encoding(false)
            };
            start.ArgumentList.Add("--pipe");
            start.ArgumentList.Add(sqpack);
            start.ArgumentList.Add(FindLumina());
            start.Environment["DOTNET_DISABLE_GUI_ERRORS"] = "1";
            var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet");
            var desktop = Path.Combine(local, "shared", "Microsoft.WindowsDesktop.App");
            if (Directory.Exists(desktop) && Directory.GetDirectories(desktop, "10.*").Length > 0)
                start.Environment["DOTNET_ROOT_X64"] = local;
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 FViewer");
            var errors = process.StandardError.ReadToEndAsync();
            var writer = WriteCommands(process, token);
            try
            {
                var first = await process.StandardOutput.ReadLineAsync(token).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(45), token).ConfigureAwait(false);
                if (first != null && first != "ready") throw new InvalidDataException(first);
                if (first != null) await Receive(first, token);
                while (await process.StandardOutput.ReadLineAsync(token).ConfigureAwait(false) is { } line)
                    await Receive(line, token).ConfigureAwait(false);
                var message = (await errors).Trim();
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(3), token);
                if (process.ExitCode is unchecked((int)0x80008096) or unchecked((int)0x80008083) ||
                    message.Contains("Microsoft.WindowsDesktop.App", StringComparison.OrdinalIgnoreCase))
                    message = "DOTNET:" + message;
                throw new InvalidOperationException(message.Length == 0 ? "播放器已退出" : message);
            }
            finally
            {
                commands.Writer.TryComplete();
                try { await writer; } catch (Exception) { }
                process.StandardInput.Close();
                if (!process.WaitForExit(1500)) process.Kill(true);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            lock (sync)
            {
                ready = false;
                ReportFailure(ex);
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally
        {
            lock (sync)
            {
                finished = true;
                stop.Dispose();
            }
        }
    }

    private async Task WriteCommands(Process process, CancellationToken token)
    {
        await foreach (var command in commands.Reader.ReadAllAsync(token))
            await process.StandardInput.WriteLineAsync(command.AsMemory(), token);
    }

    private async Task Receive(string line, CancellationToken token)
    {
        if (line == "ready")
        {
            lock (sync)
            {
                ready = true;
                if (view != null) commands.Writer.TryWrite(view);
                if (Current != null) Open();
            }
            return;
        }
        var fields = line.Split(' ', 3);
        if (fields.Length != 3 || !int.TryParse(fields[1], out var id)) return;
        lock (sync)
        {
            if (id != selected && id != 0) return;
            switch (fields[0])
            {
                case "loaded":
                    loaded = id;
                    status = fields[2] == "0" ? "本机实时渲染 · 模拟人偶" : $"缺少 {fields[2]} 项资源，画面可能不完整";
                    return;
                case "error":
                    loaded = 0;
                    status = "无法预览 · " + fields[2];
                    return;
                case "frame" when id == loaded: break;
                default: return;
            }
        }
        var image = await textures.CreateFromImageAsync(Convert.FromBase64String(fields[2]), "FViewer", token);
        lock (sync)
        {
            if (disposed || id != selected || next != null) image.Dispose();
            else next = image;
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            next?.Dispose();
            Image?.Dispose();
            if (!finished) stop.Cancel();
        }
    }
}
