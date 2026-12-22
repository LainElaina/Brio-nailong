using Brio.Resources.Extra;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Services;

// Start a single request on sustained hover. No credentials, redirects, disk cache or bulk fetching.
internal sealed class ModelPreviewService(ITextureProvider textures) : IDisposable
{
    private const string Host = "https://xiv-preview.top";
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        DefaultRequestHeaders = { { "User-Agent", "BrioNailong/0.8.2.2 (+https://github.com/LainElaina/Brio-nailong)" } },
        MaxResponseContentBufferSize = CatalogMedia.MaxBytes,
        Timeout = TimeSpan.FromSeconds(25)
    };

    private sealed class Entry(string status, long until = long.MaxValue) : IDisposable
    {
        public readonly string Status = status;
        public readonly long Until = until;
        public readonly List<(IDalamudTextureWrap Image, int EndMs)> Frames = [];
        public long Bytes => Frames.Sum(f => (long)f.Image.Width * f.Image.Height * 4);
        public IDalamudTextureWrap? Image(long elapsed)
        {
            if (Frames.Count == 0) return null;
            int position = (int)(elapsed % Frames[^1].EndMs);
            foreach (var frame in Frames)
                if (frame.EndMs > position) return frame.Image;
            return Frames[0].Image;
        }
        public void Dispose()
        {
            foreach (var frame in Frames) frame.Image.Dispose();
        }
    }

    private readonly Dictionary<string, Entry> _cache = [];
    private readonly Queue<string> _order = [];
    private readonly CancellationTokenSource _stop = new();
    private Task<Entry>? _loading;
    private string _request = "";
    private string _hover = "";
    private long _since;
    private long _blockedUntil;
    private long _lastFrame;

    public static string? Address(string path, ushort code)
    {
        if(code is not (1 or 2) || !path.EndsWith(".mdl", StringComparison.Ordinal) ||
            !(path.StartsWith("bg/", StringComparison.Ordinal) || path.StartsWith("bgcommon/", StringComparison.Ordinal)) ||
            path.Length > 240 || path.Contains("..", StringComparison.Ordinal) ||
            !path.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '/' or '-' or '.')) return null;
        var key = code == 2 ? "prev/m~" + path[..^4].Replace('/', '~') : PathData.FileName(path);
        return Host + "/img/" + key + ".webp";
    }

    public static string? MediaAddress(string? media)
    {
        if (string.IsNullOrEmpty(media) || media.Length > 256 || media.Contains("..") ||
            !(media.StartsWith("/img/", StringComparison.Ordinal) || media.StartsWith("/img_override/", StringComparison.Ordinal)) ||
            !(media.EndsWith(".webp", StringComparison.Ordinal) || media.EndsWith(".mp4", StringComparison.Ordinal)) ||
            !media.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '/' or '-' or '.' or '~')) return null;
        return Host + media;
    }

    public IDalamudTextureWrap? Cached(string path) => _cache.GetValueOrDefault(path)?.Image(0);

    public void Update()
    {
        if (_loading is not { IsCompletedSuccessfully: true }) return;
        var entry = _loading.Result;
        _loading = null;
        if (_cache.Remove(_request, out var stale)) stale.Dispose();
        else _order.Enqueue(_request);
        _cache[_request] = entry;
        while (_order.Count > 32 || _cache.Values.Sum(v => v.Bytes) > 32 * 1024 * 1024)
            if (_cache.Remove(_order.Dequeue(), out var old)) old.Dispose();
        if (_hover == _request) _since = Environment.TickCount64;
    }

    public IDalamudTextureWrap? Hover(PathDatabase db, string path, long frame, out string status)
    {
        var now = Environment.TickCount64;
        if (_hover != path || frame - _lastFrame > 1)
        {
            _hover = path;
            _since = now;
        }
        _lastFrame = frame;
        var code = db.PreviewCode(path);
        if (code >= 4)
        {
            status = "XIV-preview · 国服物品图标，同模型可能有多种配色";
            return textures.GetFromGameIcon((uint)code).GetWrapOrDefault(null);
        }
        if (_cache.TryGetValue(path, out var hit) && now < hit.Until)
        {
            status = hit.Status;
            return hit.Image(now - _since);
        }
        var media = db.CatalogPreview(path);
        if (code == 3 || media == "" || (code == 0 && media == null))
        {
            status = code == 0 && media == null ? "站方未收录此路径" : "站方索引标记为缺图，可自行拍摄";
            return null;
        }
        if (now < Interlocked.Read(ref _blockedUntil))
        {
            status = "站点限制访问，已暂停请求";
            return null;
        }
        status = "悬停加载 XIV-preview…";
        if (now - _since < 400 || _loading != null) return null;
        var url = media == null ? Address(path, code) : MediaAddress(media);
        if (url == null)
        {
            status = "没有可用的预览";
            return null;
        }
        var token = _stop.Token;
        _request = path;
        _loading = Task.Run(() => Fetch(url, token));
        return null;
    }

    private async Task<byte[]> Download(string url, CancellationToken token)
    {
        using var response = await _http.GetAsync(url, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromMinutes(15);
            Interlocked.Exchange(ref _blockedUntil, Environment.TickCount64 + (long)Math.Clamp(delay.TotalMilliseconds, 60000, 86400000));
        }
        response.EnsureSuccessStatusCode();
        var expected = url.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4" : "image/webp";
        if (response.Content.Headers.ContentType?.MediaType != expected) throw new InvalidDataException();
        return await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
    }

    internal static async Task<(List<CatalogMedia.Frame> Frames, string Status)> ReadVideo(
        string url, string? exe, Func<string, CancellationToken, Task<byte[]>> download, CancellationToken token)
    {
        if (exe != null)
        {
            try
            {
                var bytes = await download(url, token);
                var frames = await CatalogMedia.Mp4(bytes, exe, token);
                return (frames, "XIV-preview · MP4 片段（静音）");
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                ex is not HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests })
            {
                // No second request on access limits. A missing/unsupported clip may still have a poster.
            }
        }
        token.ThrowIfCancellationRequested();
        var poster = CatalogMedia.Webp(await download(url[..^4] + ".webp", token), token);
        return (poster, exe == null ? "XIV-preview · 未找到 FFmpeg，显示封面" : "XIV-preview · 视频不可用，显示封面");
    }

    private async Task<Entry> Fetch(string url, CancellationToken token)
    {
        Entry? entry = null;
        try
        {
            List<CatalogMedia.Frame> frames;
            string status = "XIV-preview";
            if (url.EndsWith(".mp4", StringComparison.Ordinal))
            {
                (frames, status) = await ReadVideo(url, CatalogMedia.FindFfmpeg(), Download, token);
            }
            else
            {
                frames = CatalogMedia.Webp(await Download(url, token), token);
                if (frames.Count > 1) status += " · WebP 动图";
            }
            entry = new(status);
            foreach (var frame in frames)
            {
                token.ThrowIfCancellationRequested();
                var texture = frame.Raw
                    ? await textures.CreateFromRawAsync(RawImageSpecification.Rgba32(CatalogMedia.Side, CatalogMedia.Side), frame.Pixels, "XIV-preview", token)
                    : await textures.CreateFromImageAsync(frame.Pixels, "XIV-preview", token);
                entry.Frames.Add((texture, frame.EndMs));
            }
            return entry;
        }
        catch (Exception ex)
        {
            entry?.Dispose();
            var blocked = Interlocked.Read(ref _blockedUntil);
            if (blocked > Environment.TickCount64) return new("站点限制访问，已暂停请求", blocked);
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound }) return new("XIV-preview 暂无此图");
            return new("预览暂不可用，稍后重试", Environment.TickCount64 + 60000);
        }
    }

    public static byte[] Decode(byte[] input) => CatalogMedia.Webp(input, CancellationToken.None)[0].Pixels;

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _http.Dispose();
        _stop.Dispose();
        foreach (var entry in _cache.Values) entry.Dispose();
        _cache.Clear();
        _ = _loading?.ContinueWith(t => t.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
    }
}
