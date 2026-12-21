using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Brio.Core;

public static class OutputNaming
{
    public const char Separator = '~';

    public static string Describe(OutputNameMode mode)
    {
        return mode switch
        {
            OutputNameMode.FullPathWhenDuplicate => "重名时用完整路径（其余用基础名）",
            OutputNameMode.FullPathAlways => "全部用完整路径",
            _ => "最短唯一（默认）",
        };
    }

    public static string StemOf(string path)
    {
        string fileNameWithoutExtension = Path.GetFileNameWithoutExtension(path.Split('/', '\\').Last());
        if (!string.IsNullOrEmpty(fileNameWithoutExtension))
        {
            return fileNameWithoutExtension;
        }
        return "_";
    }

    public static string[] SplitSegments(string path)
    {
        return path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    public static string PathHash8(string path)
    {
        ulong num = 14695981039346656037uL;
        string text = path.Replace('\\', '/').ToLowerInvariant();
        foreach (char c in text)
        {
            num ^= c;
            num *= 1099511628211L;
        }
        return (num & 0xFFFFFFFFu).ToString("x8");
    }

    public static string Flatten(string path)
    {
        string[] array = SplitSegments(path);
        if (array.Length == 0)
        {
            return "_";
        }
        array[^1] = Path.GetFileNameWithoutExtension(array[^1]);
        char[] invalidFileNameChars = Path.GetInvalidFileNameChars();
        List<string> list = new List<string>(array.Length);
        string[] array2 = array;
        for (int i = 0; i < array2.Length; i++)
        {
            string text = array2[i];
            char[] array3 = invalidFileNameChars;
            foreach (char oldChar in array3)
            {
                text = text.Replace(oldChar, '_');
            }
            list.Add(text);
        }
        string text2 = string.Join('~', list).TrimEnd(new char[2] { '.', ' ' });
        if (text2.Length != 0)
        {
            return text2;
        }
        return "_";
    }

    public static bool TryUnflatten(string name, string extension, out string path)
    {
        path = string.Empty;
        string[] array = name.Split('~');
        if (array.Length == 0)
        {
            return false;
        }
        string[] array2 = array;
        for (int i = 0; i < array2.Length; i++)
        {
            if (array2[i].Length == 0)
            {
                return false;
            }
        }
        array[^1] = array[^1] + extension;
        path = string.Join("/", array);
        return true;
    }

    public static bool IsReversible(string path, string name)
    {
        string extension = Path.GetExtension(path);
        if (TryUnflatten(name, extension, out string path2))
        {
            return string.Equals(path2, path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }
}
