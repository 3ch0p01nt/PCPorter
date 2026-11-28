namespace PCPorter.TestKit;

/// <summary>
/// Per-app data of plan 7.3 (task 2.5b), planted on demand: one or more files per rule, the things a rule must leave
/// out (an Outlook OST, a macro template, a program under a data name) and game saves for the Ludusavi rules.
/// Every path is an old-PC path (C:\...).
/// </summary>
public sealed partial class OldPcDrive
{
    /// <summary>A small manifest in the Ludusavi format for the fixture's own games.</summary>
    public const string FixtureGames = """
        Contoso Quest:
          files:
            <home>/Saved Games/Contoso Quest:
              tags:
                - save
          steam:
            id: 440
        Racer:
          files:
            <winDocuments>/My Games/Racer:
              tags:
                - save
            <base>/settings.ini:
              tags:
                - config
        """;

    /// <summary>Steam's appmanifest for Team Fortress 2 as Steam writes it (tabs, quoted keys, a non-ASCII name).</summary>
    public const string Tf2Manifest = "\"AppState\"\n{\n\t\"appid\"\t\t\"440\"\n\t\"Universe\"\t\t\"1\"\n\t\"name\"\t\t\"Team Fortress 2\u2122\"\n" +
        "\t\"StateFlags\"\t\t\"4\"\n\t\"installdir\"\t\t\"Team Fortress 2\"\n\t\"SizeOnDisk\"\t\t\"27136446362\"\n\t\"InstalledDepots\"\n\t{\n" +
        "\t\t\"441\"\n\t\t{\n\t\t\t\"manifest\"\t\t\"8115433497545432367\"\n\t\t}\n\t}\n}\n";

    /// <summary>Steam with three libraries (one on another drive of the old PC) and Epic with one game.</summary>
    public void AddGameLibraries()
    {
        Raw(@"C:\Program Files (x86)\Steam\steamapps\libraryfolders.vdf",
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Program Files (x86)\\\\Steam\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"440\"\t\t\"27136446362\"\n\t\t}\n\t}\n" +
            "\t\"1\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"620\"\t\t\"12000000000\"\n\t\t}\n\t}\n" +
            "\t\"2\"\n\t{\n\t\t\"path\"\t\t\"C:\\\\Games\\\\SteamLibrary\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"1145360\"\t\t\"15000000000\"\n\t\t}\n\t}\n}\n");
        File.WriteAllBytes(Long(@"C:\Program Files (x86)\Steam\steamapps\appmanifest_440.acf"), System.Text.Encoding.UTF8.GetBytes(Tf2Manifest));
        Raw(@"C:\Program Files (x86)\Steam\steamapps\appmanifest_9.acf", "not a manifest");
        Raw(@"C:\Games\SteamLibrary\steamapps\appmanifest_1145360.acf", "\"AppState\"\n{\n\t\"appid\"\t\t\"1145360\"\n\t\"name\"\t\t\"Hades\"\n\t\"installdir\"\t\t\"Hades\"\n}\n");
        Raw(@"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\0A1B2C3D.item",
            """{ "FormatVersion": 0, "DisplayName": "Rocket League", "AppName": "Sugar", "InstallLocation": "C:\\Program Files\\Epic Games\\rocketleague", }""");
        Raw(@"C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\broken.item", "{ not json");
        Raw(@"C:\ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat",
            """{"InstallationList":[{"InstallLocation":"C:\\Program Files\\Epic Games\\rocketleague","AppName":"Sugar"}]}""");
    }

    public void AddAppData()
    {
        const string Bob = @"C:\Users\bob\";
        Raw(Bob + @"AppData\Roaming\Microsoft\Signatures\Work.htm", "<p>Bob</p>");
        Raw(Bob + @"Documents\Outlook Files\bob.pst", "!BDN pst");
        Raw(Bob + @"AppData\Local\Microsoft\Outlook\archive.pst", "!BDN old pst");
        Raw(Bob + @"AppData\Local\Microsoft\Outlook\bob@example.com.ost", "!BDN ost");
        Raw(Bob + @"AppData\Roaming\Thunderbird\profiles.ini", "[Profile0]\nPath=Profiles/abcd.default");
        Raw(Bob + @"AppData\Roaming\Thunderbird\Profiles\abcd.default\prefs.js", "user_pref(\"mail.x\", 1);");
        Raw(Bob + @"AppData\Roaming\Thunderbird\Profiles\abcd.default\Mail\Local Folders\Inbox", "From - x");
        Raw(Bob + @"AppData\Roaming\Thunderbird\Crash Reports\events\1.txt", "crash");
        Raw(Bob + @"Documents\OneNote Notebooks\Home\Recipes.one", "onenote");
        Raw(Bob + @"AppData\Roaming\Microsoft\UProof\CUSTOM.DIC", "PCPorter\nexFAT");
        Raw(Bob + @"AppData\Roaming\Microsoft\Templates\Normal.dotm", "PK word template with macros");
        Raw(Bob + @"Documents\Custom Office Templates\Letter.dotx", "PK letter template");
        Raw(Bob + @"Documents\PowerToys\Backup\settings_133.ptb", "powertoys backup");
        Raw(Bob + @".gitconfig", "[user]\n\tname = Bob");
        Raw(Bob + @".ssh\config", "Host example");
        Raw(Bob + @".ssh\id_ed25519", "-----BEGIN OPENSSH PRIVATE KEY-----");
        Raw(Bob + @"AppData\Roaming\vlc\vlcrc", "[main]");
        Raw(Bob + @"AppData\Roaming\vlc\ml.xspf", "<playlist/>");
        File.WriteAllBytes(Long(Bob + @"AppData\Roaming\vlc\party.xspf"), [0x4D, 0x5A, 0x90, 0x00]);      // a program named like a playlist
        Raw(Bob + @"Music\Playlists\Road trip.wpl", "<smil/>");
        Raw(Bob + @"Saved Games\Contoso Quest\slot1.sav", "save");
        Raw(Bob + @"Documents\My Games\Racer\profile.cfg", "save");
        Raw(Bob + @"AppData\LocalLow\Team Cherry\Hollow Knight\user1.dat", "knight save");
        Raw(Bob + @"AppData\LocalLow\Team Cherry\Hollow Knight\output_log.txt", "log, not a save");
        Raw(Bob + @"AppData\LocalLow\Other Studio\Other Game\cache.bin", "not in any rule");
    }
}
