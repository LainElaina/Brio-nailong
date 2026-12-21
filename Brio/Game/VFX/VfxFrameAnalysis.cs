using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;

namespace Brio.Game.VFX;

internal static class VfxFrameAnalysis
{
    public readonly record struct SolidContentStats(bool HasContent, double SolidShare, double SolidFillRatio, Rectangle SolidBounds, double DiffShare, int Threshold, int FrameWidth, int FrameHeight)
    {
        public bool Clipped
        {
            get
            {
                if (HasContent && SolidBounds.Width > 0 && SolidBounds.Height > 0)
                {
                    if (SolidBounds.Left > 2 && SolidBounds.Top > 2 && SolidBounds.Right < FrameWidth - 2)
                    {
                        return SolidBounds.Bottom >= FrameHeight - 2;
                    }
                    return true;
                }
                return false;
            }
        }

        public double Score
        {
            get
            {
                if (!HasContent || SolidShare <= 0.0)
                {
                    return 0.0;
                }
                double num = 0.5 + 0.5 * Math.Clamp(SolidFillRatio, 0.0, 1.0);
                double num2 = Math.Clamp(SolidShare, 0.0, 1.0) * num;
                if (!Clipped)
                {
                    return num2;
                }
                return num2 * 0.6;
            }
        }

        public static readonly SolidContentStats None = new SolidContentStats(HasContent: false, 0.0, 0.0, Rectangle.Empty, 0.0, 0, 0, 0);
    }

    private const int HashSize = 16;

