using Brio.Resources;
using Brio.Resources.Extra;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Services;

// Only start requests from an explicit, sustained hover. No credentials, telemetry,
// files written to disk, redirects or bulk crawling of the website.
internal sealed class ModelPreviewService(ITextureProvider textures) : IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        DefaultRequestHeaders = { { "User-Agent", "BrioNailong/0.8.2.2 (+https://github.com/LainElaina/Brio-nailong)" } },
        MaxResponseContentBufferSize = 2 * 1024 * 1024,
        Timeout = TimeSpan.FromSeconds(10)
    };
    private sealed record Entry(IDalamudTextureWrap? Texture, string Status, long Until);
    private readonly Dictionary<string, Entry> _cache = [];
    private readonly Queue<string> _order = [];
    private readonly CancellationTokenSource _stop = new();
    private Task<Entry>? _loading;
    private string _request = "";
    private string _hover = "";
    private long _since;
    private long _blockedUntil;
    private long _lastFrame;
    private readonly Lazy<ModelIconIndex> _icons = new(() => new(GameDataProvider.Instance.ModelDatabase.GetAllGear()));

    public uint LocalIcon(string path) => path.StartsWith("chara/", StringComparison.Ordinal) ? _icons.Value.Lookup(path) : 0;

    public static string? Address(string path, bool duplicate)
    {
        if(!path.EndsWith(".mdl", StringComparison.Ordinal) ||
            !(path.StartsWith("bg/", StringComparison.Ordinal) || path.StartsWith("bgcommon/", StringComparison.Ordinal)) ||
            path.Length > 240 || path.Contains("..", StringComparison.Ordinal) ||
            !path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '/' or '-' or '.')) return null;
        var key = duplicate ? "prev/m~" + path[..^4].Replace('/', '~') : PathData.FileName(path);
        return "https://xiv-preview.top/img/" + key + ".webp";
    }

    public IDalamudTextureWrap? Cached(string path) => _cache.GetValueOrDefault(path)?.Texture;

    public IDalamudTextureWrap? Hover(PathDatabase db, string path, long frame, out string status)
    {
        var now = Environment.TickCount64;
        if(_loading is { IsCompletedSuccessfully: true })
        {
            var entry = _loading.Result;
            _loading = null;
            if(!_cache.ContainsKey(_request)) _order.Enqueue(_request);
            _cache[_request] = entry;
            while(_order.Count > 32)
                if(_cache.Remove(_order.Dequeue(), out var old)) old.Texture?.Dispose();
        }
        if(_hover != path || frame - _lastFrame > 1)
        {
            _hover = path;
            _since = now;
        }
        _lastFrame = frame;
        var icon = LocalIcon(path);
        if(icon != 0)
        {
            status = "国服物品图标 · 同模型可能有多种配色";
            return textures.GetFromGameIcon(icon).GetWrapOrDefault(null);
        }
        if(_cache.TryGetValue(path, out var hit) && now < hit.Until)
        {
            status = hit.Status;
            return hit.Texture;
        }
        if(now < Interlocked.Read(ref _blockedUntil))
        {
            status = "站点限制访问，已暂停请求";
            return null;
        }
        status = "悬停加载 XIV-preview…";
        if(now - _since < 400 || _loading != null) return null;
        var url = Address(path, db.GetPathsByFileName(PathKind.Model, path).Count > 1);
        if(url == null)
        {
            status = "此类模型没有可用的场景预览";
            return null;
        }
        var token = _stop.Token;
        _request = path;
        _loading = Task.Run(() => Fetch(url, token));
        return null;
    }

    private async Task<Entry> Fetch(string url, CancellationToken token)
    {
        try
        {
            using var response = await _http.GetAsync(url, token).ConfigureAwait(false);
            if(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                var retry = response.Headers.RetryAfter;
                var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(15);
                var until = Environment.TickCount64 + (long)Math.Clamp(delay.TotalMilliseconds, 60000, 86400000);
                Interlocked.Exchange(ref _blockedUntil, until);
                return new(null, "站点限制访问，已暂停请求", until);
            }
            if(response.StatusCode == HttpStatusCode.NotFound)
                return new(null, "XIV-preview 暂无此图", long.MaxValue);
            response.EnsureSuccessStatusCode();
            if(response.Content.Headers.ContentType?.MediaType != "image/webp") throw new InvalidDataException();
            var input = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            var png = Decode(input);
            token.ThrowIfCancellationRequested();
            var texture = await textures.CreateFromImageAsync(png, "XIV-preview", token).ConfigureAwait(false);
            return new(texture, "XIV-preview", long.MaxValue);
        }
        catch(Exception)
        {
            return new(null, "预览暂不可用，稍后重试", Environment.TickCount64 + 60000);
        }
    }

    private static readonly Lazy<bool> Codec = new(() =>
    {
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        return true;
    });

    public static byte[] Decode(byte[] input)
    {
        if(input.Length is < 12 or > 2097152 || !input.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !input.AsSpan(8, 4).SequenceEqual("WEBP"u8)) throw new InvalidDataException();
        _ = Codec.Value;
        var image = ImageFileInfo.Load(input);
        if(image.Frames.Count != 1 || image.Frames[0].Width is < 1 or > 2048 ||
            image.Frames[0].Height is < 1 or > 2048) throw new InvalidDataException();
        var settings = new ProcessImageSettings { Width = 320, Height = 320, ResizeMode = CropScaleMode.Max };
        if(!settings.TrySetEncoderFormat("image/png")) throw new InvalidDataException();
        using var output = new MemoryStream();
        MagicImageProcessor.ProcessImage(input, output, settings);
        return output.ToArray();
    }

    public void Dispose()
    {
        if(_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _http.Dispose();
        _stop.Dispose();
        foreach(var entry in _cache.Values) entry.Texture?.Dispose();
        _cache.Clear();
        _ = _loading?.ContinueWith(t => t.Result.Texture?.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
    }
}
