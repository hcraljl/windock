using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
namespace SuperDock;
internal static class ShellIcons
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource> cache = new(StringComparer.OrdinalIgnoreCase);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string,Lazy<Task<ImageSource?>>> pending=new(StringComparer.OrdinalIgnoreCase);
    static readonly SemaphoreSlim workers=new(3);
    public static ImageSource? Cached(string target)=>cache.GetValueOrDefault(target);
    public static Task<ImageSource?> LoadAsync(string target)=>cache.TryGetValue(target,out var image)?Task.FromResult<ImageSource?>(image):pending.GetOrAdd(target,key=>new Lazy<Task<ImageSource?>>(()=>Task.Run(async()=>{
        await workers.WaitAsync();try{return Load(key);}catch(Exception ex){ActivityStore.Write("图标读取失败",message:ex.Message,error:ex);return null;}finally{workers.Release();}
    }))).Value;
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Info { public IntPtr Icon; public int Index; public uint Attributes; [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Name; [MarshalAs(UnmanagedType.ByValTStr,SizeConst=80)] public string Type; }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] struct Stock { public uint Size; public IntPtr Icon; public int Index,IconIndex; [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)] public string Path; }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern IntPtr SHGetFileInfo(string path,uint attr,out Info info,uint size,uint flags);
    [DllImport("shell32.dll")] static extern int SHGetStockIconInfo(int id,uint flags,ref Stock info);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern int SHDefExtractIcon(string path,int index,uint flags,out IntPtr large,out IntPtr small,uint size);
    [DllImport("shell32.dll")] static extern int SHGetImageList(int size,ref Guid iid,out IntPtr list);
    [DllImport("comctl32.dll")] static extern IntPtr ImageList_GetIcon(IntPtr list,int index,uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);
    static ImageSource? Convert(IntPtr icon)
    {
        if(icon==IntPtr.Zero) return null;
        try { var image=Imaging.CreateBitmapSourceFromHIcon(icon,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());image.Freeze();return image; }
        finally { DestroyIcon(icon); }
    }
    public static ImageSource? Load(string target)
    {
        if(cache.TryGetValue(target,out var existing)) return existing;
        ImageSource? image=null;
        if(target.Equals("shell:RecycleBinFolder",StringComparison.OrdinalIgnoreCase))
        {
            var stock=new Stock {Size=(uint)Marshal.SizeOf<Stock>(),Path=""};
            if(SHGetStockIconInfo(31,0,ref stock)==0) image=Extract(stock.Path,stock.IconIndex);
        }
        else
        {
            var path=ShortcutTarget.Resolve(target);
            if(!File.Exists(path)&&!Directory.Exists(path)) { path=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),target);if(!File.Exists(path))path=Path.Combine(Environment.SystemDirectory,target); }
            if(File.Exists(path)||Directory.Exists(path))
            {
                if(Path.GetExtension(path).Equals(".exe",StringComparison.OrdinalIgnoreCase)) image=Extract(path,0);
                if(image==null && SHGetFileInfo(path,0,out var info,(uint)Marshal.SizeOf<Info>(),0x4000)!=IntPtr.Zero)
                {
                    var iid=new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
                    if(SHGetImageList(4,ref iid,out var list)==0)
                    {
                        try { image=Convert(ImageList_GetIcon(list,info.Index,1)); } finally { Marshal.Release(list); }
                    }
                }
                if(image==null) { SHGetFileInfo(path,0,out var info2,(uint)Marshal.SizeOf<Info>(),0x100);image=Convert(info2.Icon); }
            }
        }
        if(image!=null) cache[target]=image;
        return image;
    }
    public static ImageSource? ForExtension(string extension)
    {
        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext.Length == 0) return null;
        if (!ext.StartsWith('.') && ext != "folder") ext = "." + ext;
        return cache.GetOrAdd("ext:" + ext, _ => LoadExtensionIcon(ext));
    }
    static ImageSource? LoadExtensionIcon(string ext)
    {
        try
        {
            bool folder = ext == "folder";
            var probe = folder ? "folder" : "windock" + ext;
            var attributes = folder ? 0x10u : 0x80u; // FILE_ATTRIBUTE_DIRECTORY / NORMAL
            if (SHGetFileInfo(probe, attributes, out var info, (uint)Marshal.SizeOf<Info>(), 0x100 /*SHGFI_ICON*/ | 0x10 /*SHGFI_USEFILEATTRIBUTES*/) == IntPtr.Zero) return null;
            return Convert(info.Icon);
        }
        catch { return null; }
    }
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct QueryRbInfo { public uint Size; public long TotalBytes; public long ItemCount; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHQueryRecycleBin(string? rootPath, ref QueryRbInfo info);
    static volatile bool recycleHasItems;
    static long recycleNextProbe;
    static int recycleProbe;
    public static bool RecycleBinHasItems()
    {
        // SHQueryRecycleBin 会同步访问 Shell 命名空间，部分机器上可能长时间阻塞，放到后台线程探测。
        if (Environment.TickCount64 >= recycleNextProbe && Interlocked.CompareExchange(ref recycleProbe, 1, 0) == 0)
        {
            recycleNextProbe = Environment.TickCount64 + 3000;
            var thread = new Thread(() =>
            {
                try
                {
                    var info = new QueryRbInfo { Size = (uint)Marshal.SizeOf<QueryRbInfo>() };
                    if (SHQueryRecycleBin(null, ref info) == 0) recycleHasItems = info.ItemCount > 0;
                }
                catch { }
                finally { Interlocked.Exchange(ref recycleProbe, 0); }
            }) { IsBackground = true, Name = "windock-recycle-probe" };
            thread.Start();
        }
        return recycleHasItems;
    }
    static ImageSource? Extract(string path,int index)
    {
        SHDefExtractIcon(Environment.ExpandEnvironmentVariables(path),index,0,out var large,out var small,128);
        if(small!=IntPtr.Zero)DestroyIcon(small);
        return Convert(large);
    }
}

