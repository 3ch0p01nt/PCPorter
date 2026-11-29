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
    public const string UserPhonebook = @"C:\Users\bob\AppData\Roaming\Microsoft\Network\Connections\Pbk\rasphone.pbk";
    public const string TaskbarPins = @"C:\Users\bob\AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar";
    public const string CustomSound = @"C:\Users\bob\Music\Sounds\chime.wav";
    public const string QuietPlan = "6e0d5e5b-0000-4000-8000-00000000beef";
    public const string UserFonts = @"C:\Users\bob\AppData\Local\Microsoft\Windows\Fonts";
    public const string QuickAccessFile = @"C:\Users\bob\AppData\Roaming\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms";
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
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Lock Screen\Creative", k => k.Num("RotatingLockScreenEnabled", 0))
        // 2.6b Explorer, Quick Access, desktop icons
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", k => k.Num("HideFileExt", 0).Num("Hidden", 1).Num("LaunchTo", 1).Num("TaskbarAl", 0))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer", k => k.Num("ShowFrequent", 0).Num("ShowRecent", 1).Bin("ShellState", 0x24, 0, 0, 0))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\CabinetState", k => k.Num("FullPath", 1))
        .Key(@"Software\Microsoft\Windows\Shell\Bags\1\Desktop", k => k.Bin("IconLayouts", 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 0)
            .Num("IconSize", 48).Num("Mode", 1).Num("FFlags", 0x40200225))
        // 2.6c mouse and keyboard
        .Key(@"Control Panel\Mouse", k => k.Str("MouseSensitivity", "10").Str("MouseSpeed", "1").Str("SwapMouseButtons", "1").Str("DoubleClickSpeed", "500"))
        .Key(@"Control Panel\Cursors", k => k.Str("", "Windows Black").Exp("Arrow", @"%SystemRoot%\cursors\arrow_rl.cur").Num("Scheme Source", 2))
        .Key(@"Control Panel\Keyboard", k => k.Str("KeyboardDelay", "1").Str("KeyboardSpeed", "31").Str("InitialKeyboardIndicators", "2"))
        .Key(@"Control Panel\Desktop", k => k.Str("WheelScrollLines", "5").Str("CursorBlinkRate", "530"))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad", k => k.Num("ScrollDirection", 0).Num("TapsEnabled", 1))
        // 2.6d region, languages, keyboards
        .Key(@"Control Panel\International", k => k.Str("LocaleName", "en-GB").Str("sShortDate", "dd/MM/yyyy").Str("sCurrency", "£").Str("iFirstDayOfWeek", "0"))
        .Key(@"Control Panel\International\Geo", k => k.Str("Nation", "242").Str("Name", "GB"))
        .Key(@"Control Panel\International\User Profile", k => k.Multi("Languages", "en-GB", "de-DE"))
        .Key(@"Control Panel\International\User Profile\en-GB", k => k.Num("0809:00000809", 1))
        .Key(@"Control Panel\International\User Profile\de-DE", k => k.Num("0407:00000407", 2))
        .Key(@"Keyboard Layout\Preload", k => k.Str("1", "00000809").Str("2", "00000407"))
        .Key(@"Keyboard Layout\Toggle", k => k.Str("Hotkey", "1"))
        // 2.6e accessibility
        .Key(@"Control Panel\Accessibility\StickyKeys", k => k.Str("Flags", "506"))
        .Key(@"Control Panel\Accessibility\HighContrast", k => k.Str("Flags", "126").Str("High Contrast Scheme", "High Contrast Black"))
        .Key(@"Software\Microsoft\Accessibility", k => k.Num("TextScaleFactor", 125))
        .Key(@"Software\Microsoft\ScreenMagnifier", k => k.Num("Magnification", 200).Num("FollowCaret", 1))
        .Key(@"Software\Microsoft\Narrator\NoRoam", k => k.Num("SpeechSpeed", 12))
        .Key(@"Software\Microsoft\Windows NT\CurrentVersion\Accessibility", k => k.Str("Configuration", "magnifierpane"))
        // 2.6f environment (next to the logon script the persistence tests plant) and fonts
        .Key("Environment", k => k.Exp("Path", @"%USERPROFILE%\AppData\Local\Programs\Python\Python312\;%USERPROFILE%\bin;;")
            .Exp("TEMP", @"%USERPROFILE%\AppData\Local\Temp").Str("EDITOR", "code").Str("GITHUB_TOKEN", "ghp_" + Canary + "AAAAAAAAAAAAAAAAAAAA")
            .Str("COR_PROFILER", "{11111111-2222-3333-4444-555555555555}"))
        .Key(@"Software\Microsoft\Windows NT\CurrentVersion\Fonts", k => k.Str("Lato Regular (TrueType)", UserFonts + @"\Lato-Regular.ttf")
            .Str("Fira Code (OpenType)", "FiraCode.otf").Str("Bad (TrueType)", UserFonts + @"\bad.ttf").Str("Gone (TrueType)", UserFonts + @"\gone.ttf"))
        // 2.6g sound scheme: changed by bob, one custom sound
        .Key(@"AppEvents\Schemes", k => k.Str("", ".Current"))
        .Key(@"AppEvents\Schemes\Apps\.Default\.Default\.Current", k => k.Exp("", @"%SystemRoot%\media\Windows Background.wav"))
        .Key(@"AppEvents\Schemes\Apps\.Default\.Default\.Default", k => k.Exp("", @"%SystemRoot%\media\Windows Background.wav"))
        .Key(@"AppEvents\Schemes\Apps\.Default\SystemAsterisk\.Current", k => k.Str("", CustomSound))
        .Key(@"AppEvents\Schemes\Apps\Explorer\Navigating\.Current", k => k.Str("", ""))
        // network drive and printer (4.5)
        .Key(@"Network\z", k => k.Str("RemotePath", @"\\nas\photos").Str("UserName", @"nas\bob").Num("ConnectionType", 1))
        .Key(@"Printers\Connections\,,printsrv,Floor2", k => k.Str("Server", @"\\printsrv"))
        // default apps (4.6, checklist only: never written back)
        .Key(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice", k => k.Str("ProgId", "ChromeHTML").Str("Hash", "AbCdEf0123="))
        .Key(@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice", k => k.Str("ProgId", "AcroExch.Document.DC").Str("Hash", "ZyXw9876="));

    /// <summary>The old PC's SYSTEM hive settings: two display configurations, the newer at 2560x1440.</summary>
    static RegSpec SystemSettings(RegSpec hive) => hive
        .Key(@"ControlSet001\Control\Print\Printers\Office Laser", k => k.Str("Port", "IP_192.168.1.50").Str("Printer Driver", "HP Universal Printing PCL 6"))
        .Key(@"ControlSet001\Control\Print\Printers\Microsoft Print to PDF", k => k.Str("Port", "PORTPROMPT:").Str("Printer Driver", "Microsoft Print To PDF"))
        .Key(@"ControlSet001\Control\Power\User\PowerSchemes", k => k.Str("ActivePowerScheme", QuietPlan))
        .Key(@"ControlSet001\Control\Power\User\PowerSchemes\381b4222-f694-41f0-9685-ff5bb260df2e\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da",
            k => k.Num("ACSettingIndex", 1800))
        .Key($@"ControlSet001\Control\Power\User\PowerSchemes\{QuietPlan}", k => k.Exp("FriendlyName", @"@%SystemRoot%\system32\powrprof.dll,-12,Quiet"))
        .Key($@"ControlSet001\Control\Power\User\PowerSchemes\{QuietPlan}\238c9fa8-0aad-41ed-83f4-97be242c8f20\29f6c1db-86da-48c5-9fdb-f2b67b1f44da",
            k => k.Num("ACSettingIndex", 3600).Num("DCSettingIndex", 600))
        .Key(@"ControlSet001\Control\Session Manager\Environment", k => k.Exp("Path", @"%SystemRoot%\system32;%SystemRoot%;C:\Tools\bin")
            .Exp("ComSpec", @"%SystemRoot%\system32\cmd.exe").Str("JAVA_HOME", @"C:\Program Files\Java\jdk-21").Str("NUMBER_OF_PROCESSORS", "8"))
        .Key(@"ControlSet001\Control\GraphicsDrivers\Configuration\SIMULATED_8086_0000_00000000_00020000_0^AAAA", k => k.QNum("Timestamp", 133000000000000000))
        .Key(@"ControlSet001\Control\GraphicsDrivers\Configuration\SIMULATED_8086_0000_00000000_00020000_0^AAAA\00\00", k => k.Num("PrimSurfSize.cx", 1920).Num("PrimSurfSize.cy", 1080))
        .Key(@"ControlSet001\Control\GraphicsDrivers\Configuration\DELA1B2_00_07E8_3C^BBBB", k => k.QNum("Timestamp", 134000000000000000))
        .Key(@"ControlSet001\Control\GraphicsDrivers\Configuration\DELA1B2_00_07E8_3C^BBBB\00\00", k => k.Num("PrimSurfSize.cx", 2560).Num("PrimSurfSize.cy", 1440));

    /// <summary>The files bob's settings point to. Call once, before taking a <see cref="Fingerprint"/>.</summary>
    public void AddSettings()
    {
        File.WriteAllBytes(Long(Wallpaper), JpegBytes);
        Raw(ThemeFile, "[Theme]\r\nDisplayName=Lake\r\n[Control Panel\\Desktop]\r\nWallpaper=" + Wallpaper + "\r\n");
        File.WriteAllBytes(Long($@"C:\ProgramData\Microsoft\Windows\SystemData\{BobSid}\ReadOnly\LockScreen_Z\LockScreen___1920_1080_notdimmed.jpg"), JpegBytes);
        File.WriteAllBytes(Long(QuickAccessFile), [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00, 0x00, 0x3E, 0x00]);      // an OLE compound file
        File.WriteAllBytes(Long(UserFonts + @"\Lato-Regular.ttf"), [0x00, 0x01, 0x00, 0x00, 0x00, 0x10, 0x01, 0x00, 0x00, 0x04, 0x00, 0x00, 0x4C]);
        File.WriteAllBytes(Long(UserFonts + @"\FiraCode.otf"), [.. "OTTO"u8, 0x00, 0x0C, 0x00, 0x80, 0x00, 0x03, 0x00, 0x40]);
        File.WriteAllBytes(Long(UserFonts + @"\Extra.ttc"), [.. "ttcf"u8, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x02]);
        File.WriteAllBytes(Long(UserFonts + @"\bad.ttf"), [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00]);
        Raw(UserFonts + @"\readme.txt", "licence");
        File.WriteAllBytes(Long(CustomSound), [.. "RIFF"u8, 0x24, 0x00, 0x00, 0x00, .. "WAVE"u8, .. "fmt "u8]);
        Raw(UserPhonebook, "[Work VPN]\r\nMEDIA=rastapi\r\nPhoneNumber=vpn.contoso.example\r\nVpnStrategy=7\r\n\r\n[Home]\r\nPhoneNumber=home.example\r\n");
        Raw(@"C:\Windows\System32\drivers\etc\hosts", "# hosts\r\n127.0.0.1 localhost\r\n::1 localhost\r\n10.0.0.5 nas.home  # the NAS\r\n" +
            "0.0.0.0 ads.example\r\n203.0.113.9 www.paypal.com paypal.com\r\n");
        File.WriteAllBytes(Long(@"C:\Users\bob\AppData\Local\Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState\start2.bin"), [0xE2, 0x7A, 0xE1, 0x4B, 0x01, 0x02]);
        TestLnk.Write(At(TaskbarPins + @"\File Explorer.lnk"), @"C:\Windows\explorer.exe");
        TestLnk.Write(At(TaskbarPins + @"\Family Photos.lnk"), @"C:\Program Files\Family Photos\photos.exe");
    }
}
