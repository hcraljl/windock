using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SuperDock;

/// <summary>图片/视频使用 Shell 缩略图，失败时由 ShellIcons 兜底。</summary>
internal static class ShellThumb
{
    static readonly HashSet<string> ThumbExt = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".heic", ".ico",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".webm", ".flv"
    };

    public static bool CanThumbnail(string path) => ThumbExt.Contains(Path.GetExtension(path));

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(SIZE size, uint flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SIZE { public int cx, cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    static extern bool DeleteObject(IntPtr hObject);

    public static ImageSource? Get(string path, int size)
    {
        IShellItemImageFactory? factory = null;
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out factory) != 0 || factory == null) return null;
            // 只取缓存缩略图，避免网络/慢盘或损坏文件在 UI 线程卡住。
            if (factory.GetImage(new SIZE { cx = size, cy = size }, 0x00000008 /*SIIGBF_THUMBNAILONLY*/ | 0x00000004 /*SIIGBF_INCACHEONLY*/, out var hbitmap) != 0 || hbitmap == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHBitmap(hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally { DeleteObject(hbitmap); }
        }
        catch { return null; }
        finally { if (factory != null) Marshal.ReleaseComObject(factory); }
    }
}
