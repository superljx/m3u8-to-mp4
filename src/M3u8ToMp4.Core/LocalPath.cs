namespace M3u8ToMp4.Core;

internal static class LocalPath
{
    public static string ResolveReference(string directory, string reference, string kind, params string[] extensions)
    {
        // Download managers sometimes retain query strings or percent-encoded filenames.
        var relative = Uri.UnescapeDataString(reference.Split('?', '#')[0]).Replace('\\', '/');
        while (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        if (Path.IsPathRooted(relative) || relative.AsSpan().ContainsAny('#', ':', '?') ||
            relative.Split('/').Any(part => part is "" or "." or ".." || part.TrimEnd(' ', '.') != part ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ConversionException($"{kind}必须是播放列表目录内的本地相对路径。");
        if (!extensions.Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase))
            throw new ConversionException($"不支持的{kind}文件类型：{relative}");

        return Path.GetFullPath(Path.Combine(directory, relative));
    }

    public static void CheckFile(string path, string missingMessage, HashSet<string>? checkedDirectories = null)
    {
        try { CheckNoReparsePoints(path, checkedDirectories); }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ConversionException(missingMessage);
        }
        if (!File.Exists(path)) throw new ConversionException(missingMessage);
    }

    public static string Resolve(string value, string extension)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ConversionException($"请选择有效的 {extension} 文件路径。");

        var path = System.IO.Path.GetFullPath(value);
        if (!string.Equals(System.IO.Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            throw new ConversionException($"文件扩展名应为 {extension}。");
        CheckLocalDrive(path);
        return path;
    }

    public static void CheckLocalDrive(string path)
    {
        var root = System.IO.Path.GetPathRoot(path)!;
        if (OperatingSystem.IsWindows() &&
            (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType == DriveType.Network))
            throw new ConversionException("请选择本机磁盘上的路径。此版本不支持网络共享。");

    }

    public static void CheckNoReparsePoints(string path, HashSet<string>? checkedDirectories = null)
    {
        if (checkedDirectories?.Contains(path) == true) return;
        var parent = System.IO.Path.GetDirectoryName(path);
        if (parent is not null)
            CheckNoReparsePoints(parent, checkedDirectories);
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new ConversionException($"此版本不支持符号链接、目录联接或云占位路径：{path}");
        if ((attributes & FileAttributes.Directory) != 0)
            checkedDirectories?.Add(path);
    }
}
