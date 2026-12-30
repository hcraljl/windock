using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace SuperDock;

/// <summary>
/// 扫描桌面（当前用户 + 公共桌面）并按类型分组、一键收纳到桌面分类文件夹。
/// 移动都记录在清单里，可一键还原；系统项与已分类文件夹不会被移动。
/// </summary>
internal static class DeskOrganizer
{
    public enum Category { Shortcut, Folder, Document, Image, Music, Video, Archive, Other, Workspace }

    public sealed record DesktopItem(string FullPath, string Name, Category Cat, bool IsDirectory, string? Target = null);

    static readonly string ManifestFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "DesktopOrganize", "manifest.json");

    static readonly string[] DocumentExt = ["doc", "docx", "xls", "xlsx", "ppt", "pptx", "pdf", "txt", "md", "rtf", "csv", "epub", "log", "one", "xmind"];
    static readonly HashSet<string> VirtualBlacklist = new(StringComparer.OrdinalIgnoreCase)
        { "控制面板", "图库", "库", "主文件夹", "文档", "图片", "音乐", "视频", "下载", "音乐文件夹", "视频文件夹", "下载文件夹", "图片文件夹" };
    static readonly string[] ImageExt = ["png", "jpg", "jpeg", "gif", "webp", "bmp", "ico", "svg", "tif", "tiff", "heic"];
    static readonly string[] MusicExt = ["mp3", "flac", "wav", "m4a", "ape", "ogg", "wma", "aac", "opus"];
    static readonly string[] VideoExt = ["mp4", "mkv", "avi", "mov", "wmv", "flv", "ts", "m4v", "webm", "rmvb"];
    static readonly string[] ArchiveExt = ["zip", "rar", "7z", "tar", "gz", "bz2", "xz", "iso"];

    public static string CategoryName(Category c) => c switch
    {
        Category.Shortcut => "快捷方式",
        Category.Folder => "文件夹",
        Category.Document => "文档",
        Category.Image => "图片",
        Category.Music => "音乐",
        Category.Video => "视频",
        Category.Archive => "压缩包",
        Category.Workspace => "工作区",
        _ => "其它",
    };

    public static IReadOnlyList<Category> AllCategories =>
    [
        Category.Shortcut, Category.Folder, Category.Document, Category.Image,
        Category.Music, Category.Video, Category.Archive, Category.Other,
    ];

    public static List<DesktopItem> Scan()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        var items = new List<DesktopItem>();
        foreach (var root in new[] { desktop, publicDesktop })
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(entry);
                if (name is "desktop.ini" or "Desktop.ini") continue;
                var isDirectory = Directory.Exists(entry);
                items.Add(new DesktopItem(entry, name, Classify(entry, isDirectory), isDirectory));
            }
        }
        AppendShellSpecialItems(items);
        // 同名项（用户桌面与公共桌面重名）只保留一份
        var result = items
            .GroupBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(i => i.Cat)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AppendWorkspaceItems(result);
        return result;
    }

    public static string WorkspaceDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SuperDock", "Workspace");

    public static void EnsureWorkspaceDirectory()
    {
        try { Directory.CreateDirectory(WorkspaceDirectory); } catch { }
    }

    public static bool IsWindowPath(string path) => path.StartsWith("window:", StringComparison.Ordinal);

    public static IntPtr WindowHandleOf(string path)
    {
        if (!IsWindowPath(path)) return IntPtr.Zero;
        return long.TryParse(path[7..], out var value) ? new IntPtr(value) : IntPtr.Zero;
    }

    static void AppendWorkspaceItems(List<DesktopItem> items)
    {
        try
        {
            var workspace = WorkspaceDirectory;
            if (Directory.Exists(workspace))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(workspace))
                {
                    var name = Path.GetFileName(entry);
                    if (name is "desktop.ini" or "Desktop.ini") continue;
                    var isDirectory = Directory.Exists(entry);
                    items.Add(new DesktopItem(entry, name, Category.Workspace, isDirectory));
                }
            }
        }
        catch { /* 工作区目录异常不影响桌面扫描 */ }
        try
        {
            foreach (var window in RunningWindows.ListWindows())
            {
                if (string.IsNullOrWhiteSpace(window.Title)) continue;
                items.Add(new DesktopItem($"window:{window.Handle.ToInt64()}", window.Title, Category.Workspace, false, window.ProcessPath));
            }
        }
        catch { /* 打开窗口枚举失败不影响桌面扫描 */ }
    }

    public static string WorkspaceWindowsSignature()
    {
        try
        {
            return string.Join("|", RunningWindows.ListWindows().Select(w => $"{w.Handle.ToInt64()}:{w.Title}"));
        }
        catch { return string.Empty; }
    }

    public static void ImportIntoWorkspace(IEnumerable<string> paths)
    {
        EnsureWorkspaceDirectory();
        var workspace = Path.GetFullPath(WorkspaceDirectory);
        var desktop = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        var publicDesktop = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
        foreach (var source in paths)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(source)) continue;
                var full = Path.GetFullPath(source);
                if (full.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(full, workspace, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(full) && !Directory.Exists(full)) continue;
                var isDirectory = Directory.Exists(full);
                var target = UniqueTarget(Path.Combine(workspace, Path.GetFileName(full)), isDirectory);
                var fromDesktop = full.StartsWith(desktop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    || full.StartsWith(publicDesktop + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (fromDesktop)
                {
                    if (isDirectory) Directory.Move(full, target); else File.Move(full, target);
                }
                else if (isDirectory)
                {
                    CopyDirectory(full, target);
                }
                else
                {
                    File.Copy(full, target, overwrite: false);
                }
            }
            catch (Exception ex)
            {
                ActivityStore.Write("移入工作区失败", message: $"{source}: {ex.Message}", error: ex);
            }
        }
    }

    static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: false);
        foreach (var directory in Directory.EnumerateDirectories(sourceDir))
            CopyDirectory(directory, Path.Combine(targetDir, Path.GetFileName(directory)));
    }

    /// <summary>
    /// 枚举桌面 Shell 命名空间，补充此电脑/回收站等虚拟系统图标（分类到快捷方式）。
    /// 这些项不在文件系统里，纯目录枚举看不到。
    /// </summary>
    static void AppendShellSpecialItems(List<DesktopItem> items)
    {
        try
        {
            var seen = new HashSet<string>(items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
            if (SHGetDesktopFolderNs(out var ns) != 0) return;
            try
            {
                if (ns.EnumObjects(IntPtr.Zero, 0xE0 /*SHCONTF_FOLDERS|NONFOLDERS|INCLUDEHIDDEN*/, out var en) != 0 || en == null) return;
                while (en.Next(1, out var pidl, out _) == 0 && pidl != IntPtr.Zero)
                {
                    try
                    {
                        var path = new StringBuilder(1024);
                        var isFs = SHGetPathFromIDList(pidl, path) && path.Length > 0;
                        var desktopRoots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory) };
                        if (isFs && desktopRoots.Any(r => path.ToString()!.StartsWith(r, StringComparison.OrdinalIgnoreCase)))
                            continue; // 桌面文件夹里的项已扫描过
                        var display = DisplayNameFromPidl(ns, pidl, 0 /*SHGDN_NORMAL*/);
                        var parse = DisplayNameFromPidl(ns, pidl, 0x8000 /*SHGDN_FORPARSING*/);
                        if (string.IsNullOrEmpty(display) || seen.Contains(display)) continue;
                        if (VirtualBlacklist.Contains(display)) continue; // 控制面板/图库/库等用户不需要的项
                        seen.Add(display);
                        // 虚拟系统项（此电脑/回收站等）归快捷方式；特殊文件夹链接（Admin/音乐/下载等）按目录归类
                        var cat = isFs ? Classify(path.ToString()!, Directory.Exists(path.ToString()!)) : Category.Shortcut;
                        var isDir = isFs && Directory.Exists(path.ToString()!);
                        items.Add(new DesktopItem(isFs ? path.ToString()! : (parse ?? display), display, cat, isDir));
                    }
                    finally { ILFree(pidl); }
                }
            }
            finally { Marshal.ReleaseComObject(ns); }
        }
        catch { /* 虚拟项枚举失败不影响文件项 */ }
    }

    static string? DisplayNameFromPidl(NsShellFolder folder, IntPtr pidl, uint flags)
    {
        var buf = Marshal.AllocHGlobal(512);
        try
        {
            if (folder.GetDisplayNameOf(pidl, flags, buf) != 0) return null;
            var type = Marshal.ReadInt32(buf);
            return type switch
            {
                0 /*WSTR*/ => ReadCoStr(buf),
                1 /*OFFSET*/ => Marshal.PtrToStringAnsi(IntPtr.Add(pidl, Marshal.ReadInt32(buf, 8))),
                2 /*CSTR*/ => Marshal.PtrToStringAnsi(buf + 8),
                _ => null,
            };
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static string? ReadCoStr(IntPtr strret)
    {
        var p = Marshal.ReadIntPtr(strret, 8);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [ComImport]
    [Guid("000214E6-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface NsShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string name, out uint eaten, out IntPtr pidl, out uint attrs);
        [PreserveSig] int EnumObjects(IntPtr hwnd, uint flags, out IEnumIDListNs en);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int CompareIDs(IntPtr lParam, IntPtr pidl1, IntPtr pidl2);
        [PreserveSig] int CreateViewObject(IntPtr hwnd, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributesOf(uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl, ref uint attrs);
        [PreserveSig] int GetUIObjectOf(IntPtr hwnd, uint cidl, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] apidl, ref Guid riid, ref uint reserved, out IntPtr ppv);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, IntPtr strret);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr ppidlOut);
    }

    [ComImport]
    [Guid("000214F2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumIDListNs
    {
        [PreserveSig] int Next(uint celt, out IntPtr rgelt, out uint fetched);
        [PreserveSig] int Skip(uint celt);
        [PreserveSig] int Reset();
        [PreserveSig] int Clone(out IEnumIDListNs other);
    }

    [DllImport("shell32.dll", PreserveSig = true, EntryPoint = "SHGetDesktopFolder")]
    static extern int SHGetDesktopFolderNs(out NsShellFolder ppshf);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool SHGetPathFromIDList(IntPtr pidl, StringBuilder path);

    [DllImport("shell32.dll")]
    static extern void ILFree(IntPtr pidl);

    static Category Classify(string path, bool isDirectory)
    {
        if (isDirectory) return Category.Folder;
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if (ext is "lnk" or "url") return Category.Shortcut;
        if (DocumentExt.Contains(ext)) return Category.Document;
        if (ImageExt.Contains(ext)) return Category.Image;
        if (MusicExt.Contains(ext)) return Category.Music;
        if (VideoExt.Contains(ext)) return Category.Video;
        if (ArchiveExt.Contains(ext)) return Category.Archive;
        return Category.Other;
    }

    /// <summary>把桌面文件按分类移入桌面上的分类文件夹，返回 (移动数量, 跳过数量)。</summary>
    public static (int Moved, int Skipped) Organize(bool includeShortcuts)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
        var items = Scan();
        var moves = new List<ManifestEntry>();
        var moved = 0;
        var skipped = 0;
        foreach (var item in items)
        {
            if (!includeShortcuts && item.Cat == Category.Shortcut) { skipped++; continue; }
            // 与分类文件夹同名的目录会撞目标名，跳过
            if (item.IsDirectory && string.Equals(item.Name, CategoryName(item.Cat), StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }
            if (item.FullPath.StartsWith(desktop, StringComparison.OrdinalIgnoreCase) is false) { skipped++; continue; }
            var targetDir = Path.Combine(desktop, CategoryName(item.Cat));
            try
            {
                Directory.CreateDirectory(targetDir);
                var target = Path.Combine(targetDir, item.Name);
                target = UniqueTarget(target, item.IsDirectory);
                if (item.IsDirectory) Directory.Move(item.FullPath, target);
                else File.Move(item.FullPath, target);
                moves.Add(new ManifestEntry(item.FullPath, target));
                moved++;
            }
            catch
            {
                skipped++; // 文件被占用等情况：留给下一次
            }
        }
        if (moves.Count > 0) SaveManifest(moves);
        return (moved, skipped);
    }

    static string UniqueTarget(string target, bool isDirectory)
    {
        if (!File.Exists(target) && !Directory.Exists(target)) return target;
        var stem = isDirectory ? target : Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target));
        var ext = isDirectory ? "" : Path.GetExtension(target);
        for (var i = 2; i < 999; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        return target;
    }

    /// <summary>还原上次收纳：按清单逐项移回，再清理空分类文件夹。</summary>
    public static (int Restored, int Failed) UndoLast()
    {
        var entries = LoadManifest();
        var restored = 0;
        var failed = 0;
        foreach (var entry in entries.AsEnumerable().Reverse())
        {
            try
            {
                if (File.Exists(entry.NewPath) && !File.Exists(entry.OriginalPath)) { File.Move(entry.NewPath, entry.OriginalPath); restored++; }
                else if (Directory.Exists(entry.NewPath) && !Directory.Exists(entry.OriginalPath)) { Directory.Move(entry.NewPath, entry.OriginalPath); restored++; }
                else failed++;
            }
            catch
            {
                failed++;
            }
        }
        if (restored > 0)
        {
            // 清掉空的分类文件夹
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
            foreach (var category in AllCategories)
            {
                var dir = Path.Combine(desktop, CategoryName(category));
                try
                {
                    if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                }
                catch
                {
                    // 删除失败不影响还原
                }
            }
            try { File.Delete(ManifestFile); } catch { }
        }
        return (restored, failed);
    }

    public static bool IsZipArchive(string path) =>
        Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>把 zip 解压到与压缩包同名的文件夹；不会把内容散落到当前目录。</summary>
    public static (bool Ok, string Result) ExtractZipToFolder(string path)
    {
        try
        {
            if (!File.Exists(path)) return (false, "压缩包不存在");
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return (false, "无法确定解压位置");
            var target = UniqueTarget(Path.Combine(dir, Path.GetFileNameWithoutExtension(path)), isDirectory: true);
            Directory.CreateDirectory(target);
            try
            {
                ZipFile.ExtractToDirectory(path, target);
                return (true, target);
            }
            catch
            {
                try { if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public static bool HasManifest => File.Exists(ManifestFile);

    static void SaveManifest(List<ManifestEntry> moves)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ManifestFile)!);
            File.WriteAllText(ManifestFile, JsonSerializer.Serialize(moves));
        }
        catch
        {
            // 清单只是还原用的便利功能
        }
    }

    static List<ManifestEntry> LoadManifest()
    {
        try
        {
            if (!File.Exists(ManifestFile)) return [];
            return JsonSerializer.Deserialize<List<ManifestEntry>>(File.ReadAllText(ManifestFile)) ?? [];
        }
        catch
        {
            return [];
        }
    }

    sealed record ManifestEntry(string OriginalPath, string NewPath);
}
