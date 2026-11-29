using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using System.Security.Principal;
using PCPorter.Migration.Backup;

namespace PCPorter.Migration.Items;

/// <summary>One screen's pixels, top row first, 4 bytes per pixel (blue, green, red, unused).</summary>
public sealed record ScreenImage(int Width, int Height, byte[] Bgra);

/// <summary>An icon on the desktop and where it sat (pixels from the desktop's top left).</summary>
public sealed record DesktopIcon(string Name, int X, int Y);

public sealed record DesktopCapture(IReadOnlyList<ScreenImage> Screens, IReadOnlyList<DesktopIcon> Icons);

/// <summary>Takes the desktop "photo" of the account PCPorter runs as (running old PC only; it sees only its own session).</summary>
public interface IDesktopCapturer
{
    string? AccountSid { get; }
    DesktopCapture Capture();
}

/// <summary>Item "desktop-photo", key "photo".</summary>
/// <param name="Screenshots">PNG files relative to the backup folder.</param>
/// <param name="Resolution">Of the whole desktop (all screens side by side), for the "different resolution" warning.</param>
public sealed record DesktopPhotoPayload(string User, IReadOnlyList<string> Screenshots, IReadOnlyList<DesktopIcon> Icons, string? Resolution);

/// <summary>
/// The desktop "photo" (plan 7.5): screenshots of the old desktop and the icon positions, shown beside the new desktop
/// after the move. Running old PC only (a screenshot needs the signed-in session); from an old drive the icon layout
/// kept by the Explorer settings group is all there is.
/// </summary>
public sealed class DesktopPhotoItem(IDesktopCapturer? capturer = null) : IBackupItem, IRestorePreview
{
    public const string ItemId = "desktop-photo", PayloadKey = "photo";
    const long MaxPixels = 64L << 20;

    public string Id => ItemId;
    public ItemCategory Category => ItemCategory.Settings;

    public IReadOnlyList<PlanEntry> Inventory(BackupContext context, CancellationToken ct) =>
        [new PlanEntry(Id, PayloadKey, "A photo of the old desktop", Selected: Live(context) is not null,
            Note: Live(context) is null ? "Only from the running old PC, signed in as the user whose desktop it is." : null)];

    /// <summary>The backed-up user whose desktop the capturer sees, when this is the running old PC.</summary>
    Collectors.Sources.UserProfile? Live(BackupContext context) =>
        context.Source.Kind == SourceKind.Live && context.OldPc is { IsLive: true } pc && capturer?.AccountSid is { } sid
            ? Settings.SettingsItem.For(context, new Settings.SettingsTools()).Users.FirstOrDefault(u => u.Sid.Equals(sid, StringComparison.OrdinalIgnoreCase))
            : null;

    /// <summary>The old desktop's photo beside the new one (best effort, plan 7.5); nothing is written.</summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return [];
        var p = ItemJson.Read<DesktopPhotoPayload>(json);
        return [new RestoreAction(Id, PayloadKey, $"Show {p.User}'s old desktop beside the new one", json, p.Screenshots.Count > 0)
        {
            Group = PayloadKey, GroupLabel = "Desktop photo", Locked = p.Screenshots.Count == 0,
            Reason = p.Resolution is { } r ? $"Taken at {r}; icon positions are compared with the new screen." : "No screenshot was taken (the old PC was not running).",
        }];
    }

    public ItemResult Backup(BackupContext context, BackupStore store, IReadOnlyList<PlanEntry> selected, CancellationToken ct)
    {
        if (selected.Count == 0) return ItemResult.Ok;
        if (Live(context) is not { } user)
            return new ItemResult(["The desktop photo needs the running old PC; the desktop icon layout is kept with the Explorer settings."]);
        var capture = capturer!.Capture();
        var folder = Path.Combine(context.BackupFolder, ItemId, NameMap.Safe(user.UserName).Name);
        Directory.CreateDirectory(folder);
        var shots = new List<string>();
        foreach (var screen in capture.Screens.Where(s => s.Width > 0 && s.Height > 0 && (long)s.Width * s.Height <= MaxPixels && s.Bgra.Length >= s.Width * s.Height * 4))
        {
            var file = Path.Combine(folder, $"screen-{shots.Count + 1}.png");
            File.WriteAllBytes(file + Copier.PartialSuffix, Png.Encode(screen));
            File.Move(file + Copier.PartialSuffix, file, overwrite: true);
            shots.Add(Path.GetRelativePath(context.BackupFolder, file));
        }
        int width = capture.Screens.Sum(s => s.Width), height = capture.Screens.Select(s => s.Height).DefaultIfEmpty().Max();
        store.SavePayload(Id, PayloadKey, ItemJson.Write(new DesktopPhotoPayload(user.UserName, shots, capture.Icons, width > 0 ? $"{width}x{height}" : null)));
        return ItemResult.Ok;
    }
}

