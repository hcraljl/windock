using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SuperDock;

internal sealed class ClipboardNote
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "text";
    public string Text { get; set; } = "";
    public string? ImageFile { get; set; }
    public string Hash { get; set; } = "";
    public long Time { get; set; }
}

/// <summary>桌面分组「便签」栏：监听系统剪贴板，保存 24 小时内的复制内容；点击便签会重新复制并重置 24 小时有效期。</summary>
internal static class ClipboardNotes
{
    const int MaxNotes = 200;
    const long LifetimeSeconds = 24 * 60 * 60;
    static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuperDock", "Notes");
    static readonly string IndexPath = Path.Combine(Folder, "notes.json");
    static readonly List<ClipboardNote> notes = new();
    static DispatcherTimer? timer;
    static long suppressUntil;
    static uint lastSequence;
    static bool started;
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    public static IReadOnlyList<ClipboardNote> Items => notes;
    public static event Action? Changed;

    public static void Start()
    {
        if (started) return;
        started = true;
        Load();
        Prune(notify: false);
        lastSequence = GetClipboardSequenceNumber();
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        timer.Tick += (_, _) => Poll();
        timer.Start();
    }

    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static void Load()
    {
        try
        {
            if (!File.Exists(IndexPath)) return;
            var loaded = JsonSerializer.Deserialize<List<ClipboardNote>>(File.ReadAllText(IndexPath));
            if (loaded is null) return;
            notes.Clear();
            notes.AddRange(loaded.Where(note => !string.IsNullOrEmpty(note.Id) && note.Time > 0));
        }
        catch { notes.Clear(); }
    }

    static void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(IndexPath, JsonSerializer.Serialize(notes));
        }
        catch { /* 保存失败不影响本次会话内使用 */ }
    }

    static void Prune(bool notify)
    {
        var cutoff = Now() - LifetimeSeconds;
        var removed = false;
        for (var i = notes.Count - 1; i >= 0; i--)
        {
            if (notes[i].Time >= cutoff) continue;
            DeleteImageFile(notes[i]);
            notes.RemoveAt(i);
            removed = true;
        }
        if (!removed) return;
        Save();
        if (notify) Changed?.Invoke();
    }

    static void DeleteImageFile(ClipboardNote note)
    {
        if (string.IsNullOrEmpty(note.ImageFile)) return;
        try { File.Delete(Path.Combine(Folder, note.ImageFile!)); } catch { }
    }

    static void Trim()
    {
        while (notes.Count > MaxNotes)
        {
            var oldest = notes[^1];
            DeleteImageFile(oldest);
            notes.RemoveAt(notes.Count - 1);
        }
    }

    static void Poll()
    {
        try
        {
            Prune(notify: true);
            var sequence = GetClipboardSequenceNumber();
            if (sequence == lastSequence) return;
            lastSequence = sequence;
            if (Environment.TickCount64 < suppressUntil) return;
            var text = "";
            try
            {
                if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                    text = Clipboard.GetText(TextDataFormat.UnicodeText) ?? "";
            }
            catch { }
            var image = ReadClipboardImage();
            var placeholder = IsImagePlaceholder(text);
            if (image is not null && (string.IsNullOrEmpty(text) || placeholder))
            {
                AddClipboardImage(image);
                return;
            }
            if (!string.IsNullOrEmpty(text))
            {
                AddText(text);
                return;
            }
            if (image is not null) AddClipboardImage(image);
        }
        catch { /* 剪贴板被其它程序占用时跳过这一轮 */ }
    }

    static bool IsImagePlaceholder(string text)
    {
        var value = text.Trim();
        return value is "图片" or "[图片]" or "图像" or "[图像]" or "image" or "[image]";
    }

    static BitmapSource? ReadClipboardImage()
    {
        foreach (var format in new[] { "PNG", "image/png" })
        {
            try
            {
                if (!Clipboard.ContainsData(format)) continue;
                var data = Clipboard.GetData(format);
                if (data is null) continue;
                var stream = data as MemoryStream ?? new MemoryStream();
                if (data is not MemoryStream source) CopyTo(data as Stream, stream);
                stream.Position = 0;
                var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count > 0) return decoder.Frames[0];
            }
            catch { }
        }
        try
        {
            if (Clipboard.ContainsImage())
            {
                var image = Clipboard.GetImage();
                if (image is not null) return image;
            }
        }
        catch { }
        try
        {
            var data = Clipboard.GetDataObject();
            if (data is not null && data.GetDataPresent(DataFormats.Bitmap))
            {
                if (data.GetData(DataFormats.Bitmap) is BitmapSource source)
                {
                    if (source.CanFreeze) source.Freeze();
                    return source;
                }
            }
        }
        catch { }
        return null;
    }

    static void CopyTo(Stream? source, MemoryStream target)
    {
        if (source is null) return;
        if (source.CanSeek) source.Position = 0;
        source.CopyTo(target);
    }

    static void AddClipboardImage(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var bytes = stream.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        AddImage(bytes, hash);
    }

    static void AddText(string text)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        AddOrTouch("text", hash, () => new ClipboardNote { Text = text });
    }

    static void AddImage(byte[] bytes, string hash)
    {
        AddOrTouch("image", hash, () =>
        {
            Directory.CreateDirectory(Folder);
            var file = "img_" + Guid.NewGuid().ToString("N") + ".png";
            File.WriteAllBytes(Path.Combine(Folder, file), bytes);
            return new ClipboardNote { ImageFile = file };
        });
    }

    static void AddOrTouch(string kind, string hash, Func<ClipboardNote> create)
    {
        var existing = notes.FirstOrDefault(note => note.Kind == kind && note.Hash == hash);
        if (existing is not null)
        {
            existing.Time = Now();
            notes.Remove(existing);
            notes.Insert(0, existing);
        }
        else
        {
            var note = create();
            note.Id = Guid.NewGuid().ToString("N");
            note.Kind = kind;
            note.Hash = hash;
            note.Time = Now();
            notes.Insert(0, note);
        }
        Trim();
        Save();
        Changed?.Invoke();
    }

    public static void Restore(ClipboardNote note)
    {
        try
        {
            suppressUntil = Environment.TickCount64 + 1500;
            var copied = false;
            for (var attempt = 0; attempt < 5 && !copied; attempt++)
            {
                try
                {
                    if (note.Kind == "image")
                    {
                        var bitmap = LoadBitmap(note);
                        if (bitmap is null) return;
                        Clipboard.SetImage(bitmap);
                    }
                    else
                    {
                        Clipboard.SetText(note.Text);
                    }
                    copied = true;
                }
                catch { Thread.Sleep(40); }
            }
            if (!copied) return;
            lastSequence = GetClipboardSequenceNumber();
            note.Time = Now();
            notes.Remove(note);
            notes.Insert(0, note);
            Save();
            Changed?.Invoke();
        }
        catch { }
    }

    public static void Remove(ClipboardNote note)
    {
        if (!notes.Remove(note)) return;
        DeleteImageFile(note);
        Save();
        Changed?.Invoke();
    }

    public static BitmapSource? LoadBitmap(ClipboardNote note)
    {
        if (string.IsNullOrEmpty(note.ImageFile)) return null;
        try
        {
            var path = Path.Combine(Folder, note.ImageFile!);
            if (!File.Exists(path)) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }
}
