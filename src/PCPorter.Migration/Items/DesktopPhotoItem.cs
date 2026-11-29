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

/// <summary>An old desktop icon for the Results page: where it sat and whether the new desktop has it.</summary>
public sealed record DesktopCompareIcon(string Name, int X, int Y, bool OnNewDesktop);

/// <summary>The old desktop beside the new one (plan 7.5): the screenshots (relative to the backup folder) and the icons.</summary>
public sealed record DesktopCompare(string User, IReadOnlyList<string> Screenshots, string? OldResolution, IReadOnlyList<DesktopCompareIcon> Icons);

/// <summary>
/// The desktop "photo" (plan 7.5): screenshots of the old desktop and the icon positions, shown beside the new desktop
/// after the move. Running old PC only (a screenshot needs the signed-in session); from an old drive the icon layout
/// kept by the Explorer settings group is all there is.
/// </summary>
public sealed class DesktopPhotoItem(IDesktopCapturer? capturer = null) : IBackupItem, IRestoreItem
{
    public const string ItemId = "desktop-photo", PayloadKey = "photo", LayoutKey = "layout";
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

    /// <summary>
    /// The old desktop's photo beside the new one (best effort, plan 7.5: shown on the Results page, nothing to restore),
    /// and the icon positions, put back by the sign-in step (task 4.6) for the old user paired with the signed-in account.
    /// </summary>
    public IReadOnlyList<RestoreAction> Preview(RestoreContext context, CancellationToken ct)
    {
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return [];
        var p = ItemJson.Read<DesktopPhotoPayload>(json);
        var list = new List<RestoreAction>
        {
            new(Id, PayloadKey, $"Show {p.User}'s old desktop beside the new one", json, false)
            {
                Group = PayloadKey, GroupLabel = "Desktop photo", Locked = true,
                Reason = p.Screenshots.Count == 0 ? "No screenshot was taken (the old PC was not running)."
                    : p.Resolution is { } r ? $"Taken at {r}; shown on the Results page beside the new desktop." : "Shown on the Results page beside the new desktop.",
            },
        };
        if (p.Icons.Count > 0)
        {
            var (now, why) = Migration.Restore.RestorePreviews.SettingsFor(context, null, p.User);
            if (now && !context.Target.CallerIsUser) (now, why) = (false, $"Put back when {p.User}'s account signs in and opens PCPorter (Finish my move): PCPorter runs as another account now.");
            list.Add(new RestoreAction(Id, LayoutKey, $"Put {p.User}'s desktop icons where they were", json, now)
            {
                Group = PayloadKey, GroupLabel = "Desktop photo", Locked = !now,
                Reason = why ?? "After you sign out and in again (Explorer would overwrite them before). Skipped when this screen's resolution differs.",
            });
        }
        return list;
    }

    // ---- restore (task 4.6) ----

    /// <summary>The sign-out-first group: the icon positions are set in the running Explorer after the next sign-in.</summary>
    public RestorePhase Phase => RestorePhase.AfterSignIn;

