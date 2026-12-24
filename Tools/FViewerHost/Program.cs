using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Lumina;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FViewerHost;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length is not (3 or 4) || args[0] is not ("--pipe" or "--view")) return 2;
        Console.OutputEncoding = new UTF8Encoding(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var dalamud = Path.GetDirectoryName(Path.GetFullPath(args[2]))!;
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            name.Name is "Lumina" or "Microsoft.Extensions.ObjectPool" or "BCnEncoder" or "CommunityToolkit.HighPerformance"
                ? ctx.LoadFromAssemblyPath(Path.Combine(dalamud, name.Name + ".dll")) : null;
        try
        {
            ApplicationConfiguration.Initialize();
            using var viewer = new Viewer(args[1], args[0] == "--pipe", args.ElementAtOrDefault(3));
            Application.Run(viewer);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}

internal sealed class Viewer : Form
{
    private const string Origin = "https://brio.invalid/";
    private const string Hash = "8AF6014D4680FBF54363579DB3C8C1C797B1A20380BDA02012ECEB99C8F226AE";
    private const string Url = "https://raw.githubusercontent.com/Croakieee/FViewer/9b41c4b5336bd1aed70308d1447d1c8b6bf38d4e/ffxiv-docs/player/avfx-player.iife.js";
    private readonly string cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrioNailong", "FViewer");
    private readonly WebView2 web = new() { Dock = DockStyle.Fill };
    private readonly GameData game;
    private readonly bool pipe;
    private readonly string? initial;
    private byte[] script = [];
    private readonly CancellationTokenSource stop = new();

    public Viewer(string sqpack, bool pipe, string? initial)
    {
        this.pipe = pipe;
        this.initial = initial;
        game = new GameData(sqpack);
        Text = "Brio · FViewer";
        ClientSize = new Size(640, 640);
        Controls.Add(web);
        if (pipe)
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-20000, -20000);
            ClientSize = new Size(320, 320);
        }
        Shown += Start;
        FormClosed += (_, _) => { stop.Cancel(); web.Dispose(); game.Dispose(); stop.Dispose(); };
    }

    private async Task<byte[]> GetPlayer(CancellationToken token)
    {
        Directory.CreateDirectory(cache);
        var file = Path.Combine(cache, Hash + ".js");
        if (File.Exists(file) && new FileInfo(file).Length == 1870219)
        {
            var saved = await File.ReadAllBytesAsync(file, token);
            if (Convert.ToHexString(SHA256.HashData(saved)) == Hash) return saved;
        }
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 2_000_000 };
        var bytes = await http.GetByteArrayAsync(Url, token);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Hash)
            throw new InvalidDataException("FViewer 播放器校验失败");
        await File.WriteAllBytesAsync(file, bytes, token);
        return bytes;
    }

    private async void Start(object? sender, EventArgs e)
    {
        try
        {
            var token = stop.Token;
            if (pipe) _ = Task.Run(ReadCommands);
            script = await GetPlayer(token);
            var options = new CoreWebView2EnvironmentOptions("--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows --mute-audio");
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(cache, "WebView2"), options);
            token.ThrowIfCancellationRequested();
            await web.EnsureCoreWebView2Async(env);
            token.ThrowIfCancellationRequested();
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = core.Settings.AreDefaultContextMenusEnabled = core.Settings.AreHostObjectsAllowed = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.IsMuted = true;
            core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            core.NavigationStarting += (_, a) => a.Cancel = a.Uri != Origin;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += Serve;
            core.ProcessFailed += (_, a) => { Console.Error.WriteLine(a.ProcessFailedKind); Close(); };
            core.WebMessageReceived += (_, a) =>
            {
                if (a.Source != Origin) return;
                var message = a.TryGetWebMessageAsString();
                if (message == "ready" && !pipe)
                    core.PostWebMessageAsString("open 1 " + initial);
                else if (pipe) Console.WriteLine(message);
                else Text = "Brio · FViewer · " + message;
            };
            core.Navigate(Origin);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            var prefix = ex switch
            {
                WebView2RuntimeNotFoundException => "WEBVIEW:",
                UnauthorizedAccessException => "CACHE:",
                HttpRequestException or TaskCanceledException or InvalidDataException => "DOWNLOAD:",
                _ => ""
            };
            Console.Error.WriteLine(prefix + ex.Message);
            Close();
        }
    }

    // All URLs are intercepted. Never translate a resource path to a Windows filename.
    private void Serve(object? sender, CoreWebView2WebResourceRequestedEventArgs a)
    {
        var url = a.Request.Uri;
        Stream? stream = null;
        var mime = "application/octet-stream";
        if (url.StartsWith(Origin, StringComparison.Ordinal) && a.Request.Method == "GET")
        {
            var path = url[Origin.Length..];
            if (path is "" or "bridge.js")
            {
                mime = path == "" ? "text/html; charset=utf-8" : "text/javascript";
                stream = typeof(Viewer).Assembly.GetManifestResourceStream("FViewerHost." + (path == "" ? "index.html" : path));
            }
            else if (path == "player.js")
            {
                mime = "text/javascript";
                stream = new MemoryStream(script, false);
            }
            else if (path.StartsWith("game/") && path.Length < 300 && !path.Contains("..") &&
                Path.GetExtension(path) is ".avfx" or ".atex" or ".tex" &&
                path.All(c => char.IsAsciiLetterOrDigit(c) || "/_-.~".Contains(c)))
            {
                try
                {
                    if (game.GetFile(path[5..])?.Data is { Length: > 0 and <= 33554432 } file)
                        stream = new MemoryStream(file, false);
                }
                catch (Exception) { /* Missing assets are reported by the player. */ }
            }
        }
        a.Response = web.CoreWebView2.Environment.CreateWebResourceResponse(stream, stream == null ? 404 : 200,
            stream == null ? "Missing" : "OK", "Content-Type: " + mime + "\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'; script-src 'self'; connect-src 'self'; img-src blob: data:; style-src 'unsafe-inline'; worker-src blob:");
    }

    private void ReadCommands()
    {
        try
        {
            while (Console.ReadLine() is { } line)
                BeginInvoke(() => web.CoreWebView2?.PostWebMessageAsString(line));
            BeginInvoke(Close);
        }
        catch (InvalidOperationException) { }
    }
}