    public unsafe static SolidContentStats AnalyzeSolidContent(Bitmap current, Bitmap? reference, int tolerance, int presenceTolerance, double thresholdBias, long[]? solidColumnHits = null, long[]? solidRowHits = null)
    {
        int num = current.Width;
        int num2 = current.Height;
        if (reference != null)
        {
            num = Math.Min(num, reference.Width);
            num2 = Math.Min(num2, reference.Height);
        }
        if (num <= 0 || num2 <= 0)
        {
            return SolidContentStats.None;
        }
        Rectangle rect = new Rectangle(0, 0, num, num2);
        BitmapData bitmapData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        bool flag = reference != null;
        BitmapData? bitmapData2 = (reference != null ? reference.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb) : null);
        try
        {
            int[] array = new int[256];
            long num3 = 0L;
            for (int i = 0; i < num2; i++)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                byte* ptr2 = (bitmapData2 != null ? ((byte*)(bitmapData2.Scan0 + i * bitmapData2.Stride)) : ((byte*)null));
                for (int j = 0; j < num; j++)
                {
                    int num4 = Magnitude(ptr + j * 4, (ptr2 != null) ? (ptr2 + j * 4) : null, tolerance, presenceTolerance);
                    if (num4 > 0)
                    {
                        array[Math.Min(255, num4)]++;
                        num3++;
                    }
                }
            }
            if (num3 == 0L)
            {
                return SolidContentStats.None;
            }
            int num5 = OtsuThreshold(array, num3);
            num5 = (int)Math.Clamp((double)num5 * (1.0 + Math.Clamp(thresholdBias, -0.9, 2.0)), 1.0, 255.0);
            long num6 = 0L;
            int num7 = num;
            int num8 = num2;
            int num9 = -1;
            int num10 = -1;
            for (int k = 0; k < num2; k++)
            {
                byte* ptr3 = (byte*)(bitmapData.Scan0 + k * bitmapData.Stride);
                byte* ptr4 = (bitmapData2 != null ? ((byte*)(bitmapData2.Scan0 + k * bitmapData2.Stride)) : ((byte*)null));
                int num11 = 0;
                for (int l = 0; l < num; l++)
                {
                    if (Magnitude(ptr3 + l * 4, (ptr4 != null) ? (ptr4 + l * 4) : null, tolerance, presenceTolerance) > num5)
                    {
                        num6++;
                        num11++;
                        if (l < num7)
                        {
                            num7 = l;
                        }
                        if (l > num9)
                        {
                            num9 = l;
                        }
                        if (solidColumnHits != null && solidColumnHits.Length > 0 && l < solidColumnHits.Length)
                        {
                            solidColumnHits[l]++;
                        }
                    }
                }
                if (num11 > 0)
                {
                    if (k < num8)
                    {
                        num8 = k;
                    }
                    if (k > num10)
                    {
                        num10 = k;
                    }
                    if (solidRowHits != null && solidRowHits.Length > 0 && k < solidRowHits.Length)
                    {
                        solidRowHits[k] += num11;
                    }
                }
            }
            if (num6 == 0L || num9 < 0)
            {
                return new SolidContentStats(num3 > 0, (double)num3 / (double)((long)num * (long)num2), 0.0, Rectangle.Empty, (double)num3 / (double)((long)num * (long)num2), num5, num, num2);
            }
            Rectangle solidBounds = Rectangle.FromLTRB(num7, num8, num9 + 1, num10 + 1);
            long num12 = Math.Max(1L, (long)(num9 - num7 + 1) * (long)(num10 - num8 + 1));
            return new SolidContentStats(HasContent: true, (double)num6 / (double)((long)num * (long)num2), (double)num6 / (double)num12, solidBounds, (double)num3 / (double)((long)num * (long)num2), num5, num, num2);
        }
        finally
        {
            current.UnlockBits(bitmapData);
            if (reference != null && bitmapData2 != null)
            {
                reference.UnlockBits(bitmapData2);
            }
        }
    }

    private unsafe static int Magnitude(byte* current, byte* reference, int tolerance, int presenceTolerance)
    {
        if (presenceTolerance > 0 && Math.Max(*current, Math.Max(current[1], current[2])) <= presenceTolerance)
        {
            return 0;
        }
        if (reference == null)
        {
            byte b = Math.Max(*current, Math.Max(current[1], current[2]));
            if (b <= tolerance)
            {
                return 0;
            }
            return b;
        }
        int val = Math.Abs(*current - *reference);
        int val2 = Math.Abs(current[1] - reference[1]);
        int val3 = Math.Abs(current[2] - reference[2]);
        int num = Math.Max(val, Math.Max(val2, val3));
        if (num <= tolerance)
        {
            return 0;
        }
        return num;
    }

    private static int OtsuThreshold(int[] histogram, long total)
    {
        double num = 0.0;
        for (int i = 0; i < 256; i++)
        {
            num += (double)i * (double)histogram[i];
        }
        double num2 = 0.0;
        long num3 = 0L;
        double num4 = -1.0;
        int result = 0;
        for (int j = 0; j < 256; j++)
        {
            num3 += histogram[j];
            if (num3 != 0L)
            {
                long num5 = total - num3;
                if (num5 == 0L)
                {
                    break;
                }
                num2 += (double)j * (double)histogram[j];
                double num6 = num2 / (double)num3;
                double num7 = (num - num2) / (double)num5;
                double num8 = (double)num3 * (double)num5 * (num6 - num7) * (num6 - num7);
                if (num8 > num4)
                {
                    num4 = num8;
                    result = j;
                }
            }
        }
        return result;
    }

    public unsafe static ulong ComputeAverageHash(Bitmap source, Rectangle? region = null)
    {
        Rectangle srcRect = region ?? new Rectangle(0, 0, source.Width, source.Height);
        if (srcRect.Width <= 0 || srcRect.Height <= 0)
        {
            return 0uL;
        }
        using Bitmap bitmap = new Bitmap(16, 16, PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, new Rectangle(0, 0, 16, 16), srcRect, GraphicsUnit.Pixel);
        }
        Span<int> span = stackalloc int[256];
        long num = 0L;
        BitmapData bitmapData = bitmap.LockBits(new Rectangle(0, 0, 16, 16), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = bitmapData.Stride;
            byte* scan = (byte*)bitmapData.Scan0;
            for (int i = 0; i < 16; i++)
            {
                byte* ptr = scan + i * stride;
                for (int j = 0; j < 16; j++)
                {
                    byte* ptr2 = ptr + j * 3;
                    int num2 = (ptr2[2] * 299 + ptr2[1] * 587 + *ptr2 * 114) / 1000;
                    span[i * 16 + j] = num2;
                    num += num2;
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }
        int num3 = (int)(num / 256);
        ulong num4 = 0uL;
        for (int k = 0; k < span.Length; k++)
        {
            if (span[k] > num3)
            {
                num4 |= (ulong)(1L << k);
            }
        }
        return num4;
    }

    public unsafe static byte[] ComputeRegionSignature(Bitmap source, Rectangle? region, int hashSize = 64)
    {
        if (hashSize < 4)
        {
            hashSize = 4;
        }
        Rectangle a = region ?? new Rectangle(0, 0, source.Width, source.Height);
        a = Rectangle.Intersect(a, new Rectangle(0, 0, source.Width, source.Height));
        if (a.Width <= 0 || a.Height <= 0)
        {
            return Array.Empty<byte>();
        }
        using Bitmap bitmap = new Bitmap(hashSize, hashSize, PixelFormat.Format24bppRgb);
        using (Graphics graphics = Graphics.FromImage(bitmap))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(source, new Rectangle(0, 0, hashSize, hashSize), a, GraphicsUnit.Pixel);
        }
        byte[] array = new byte[hashSize * hashSize];
        BitmapData bitmapData = bitmap.LockBits(new Rectangle(0, 0, hashSize, hashSize), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            int stride = bitmapData.Stride;
            byte* scan = (byte*)bitmapData.Scan0;
            for (int i = 0; i < hashSize; i++)
            {
                byte* ptr = scan + i * stride;
                for (int j = 0; j < hashSize; j++)
                {
                    byte* ptr2 = ptr + j * 3;
                    array[i * hashSize + j] = (byte)((ptr2[2] * 299 + ptr2[1] * 587 + *ptr2 * 114) / 1000);
                }
            }
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
        }
        return array;
    }

    public static double SignatureDistance(byte[] a, byte[] b)
    {
        if (a.Length == 0 || a.Length != b.Length)
        {
            return double.MaxValue;
        }
        long num = 0L;
        for (int i = 0; i < a.Length; i++)
        {
            num += Math.Abs(a[i] - b[i]);
        }
        return (double)num / (double)a.Length;
    }

    public static int HammingDistance(ulong a, ulong b)
    {
        return BitOperations.PopCount(a ^ b);
    }

    public static float HashSimilarity(ulong a, ulong b)
    {
        return 1f - (float)HammingDistance(a, b) / 64f;
    }

    public unsafe static int PeakChannel(Bitmap source, int step = 1)
    {
        Rectangle rect = new Rectangle(0, 0, source.Width, source.Height);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return 0;
        }
        step = Math.Max(1, step);
        BitmapData bitmapData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int num = 0;
            int num2 = rect.Width * 4;
            for (int i = 0; i < rect.Height; i += step)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                for (int j = 0; j < num2; j += 4 * step)
                {
                    if (ptr[j] > num)
                    {
                        num = ptr[j];
                    }
                    if (ptr[j + 1] > num)
                    {
                        num = ptr[j + 1];
                    }
                    if (ptr[j + 2] > num)
                    {
                        num = ptr[j + 2];
                    }
                }
            }
            return num;
        }
        finally
        {
            source.UnlockBits(bitmapData);
        }
    }

    public static double NonBlankFraction(Bitmap source, int tolerance = 8, int step = 1)
    {
        return NonBlankStats(source, tolerance, step).Fraction;
    }

    public unsafe static (double Fraction, bool HasContent) NonBlankHistogram(Bitmap source, int tolerance, int step, long[]? columnHits, long[]? rowHits)
    {
        Rectangle rect = new Rectangle(0, 0, source.Width, source.Height);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return (Fraction: 0.0, HasContent: false);
        }
        step = Math.Max(1, step);
        BitmapData bitmapData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            long num = 0L;
            long num2 = 0L;
            int num3 = rect.Width * 4;
            bool item = false;
            bool flag = columnHits != null && columnHits.Length > 0;
            bool flag2 = rowHits != null && rowHits.Length > 0;
            for (int i = 0; i < rect.Height; i += step)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                int num4 = 0;
                for (int j = 0; j < num3; j += 4 * step)
                {
                    if (ptr[j] > tolerance || ptr[j + 1] > tolerance || ptr[j + 2] > tolerance)
                    {
                        num++;
                        item = true;
                        num4++;
                        int num5 = j / 4;
                        if (columnHits != null && num5 < columnHits.Length)
                        {
                            columnHits[num5]++;
                        }
                    }
                    num2++;
                }
                if (num4 > 0 && rowHits != null && i < rowHits.Length)
                {
                    rowHits[i] += num4;
                }
            }
            return (Fraction: (num2 > 0) ? ((double)num / (double)num2) : 0.0, HasContent: item);
        }
        finally
        {
            source.UnlockBits(bitmapData);
        }
    }

    public static Rectangle? PercentileBounds(long[]? columnHits, long[]? rowHits, double trimRatio = 0.05)
    {
        int num = PercentileEdge(columnHits, trimRatio, fromStart: true);
        int num2 = PercentileEdge(columnHits, trimRatio, fromStart: false);
        int num3 = PercentileEdge(rowHits, trimRatio, fromStart: true);
        int num4 = PercentileEdge(rowHits, trimRatio, fromStart: false);
        if (num < 0 || num2 < 0 || num3 < 0 || num4 < 0 || num2 <= num || num4 <= num3)
        {
            return null;
        }
        return Rectangle.FromLTRB(num, num3, num2, num4);
    }

    private static int PercentileEdge(long[]? hits, double trimRatio, bool fromStart)
    {
        if (hits == null || hits.Length == 0)
        {
            return -1;
        }
        long num = 0L;
        foreach (long num2 in hits)
        {
            num += num2;
        }
        if (num <= 0)
        {
            return -1;
        }
        double num3 = Math.Clamp(trimRatio, 0.0, 0.45);
        long num4 = (long)((double)num * num3);
        long num5 = 0L;
        if (fromStart)
        {
            for (int j = 0; j < hits.Length; j++)
            {
                num5 += hits[j];
                if (num5 > num4)
                {
                    return j;
                }
            }
            return hits.Length - 1;
        }
        for (int num6 = hits.Length - 1; num6 >= 0; num6--)
        {
            num5 += hits[num6];
            if (num5 > num4)
            {
                return num6 + 1;
            }
        }
        return 0;
    }

    public unsafe static int BackgroundLevel(Bitmap source, double percentile = 0.9, int step = 2)
    {
        Rectangle rect = new Rectangle(0, 0, source.Width, source.Height);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return 0;
        }
        step = Math.Max(1, step);
        int[] array = new int[256];
        long num = 0L;
        BitmapData bitmapData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int num2 = rect.Width * 4;
            for (int i = 0; i < rect.Height; i += step)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                for (int j = 0; j < num2; j += 4 * step)
                {
                    byte b = ptr[j];
                    if (ptr[j + 1] > b)
                    {
                        b = ptr[j + 1];
                    }
                    if (ptr[j + 2] > b)
                    {
                        b = ptr[j + 2];
                    }
                    array[b]++;
                    num++;
                }
            }
        }
        finally
        {
            source.UnlockBits(bitmapData);
        }
        if (num <= 0)
        {
            return 0;
        }
        long num3 = (long)((double)num * Math.Clamp(percentile, 0.0, 1.0));
        long num4 = 0L;
        for (int k = 0; k < array.Length; k++)
        {
            num4 += array[k];
            if (num4 >= num3)
            {
                return k;
            }
        }
        return 255;
    }

    public unsafe static (double Fraction, Rectangle Bounds, bool HasContent) NonBlankStats(Bitmap source, int tolerance = 8, int step = 1)
    {
        Rectangle rect = new Rectangle(0, 0, source.Width, source.Height);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return (Fraction: 0.0, Bounds: Rectangle.Empty, HasContent: false);
        }
        step = Math.Max(1, step);
        BitmapData bitmapData = source.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            long num = 0L;
            long num2 = 0L;
            int stride = bitmapData.Stride;
            int num3 = rect.Width * 4;
            int num4 = rect.Width;
            int num5 = rect.Height;
            int num6 = -1;
            int num7 = -1;
            for (int i = 0; i < rect.Height; i += step)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * stride);
                bool flag = false;
                for (int j = 0; j < num3; j += 4 * step)
                {
                    if (ptr[j] > tolerance || ptr[j + 1] > tolerance || ptr[j + 2] > tolerance)
                    {
                        num++;
                        flag = true;
                        int num8 = j / 4;
                        if (num8 < num4)
                        {
                            num4 = num8;
                        }
                        if (num8 > num6)
                        {
                            num6 = num8;
                        }
                    }
                    num2++;
                }
                if (flag)
                {
                    if (i < num5)
                    {
                        num5 = i;
                    }
                    if (i > num7)
                    {
                        num7 = i;
                    }
                }
            }
            double item = ((num2 > 0) ? ((double)num / (double)num2) : 0.0);
            if (num6 < 0 || num7 < 0)
            {
                return (Fraction: item, Bounds: Rectangle.Empty, HasContent: false);
            }
            Rectangle item2 = Rectangle.FromLTRB(Math.Max(0, num4 - step), Math.Max(0, num5 - step), Math.Min(rect.Width, num6 + step + 1), Math.Min(rect.Height, num7 + step + 1));
            return (Fraction: item, Bounds: item2, HasContent: true);
        }
        finally
        {
            source.UnlockBits(bitmapData);
        }
    }

    public unsafe static (double Coverage, double Energy, int Peak) DiffMetrics(Bitmap current, Bitmap reference, Rectangle? roi = null, int tolerance = 12, int presenceTolerance = 0)
    {
        Rectangle a = roi ?? new Rectangle(0, 0, Math.Min(current.Width, reference.Width), Math.Min(current.Height, reference.Height));
        a = Rectangle.Intersect(a, new Rectangle(0, 0, Math.Min(current.Width, reference.Width), Math.Min(current.Height, reference.Height)));
        if (a.Width <= 0 || a.Height <= 0)
        {
            return (Coverage: 0.0, Energy: 0.0, Peak: 0);
        }
        BitmapData bitmapData = current.LockBits(a, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData bitmapData2 = reference.LockBits(a, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            long num = 0L;
            long num2 = 0L;
            int num3 = 0;
            long num4 = (long)a.Width * (long)a.Height;
            for (int i = 0; i < a.Height; i++)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                byte* ptr2 = (byte*)(bitmapData2.Scan0 + i * bitmapData2.Stride);
                for (int j = 0; j < a.Width; j++)
                {
                    byte* ptr3 = ptr + j * 4;
                    byte* ptr4 = ptr2 + j * 4;
                    int val = Math.Abs(*ptr3 - *ptr4);
                    int val2 = Math.Abs(ptr3[1] - ptr4[1]);
                    int val3 = Math.Abs(ptr3[2] - ptr4[2]);
                    int num5 = Math.Max(val, Math.Max(val2, val3));
                    if (num5 > tolerance && (presenceTolerance <= 0 || Math.Max(*ptr3, Math.Max(ptr3[1], ptr3[2])) > presenceTolerance))
                    {
                        num++;
                        num2 += num5;
                        if (num5 > num3)
                        {
                            num3 = num5;
                        }
                    }
                }
            }
            double item = ((num4 > 0) ? ((double)num / (double)num4) : 0.0);
            double item2 = ((num > 0) ? ((double)num2 / (double)num) : 0.0);
            return (Coverage: item, Energy: item2, Peak: num3);
        }
        finally
        {
            current.UnlockBits(bitmapData);
            reference.UnlockBits(bitmapData2);
        }
    }

    public unsafe static Rectangle? DiffBounds(Bitmap current, Bitmap reference, int tolerance = 12, int presenceTolerance = 0)
    {
        int num = Math.Min(current.Width, reference.Width);
        int num2 = Math.Min(current.Height, reference.Height);
        Rectangle rect = new Rectangle(0, 0, num, num2);
        if (num <= 0 || num2 <= 0)
        {
            return null;
        }
        BitmapData bitmapData = current.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        BitmapData bitmapData2 = reference.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int num3 = num;
            int num4 = num2;
            int num5 = -1;
            int num6 = -1;
            for (int i = 0; i < num2; i++)
            {
                byte* ptr = (byte*)(bitmapData.Scan0 + i * bitmapData.Stride);
                byte* ptr2 = (byte*)(bitmapData2.Scan0 + i * bitmapData2.Stride);
                for (int j = 0; j < num; j++)
                {
                    byte* ptr3 = ptr + j * 4;
                    byte* ptr4 = ptr2 + j * 4;
                    if (Math.Max(Math.Abs(*ptr3 - *ptr4), Math.Max(Math.Abs(ptr3[1] - ptr4[1]), Math.Abs(ptr3[2] - ptr4[2]))) > tolerance && (presenceTolerance <= 0 || Math.Max(*ptr3, Math.Max(ptr3[1], ptr3[2])) > presenceTolerance))
                    {
                        if (j < num3)
                        {
                            num3 = j;
                        }
                        if (j > num5)
                        {
                            num5 = j;
                        }
                        if (i < num4)
                        {
                            num4 = i;
                        }
                        if (i > num6)
                        {
                            num6 = i;
                        }
                    }
                }
            }
            if (num5 < 0 || num6 < 0)
            {
                return null;
            }
            return Rectangle.FromLTRB(num3, num4, num5 + 1, num6 + 1);
        }
        finally
        {
            current.UnlockBits(bitmapData);
            reference.UnlockBits(bitmapData2);
        }
    }
}
