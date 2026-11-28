namespace PCPorter.TestKit;

/// <summary>
/// bob's Windows settings (plan 7.4, tasks 2.6a-h): the registry values are part of his hive from the start (no other
/// reader looks at them); the files they point to (wallpaper, theme, lock screen picture...) are planted by
/// <see cref="AddSettings"/>. Every path is an old-PC path (C:\...).
/// </summary>
public sealed partial class OldPcDrive
{
    public const string Wallpaper = @"C:\Users\bob\Pictures\Wallpapers\lake.jpg";
    public const string ThemeFile = @"C:\Users\bob\AppData\Local\Microsoft\Windows\Themes\Lake.theme";
    public static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0x00, 0x01];

    static RegSpec BobSettings(RegSpec hive) => hive
        // 2.6a appearance
        .Key(@"Control Panel\Desktop", k => k.Str("WallPaper", Wallpaper).Str("WallpaperStyle", "10").Str("TileWallpaper", "0")
            .Num("LogPixels", 120).Num("Win8DpiScaling", 1).Str("MenuShowDelay", "400"))
        .Key(@"Control Panel\Colors", k => k.Str("Background", "0 99 177").Str("Window", "255 255 255"))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Themes", k => k.Str("CurrentTheme", ThemeFile))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", k => k.Num("AppsUseLightTheme", 0).Num("SystemUsesLightTheme", 0).Num("EnableTransparency", 1))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent", k => k.Num("AccentColorMenu", 0xFFD77800).Bin("AccentPalette", 0x99, 0xEB, 0xFF, 0x00, 0x4C, 0xC2, 0xFF, 0x00))
        .Key(@"Software\Microsoft\Windows\DWM", k => k.Num("AccentColor", 0xFFD77800).Num("ColorPrevalence", 1).Num("Composition", 1))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Lock Screen", k => k.Num("SlideshowEnabled", 0))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Lock Screen\Creative", k => k.Num("RotatingLockScreenEnabled", 0));

    /// <summary>The files bob's settings point to. Call once, before taking a <see cref="Fingerprint"/>.</summary>
    public void AddSettings()
    {
        File.WriteAllBytes(Long(Wallpaper), JpegBytes);
        Raw(ThemeFile, "[Theme]\r\nDisplayName=Lake\r\n[Control Panel\\Desktop]\r\nWallpaper=" + Wallpaper + "\r\n");
        File.WriteAllBytes(Long($@"C:\ProgramData\Microsoft\Windows\SystemData\{BobSid}\ReadOnly\LockScreen_Z\LockScreen___1920_1080_notdimmed.jpg"), JpegBytes);
    }
}