/// <summary>A minimal PNG writer (8-bit RGB, no filter, zlib): enough for screenshots, no image library needed.</summary>
public static class Png
{
    public static byte[] Encode(ScreenImage image)
    {
        int w = image.Width, h = image.Height;
        var raw = new byte[h * (1 + w * 3)];
        for (int y = 0, o = 0; y < h; y++)
        {
            raw[o++] = 0;                                       // filter: none
            for (int x = 0, i = (y * w) * 4; x < w; x++, i += 4)
            {
                raw[o++] = image.Bgra[i + 2];
                raw[o++] = image.Bgra[i + 1];
                raw[o++] = image.Bgra[i];
            }
        }
        using var data = new MemoryStream();
        using (var z = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);

        using var png = new MemoryStream();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, w);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), h);
        header[8] = 8;                                          // bit depth
        header[9] = 2;                                          // colour type: RGB
        Chunk(png, "IHDR"u8, header);
        Chunk(png, "IDAT"u8, data.ToArray());
        Chunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    static void Chunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> body)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, body.Length);
        s.Write(four);
        var crc = new Crc32();
        crc.Append(type);
        crc.Append(body);
        s.Write(type);
        s.Write(body);
        BinaryPrimitives.WriteUInt32BigEndian(four, crc.GetCurrentHashAsUInt32());
        s.Write(four);
    }
}

/// <summary>
/// The real capturer: a GDI copy of the whole virtual screen (all monitors, as one image), taken in this process's
/// session. Icon positions come from the registry layout for now (IFolderView reading lands with restore task 4.6).
/// Never run by the tests.
/// </summary>
public sealed class ScreenCapturer : IDesktopCapturer
{
    public string? AccountSid => WindowsIdentity.GetCurrent().User?.Value;

    public DesktopCapture Capture()
    {
        int x = GetSystemMetrics(76), y = GetSystemMetrics(77), w = GetSystemMetrics(78), h = GetSystemMetrics(79);    // SM_X/Y/CX/CYVIRTUALSCREEN
        if (w <= 0 || h <= 0) return new DesktopCapture([], []);
        var screen = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(dc, bitmap);
        try
        {
            if (!BitBlt(dc, 0, 0, w, h, screen, x, y, 0x00CC0020 | 0x40000000)) return new DesktopCapture([], []);     // SRCCOPY | CAPTUREBLT
            var info = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var pixels = new byte[w * h * 4];
            SelectObject(dc, old);
            return GetDIBits(dc, bitmap, 0, (uint)h, pixels, ref info, 0) == h ? new DesktopCapture([new ScreenImage(w, h, pixels)], []) : new DesktopCapture([], []);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(dc);
            _ = ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    const string U = "user32.dll", G = "gdi32.dll";
    [DllImport(U)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int GetSystemMetrics(int index);
    [DllImport(U)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport(U)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool DeleteObject(IntPtr obj);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)] static extern bool DeleteDC(IntPtr dc);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport(G)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFOHEADER info, uint usage);
}