    /// <summary>
    /// The icons that are on the new desktop (the paired user's Desktop or the Public one; Windows' own items always)
    /// go back where they were, in the running Explorer (a caller operation: Explorer saves the positions itself). The
    /// caller operation leaves them alone when the screen's resolution differs. There is nothing to undo: the files
    /// themselves are undone with the files.
    /// </summary>
    public ActionResult Restore(RestoreContext context, RestoreAction action, CancellationToken ct)
    {
        if (action.Key == PayloadKey) return new ActionResult(true, null, null) { Notes = ["Compare the old desktop with the new one on the Results page."] };
        if (action.Key != LayoutKey) return ActionResult.Failed("Not a desktop step PCPorter knows.");
        if (context.Backup.Payload(Id, PayloadKey) is not { } json) return ActionResult.Failed("The backup does not hold the desktop photo any more.");
        var p = ItemJson.Read<DesktopPhotoPayload>(json);
        if (Migration.Restore.RestorePreviews.PairOf(context, null, p.User) is not { Mode: Migration.Restore.PairMode.Pair } pair)
            return ActionResult.Failed($"{p.User} is not paired with the account signed in now.");
        if (p.Resolution is not { } resolution) return ActionResult.Failed("The old desktop's resolution is unknown, so the icons are not moved.");
        if (!context.Target.CallerIsUser) return ActionResult.Failed($"Sign in as {pair.Account?.Name} and open PCPorter (Finish my move): the icons are placed in your own desktop.");
        var compare = Compare(context, p);
        var here = compare.Icons.Where(i => i.OnNewDesktop).Select(i => (i.Name, i.X, i.Y)).ToList();
        if (here.Count == 0) return new ActionResult(true, null, null) { Notes = ["None of the old desktop's icons are on this desktop."] };
        context.Target.ActAsCaller(Target.CallerOps.PositionDesktopIcons(resolution, here));
        var missing = compare.Icons.Count(i => !i.OnNewDesktop);
        return new ActionResult(true, null, null)
        {
            Notes = [$"{here.Count} desktop icon(s) are back where they were." + (missing > 0 ? $" {missing} were not on this desktop." : "")],
        };
    }

    public void Undo(RestoreContext context, UndoRecord undo, CancellationToken ct) { }

    const string PublicDesktop = @"C:\Users\Public\Desktop";

    /// <summary>
    /// The old desktop against the new one, for the Results page (plan 7.5): the screenshots in the backup, each old
    /// icon with where it was and whether it is on the new desktop, and the old resolution. Reads only.
    /// </summary>
    public static DesktopCompare Compare(RestoreContext context, DesktopPhotoPayload p)
    {
        var pair = Migration.Restore.RestorePreviews.PairOf(context, null, p.User);
        var desktops = new List<string>();
        if (pair is { Mode: Migration.Restore.PairMode.Pair } && pair.Folders.FirstOrDefault(f => f.OldName == "Desktop") is { } d) desktops.Add(d.Effective);
        else if (pair is { Mode: Migration.Restore.PairMode.Pair, Account: { } a }) desktops.Add(Path.Combine(a.ProfilePath, "Desktop"));
        desktops.Add(PublicDesktop);
        bool Here(string name)
        {
            if (name.StartsWith("::{", StringComparison.Ordinal)) return true;                // Windows' own (Recycle Bin, This PC)
            if (name.Length is 0 or > 260 || name is "." or ".." || name.Any(c => char.IsControl(c) || c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|')) return false;
            foreach (var folder in desktops)
                try { if (context.Target.FileExists(Path.Combine(folder, name)) || context.Target.FolderExists(Path.Combine(folder, name))) return true; }
                catch (Target.TargetRefusedException) { }
            return false;
        }
        return new DesktopCompare(p.User, p.Screenshots, p.Resolution, p.Icons.Select(i => new DesktopCompareIcon(i.Name, i.X, i.Y, Here(i.Name))).ToList());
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
/// session, and the desktop icon positions read from the running Explorer's folder view (IFolderView, spike 0.9;
/// <see cref="Target.ShellDesktop"/>). Never run by the tests.
/// </summary>
public sealed class ScreenCapturer : IDesktopCapturer
{
    public string? AccountSid => WindowsIdentity.GetCurrent().User?.Value;

    public DesktopCapture Capture()
    {
        var shot = Screens();
        IReadOnlyList<DesktopIcon> icons;
        try { icons = Target.ShellDesktop.ReadIcons().Select(i => new DesktopIcon(i.Name, i.X, i.Y)).ToList(); }
        catch (Exception e) when (e is InvalidOperationException or COMException or InvalidCastException) { icons = []; }
        return shot with { Icons = icons };
    }

    static DesktopCapture Screens()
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
