# App rule files (`rules\apps\*.json`)

An app rule tells PCPorter's backup what belongs to one app in a user's profile: which files to take (also from
`AppData\Local`, which is otherwise left out), which folders to leave out and why, which registry keys hold its
settings, and which programs to close before its data is restored. The format follows the idea of USMT's MigApp.xml,
as plain JSON.

PCPorter ships its own rules inside the program (they cannot be replaced on disk). The owner can add rules as
`*.json` files in a `rules\apps\` folder; an added rule never replaces a shipped rule with the same `id` (it is
reported and ignored).

## Example

```json
{
  "format": 1,
  "id": "vscode",
  "name": "Visual Studio Code",
  "processes": ["Code.exe"],
  "restoreAfterInstall": true,
  "files": [
    "%AppData%\\Code\\User\\settings.json",
    "%AppData%\\Code\\User\\snippets"
  ],
  "skip": [
    { "path": "%AppData%\\Code\\Cache", "reason": "VS Code's cache; it is rebuilt." }
  ],
  "registry": ["HKCU\\Software\\Vendor\\App"]
}
```

## Fields

| Field | Required | Meaning |
|---|---|---|
| `format` | yes | Always `1`. A file with another number is refused. |
| `id` | yes | Lowercase letters, digits and dashes, at most 63 characters, unique across all rules. |
| `name` | yes | The app's name as shown in the preview (1 to 200 characters). |
| `processes` | no | Program file names (`app.exe`, no folder) closed before and after the app's data is restored. At most 20. |
| `restoreAfterInstall` | no | `true`: restore the data only after the app was installed (installers write defaults first). Default `false`. |
| `files` | no | Paths that belong to the app (at most 100). A folder includes everything in it. Under `%LocalAppData%` and `%LocalLow%` these are the only things backed up. |
| `skip` | no | Folders or files the files backup leaves out, each with a `reason` shown in the preview and Backup.html (at most 100). |
| `registry` | no | Keys under `HKCU\Software\` holding the app's settings (at most 50). |

Nothing else is allowed: an unknown field, a field given twice, a comment, a trailing comma or a `null` rejects the
whole file.

## Paths

A path starts with one of these variables, then `\` and folder or file names:

| Variable | Folder in the user's profile |
|---|---|
| `%UserProfile%` | the profile folder itself (`C:\Users\<name>`) |
| `%AppData%` | `AppData\Roaming` |
| `%LocalAppData%` | `AppData\Local` |
| `%LocalLow%` | `AppData\LocalLow` |

- `*` matches any part of one name (`*.xml`); `**` as a whole folder name matches any number of folders.
- Not allowed: other variables, drive letters, `\\server` paths, `..` or `.`, empty names (`\\`), `/`, `:`, `?`,
  `"`, `<`, `>`, `|`, `%` after the start, paths over 260 characters.
- In JSON every `\` is written as `\\`.

## Registry keys

Only `HKCU\Software\<Vendor>\...`. Keys where Windows starts programs or decides how files open are refused, even
under `HKCU\Software`: `Classes`, `Policies`, `Wow6432Node`, `Microsoft\Windows\CurrentVersion\Run*`,
`...\CurrentVersion\Policies`, `...\CurrentVersion\Explorer`, `Microsoft\Windows NT\CurrentVersion\Winlogon` and
`...\Windows`, `Microsoft\Command Processor`.

## Limits

A rule file is at most 64 KB and nested at most 4 levels deep; a folder is read up to 500 files. Files that are links
are not read. A file that breaks any rule is not loaded at all; the reason is listed in the backup preview.

## What rules never change

Rules only add to or narrow the files backup. They cannot turn off the built-in protections: Windows' own key and
password stores (`AppData\Roaming\Microsoft\Protect`, `Credentials`, `Crypto`, `Vault`, `SystemCertificates`) and the
settings hives are never copied, secrets (`.ssh`, vaults, wallets, exports) always go to `secrets\`, and programs and
scripts always go to the quarantine list.
