using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Brio.Services;

// A short, silent preview. No website URL, file name or command-line options are
// passed to the decoder. Decompressed output is bounded independently of HTTP.
internal static class CatalogMedia
{
    public const int Side = 224;
    public const int FrameLimit = 48;
    public const int MaxBytes = 8 * 1024 * 1024;
    public readonly record struct Frame(byte[] Pixels, int EndMs, bool Raw = false);

    private static readonly Lazy<bool> Codec = new(() =>
    {
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        return true;
    });

    public static List<Frame> Webp(byte[] input, CancellationToken token)
    {
        if (input.Length is < 12 or > MaxBytes || !input.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !input.AsSpan(8, 4).SequenceEqual("WEBP"u8)) throw new InvalidDataException();

        var ends = new List<int>();
        int elapsed = 0;
        for (int offset = 12; offset < input.Length;)
        {
            var chunk = input.AsSpan(offset);
            if (chunk.Length < 8) throw new InvalidDataException();
            var size = BinaryPrimitives.ReadInt32LittleEndian(chunk[4..]);
            if (size < 0 || size > chunk.Length - 8) throw new InvalidDataException();
            if (chunk[..4].SequenceEqual("VP8X"u8))
            {
                if (size != 10 || UInt24(chunk[12..]) >= 2048 || UInt24(chunk[15..]) >= 2048)
                    throw new InvalidDataException();
            }
            if (chunk[..4].SequenceEqual("ANMF"u8))
            {
                if (size < 16 || ends.Count >= 300 || UInt24(chunk[14..]) >= 2048 || UInt24(chunk[17..]) >= 2048)
                    throw new InvalidDataException();
                elapsed += Math.Clamp(UInt24(chunk[20..]), 16, 2000);
                ends.Add(elapsed);
            }
            offset += 8 + size + (size & 1);
        }
        _ = Codec.Value;
        var image = ImageFileInfo.Load(input);
        if (image.Frames.Count < 1 || image.Frames[0].Width is < 1 or > 2048 ||
            image.Frames[0].Height is < 1 or > 2048) throw new InvalidDataException();

        if (ends.Count == 0) ends.Add(1000);
        int side = ends.Count > 1 ? Side : 320;
        var frames = new List<Frame>();
        int stride = (ends.Count + FrameLimit - 1) / FrameLimit;
        for (int i = 0; i < ends.Count; i += stride)
        {
            token.ThrowIfCancellationRequested();
            var settings = new ProcessImageSettings
            {
                Width = side, Height = side, ResizeMode = CropScaleMode.Max,
                DecoderOptions = new WebpDecoderOptions(i..(i + 1), false, false)
            };
            if (!settings.TrySetEncoderFormat("image/png")) throw new InvalidDataException();
            using var output = new MemoryStream();
            MagicImageProcessor.ProcessImage(input, output, settings);
            frames.Add(new(output.ToArray(), ends[Math.Min(i + stride, ends.Count) - 1]));
        }
        return frames;
    }

    private static int UInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;

    public static string? FindFfmpeg()
    {
        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string dir = part.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir) || dir.StartsWith(@"\\", StringComparison.Ordinal)) continue;
            string exe = Path.Combine(dir, "ffmpeg.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    public static async Task<List<Frame>> Mp4(byte[] input, string exe, CancellationToken token)
    {
        if (input.Length is < 16 or > MaxBytes || !input.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            throw new InvalidDataException();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(8));
        var ct = limit.Token;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(exe,
                "-nostdin -loglevel quiet -max_alloc 33554432 -protocol_whitelist pipe -f mov " +
                "-threads 1 -max_pixels 4194304 -codec_whitelist h264,hevc -i pipe:0 -map 0:v:0 -an -sn -dn " +
                $"-vf fps=12,scale={Side}:{Side}:force_original_aspect_ratio=decrease,pad={Side}:{Side}:(ow-iw)/2:(oh-ih)/2 " +
                $"-frames:v {FrameLimit} -threads 1 -pix_fmt rgba -f rawvideo pipe:1")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            }
        };
        process.Start();
        void Stop()
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var registration = ct.Register(Stop);
        async Task Feed()
        {
            using var stdin = process.StandardInput.BaseStream;
            try { await stdin.WriteAsync(input, ct).ConfigureAwait(false); }
            catch (IOException) { /* The frame limit may close the pipe early. */ }
        }
        var writing = Feed();
        var frames = new List<Frame>();
        try
        {
            while (frames.Count < FrameLimit)
            {
                var frame = new byte[Side * Side * 4];
                int n = await process.StandardOutput.BaseStream.ReadAtLeastAsync(frame, frame.Length, false, ct).ConfigureAwait(false);
                if (n == 0) break;
                if (n != frame.Length) throw new InvalidDataException();
                frames.Add(new(frame, (frames.Count + 1) * 1000 / 12, true));
            }
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (frames.Count == 0 || process.ExitCode != 0) throw new InvalidDataException();
            return frames;
        }
        finally
        {
            Stop();
            await writing.ConfigureAwait(false);
        }
    }
}
