using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Brio.Game.VFX;

internal static class VfxPreviewEncoder
{
    private static bool _fastPngFallbackWarned;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static string? ResolveEncoder(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return Path.GetFullPath(configuredPath);

        var pluginDir = Path.GetDirectoryName(typeof(VfxPreviewEncoder).Assembly.Location);
        if (pluginDir != null)
        {
            var bundled = Path.Combine(pluginDir, "tools", "libwebp", "img2webp.exe");
            if (File.Exists(bundled)) return bundled;
        }

        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var candidate = Path.Combine(dir, "img2webp.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void WritePngFast(Bitmap bitmap, string path)
    {
        try
        {
            WritePngFastCore(bitmap, path);
            using Bitmap bitmap2 = new Bitmap(path);
            if (bitmap2.Width != bitmap.Width || bitmap2.Height != bitmap.Height)
            {
                throw new InvalidDataException("尺寸不一致");
            }
            return;
        }
        catch (Exception ex)
        {
            if (!_fastPngFallbackWarned)
            {
                _fastPngFallbackWarned = true;
                Brio.Log.Warning("[VfxPreviewEncoder] 快速 PNG 写入不可用（" + ex.Message + "），本轮回退 GDI+ 编码器");
            }
        }
        bitmap.Save(path, ImageFormat.Png);
    }

    private unsafe static void WritePngFastCore(Bitmap bitmap, string path)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        BitmapData bitmapData = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            byte[] array = new byte[height * (1 + width * 3)];
            int num = 0;
            for (int i = 0; i < height; i++)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                array[num++] = 0;
                for (int j = 0; j < width; j++)
                {
                    byte* ptr2 = ptr + j * 4;
                    array[num++] = ptr2[2];
                    array[num++] = ptr2[1];
                    array[num++] = *ptr2;
                }
            }
            using FileStream fileStream = File.Create(path);
            fileStream.Write(new byte[8] { 137, 80, 78, 71, 13, 10, 26, 10 });
            byte[] array2 = new byte[13];
            WriteBigEndian(array2, 0, width);
            WriteBigEndian(array2, 4, height);
            array2[8] = 8;
            array2[9] = 2;
            array2[10] = 0;
            array2[11] = 0;
            array2[12] = 0;
            WriteChunk(fileStream, "IHDR", array2);
            using (MemoryStream memoryStream = new MemoryStream())
            {
                using (ZLibStream zLibStream = new ZLibStream(memoryStream, CompressionLevel.Fastest, leaveOpen: true))
                {
                    zLibStream.Write(array, 0, array.Length);
                }
                WriteChunk(fileStream, "IDAT", memoryStream.ToArray());
            }
            WriteChunk(fileStream, "IEND", Array.Empty<byte>());
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }
    }

    private static void WriteChunk(Stream stream, string type, byte[] payload)
    {
        byte[] array = new byte[4];
        WriteBigEndian(array, 0, payload.Length);
        stream.Write(array);
        byte[] bytes = Encoding.ASCII.GetBytes(type);
        stream.Write(bytes);
        stream.Write(payload);
        uint value = Crc32(bytes, payload);
        byte[] array2 = new byte[4];
        WriteBigEndian(array2, 0, (int)value);
        stream.Write(array2);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint[] BuildCrc32Table()
    {
        uint[] array = new uint[256];
        for (uint num = 0u; num < 256; num++)
        {
            uint num2 = num;
            for (int i = 0; i < 8; i++)
            {
                num2 = (((num2 & 1) != 0) ? (0xEDB88320u ^ (num2 >> 1)) : (num2 >> 1));
            }
            array[num] = num2;
        }
        return array;
    }

    private static uint Crc32(byte[] first, byte[] second)
    {
        uint num = uint.MaxValue;
        byte[] array = first;
        foreach (byte b in array)
        {
            num = Crc32Table[(num ^ b) & 0xFF] ^ (num >> 8);
        }
        array = second;
        foreach (byte b2 in array)
        {
            num = Crc32Table[(num ^ b2) & 0xFF] ^ (num >> 8);
        }
        return num ^ 0xFFFFFFFFu;
    }

    public static int SaveFramesAsPng(IReadOnlyList<Bitmap> frames, string directory, int maxSize, Rectangle? crop = null)
    {
        Directory.CreateDirectory(directory);
        for (int i = 0; i < frames.Count; i++)
        {
            using Bitmap bitmap = ComposeFrame(frames[i], maxSize, crop);
            bitmap.Save(Path.Combine(directory, $"frame_{i:D4}.png"), ImageFormat.Png);
        }
        return frames.Count;
    }

    public static bool TryEncodeMp4(string ffmpegPath, IReadOnlyList<Bitmap> frames, IReadOnlyList<int> durationsMs, string outputPath, int maxSize, Rectangle? crop, int quality, out string? error, out long bytes, out string? encoderUsed)
    {
        error = null;
        bytes = 0L;
        encoderUsed = null;
        if (frames.Count == 0)
        {
            error = "没有帧";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            error = "找不到 ffmpeg: " + ffmpegPath;
            return false;
        }
        string text = Path.Combine(Path.GetTempPath(), "briovfx_mp4_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(text);
            outputPath = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            SaveFramesAsPng(frames, text, maxSize, crop);
            double num = 0.0;
            foreach (int durationsM in durationsMs)
            {
                num += (double)durationsM;
            }
            double val = ((durationsMs.Count > 0) ? (num / (double)durationsMs.Count) : 33.333333333333336);
            string value = Math.Clamp(1000.0 / Math.Max(1.0, val), 5.0, 60.0).ToString("F3", CultureInfo.InvariantCulture);
            int value2 = Math.Clamp(quality, 0, 51);
            (string, string)[] array = new (string, string)[3]
            {
                ("hevc_nvenc", $"-hide_banner -loglevel error -y -framerate {value} -i \"frame_%04d.png\" -c:v hevc_nvenc -preset p5 -tune hq -rc vbr -cq {value2} -b:v 0 -pix_fmt yuv420p -tag:v hvc1 -movflags +faststart \"{outputPath}\""),
                ("h264_nvenc", $"-hide_banner -loglevel error -y -framerate {value} -i \"frame_%04d.png\" -c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq {value2} -b:v 0 -pix_fmt yuv420p -movflags +faststart \"{outputPath}\""),
                ("libx264", $"-hide_banner -loglevel error -y -framerate {value} -i \"frame_%04d.png\" -c:v libx264 -preset medium -crf {value2} -pix_fmt yuv420p -movflags +faststart \"{outputPath}\"")
            };
            for (int i = 0; i < array.Length; i++)
            {
                (string, string) tuple = array[i];
                var (flag, text2) = RunProcess(ffmpegPath, tuple.Item2, text);
                if (flag && File.Exists(outputPath))
                {
                    bytes = new FileInfo(outputPath).Length;
                    if (bytes > 0)
                    {
                        (encoderUsed, _) = tuple;
                        error = null;
                        return true;
                    }
                }
                error = text2 ?? "ffmpeg 没有产出文件";
            }
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(text, recursive: true);
            }
            catch
            {
            }
        }
    }

    private static (bool Ok, string? Error) RunProcess(string exe, string args, string workDir, int timeoutMs = 600000)
    {
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            });
            if (process == null)
            {
                return (Ok: false, Error: "进程启动失败");
            }
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit();
                return (false, "编码超时");
            }
            stdout.GetAwaiter().GetResult();
            var message = stderr.GetAwaiter().GetResult().Trim();
            return process.ExitCode == 0 ? (true, null) : (false, $"编码失败 ({process.ExitCode}) {message}");
        }
        catch (Exception ex)
        {
            return (Ok: false, Error: ex.Message);
        }
    }

    public static Bitmap ResizeForOutput(Bitmap source, int maxSize)
    {
        if (maxSize <= 0 || (source.Width <= maxSize && source.Height <= maxSize))
        {
            return (Bitmap)source.Clone();
        }
        float num = (float)maxSize / (float)Math.Max(source.Width, source.Height);
        int width = Math.Max(1, (int)((float)source.Width * num));
        int height = Math.Max(1, (int)((float)source.Height * num));
        Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.DrawImage(source, 0, 0, width, height);
        return bitmap;
    }

    public static Rectangle? ComputeCompositionCrop(int frameWidth, int frameHeight, Rectangle contentBounds, float targetShare, int minCropSize)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || contentBounds.Width <= 0 || contentBounds.Height <= 0)
        {
            return null;
        }
        int num = Math.Min(frameWidth, frameHeight);
        float num2 = Math.Clamp(targetShare, 0.2f, 1f);
        int num3 = Math.Max(contentBounds.Width, contentBounds.Height);
        int min = Math.Clamp(Math.Max(16, minCropSize), 16, num);
        int num4 = (int)MathF.Ceiling((float)num3 / num2);
        if (num4 > num)
        {
            return null;
        }
        num4 = Math.Clamp(num4, min, num);
        float num5 = (float)contentBounds.Left + (float)contentBounds.Width / 2f;
        float num6 = (float)contentBounds.Top + (float)contentBounds.Height / 2f;
        int x = Math.Clamp((int)MathF.Round(num5 - (float)num4 / 2f), 0, Math.Max(0, frameWidth - num4));
        int y = Math.Clamp((int)MathF.Round(num6 - (float)num4 / 2f), 0, Math.Max(0, frameHeight - num4));
        return new Rectangle(x, y, num4, num4);
    }

    private static Bitmap ComposeFrame(Bitmap source, int outputSize, Rectangle? crop)
    {
        int num = ((outputSize > 0) ? outputSize : Math.Max(source.Width, source.Height));
        Bitmap bitmap = new Bitmap(num, num, PixelFormat.Format24bppRgb);
        using Graphics graphics = Graphics.FromImage(bitmap);
        graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        if (crop.HasValue)
        {
            Rectangle valueOrDefault = crop.GetValueOrDefault();
            if (valueOrDefault.Width > 0 && valueOrDefault.Height > 0)
            {
                float num2 = (float)num / (float)valueOrDefault.Width;
                float width = (float)source.Width * num2;
                float height = (float)source.Height * num2;
                float x = (float)(-valueOrDefault.Left) * num2;
                float y = (float)(-valueOrDefault.Top) * num2;
                graphics.Clear(Color.Black);
                graphics.DrawImage(source, x, y, width, height);
                return bitmap;
            }
        }
        graphics.DrawImage(source, 0, 0, num, num);
        return bitmap;
    }

    public static bool TryEncodeAnimatedWebp(string encoderPath, IReadOnlyList<Bitmap> frames, IReadOnlyList<int> durationsMs, string outputPath, float quality, bool lossless, int maxSize, out string error, out long outputBytes, int method = 2, Rectangle? crop = null)
    {
        error = string.Empty;
        outputBytes = 0L;
        if (frames.Count == 0)
        {
            error = "没有任何帧";
            return false;
        }
        if (!File.Exists(encoderPath))
        {
            error = "找不到编码器: " + encoderPath;
            return false;
        }
        string text = Path.Combine(Path.GetTempPath(), "BrioVfxFrames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(text);
        try
        {
            List<string> list = new List<string>(frames.Count);
            for (int i = 0; i < frames.Count; i++)
            {
                using Bitmap bitmap = ComposeFrame(frames[i], maxSize, crop);
                string text2 = Path.Combine(text, $"f{i:D4}.png");
                WritePngFast(bitmap, text2);
                list.Add(Path.GetFileName(text2));
            }
            string? directoryName = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directoryName))
            {
                Directory.CreateDirectory(directoryName);
            }
            var args = new StringBuilder("-loop 0 ");
            args.Append(lossless ? "-lossless " : $"-lossy -q {quality.ToString(CultureInfo.InvariantCulture)} ");
            args.Append($"-m {Math.Clamp(method, 0, 6)} ");
            for (int index = 0; index < list.Count; index++)
            {
                int duration = durationsMs.Count == 0 ? 33 : durationsMs[Math.Min(index, durationsMs.Count - 1)];
                args.Append($"-d {Math.Clamp(duration, 10, 1000)} {list[index]} ");
            }
            outputPath = Path.GetFullPath(outputPath);
            args.Append("-o \"").Append(outputPath).Append('"');
            var result = RunProcess(encoderPath, args.ToString(), text, 120000);
            if (!result.Ok || !File.Exists(outputPath))
            {
                error = result.Error ?? "编码器没有生成 WebP";
                return false;
            }
            outputBytes = new FileInfo(outputPath).Length;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try
            {
                if (Directory.Exists(text))
                {
                    Directory.Delete(text, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}
