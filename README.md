# Daybook

A small desktop suite for Linux, built with C# and Avalonia — no Wine. Two
modes share one window, picked from the rail on the left:

- **Notes** — a plain-text word processor that doubles as a copy/paste password
  keeper, with optional per-item encryption.
- **Tracker** — a habit and event log: one click to record, with statistics,
  hour and weekday distributions, and a month grid.

```bash
dotnet run --project Daybook
```

## Notes

You start on a **folder list** — titles only, nothing decrypted. Opening a
folder gets you **tabs**, each holding a one-line listing of its documents.
Closing the folder saves, locks everything, and returns you to the list.

```
Folders  →  Folder  →  Tabs  →  Documents  →  Editor
```

Plain text with word wrap, find/replace, export to `.txt`/`.md`, and a password
generator (8–64 chars, per-class toggles, OS CSPRNG). Double-click selects a
whole whitespace-delimited token, so it will not bisect `Y*jSz]&Aa}h@h2`. The
document title *is* the field that renames it — no Rename button.

Each tab reopens the document you last had open in it, at the caret position and
scroll offset you left it at.

### Password protection

Three independent levels, each with its own password and hint. All three encrypt
document contents; they differ in how much structure they also hide.

| Level | What it encrypts | What stays readable |
|---|---|---|
| **Folder** | Every tab, title and body. | The folder title. |
| **Tab** | The whole document list, as one blob. | The tab's name. |
| **Document** | That document's body. | Its title. |

They nest — a protected document in a protected tab in a protected folder needs
all three, peeled outermost-first. **Argon2id** (64 MiB, 3 passes) derives keys;
**AES-256-GCM** encrypts, so a wrong password and a tampered file are both
rejected rather than returning garbage.

> **Encryption is opt-in, and protection is per-item.** A folder with no password
> anywhere stores its documents as readable text. If you are keeping passwords in
> a folder, set a password on the folder.

Protected items re-lock on close folder, on window close, via **Lock all**, and
after 10 minutes idle.

## Tracker

Pick an item, press the button, and it is logged with a timestamp — plus an undo
and an optional remark. Seven stat cards, today's log, hour-of-day and
weekday distributions, and a month grid whose days open a detail view. Exports
CSV; imports from Tracker Bro.

The Tracker rail button opens a list of trackers, the way Notes opens a list of
folders: one tracker per thing you are keeping count of, each with its own
items, history and — like a folder — its own optional password. Trackers are
created, renamed and deleted from that list; the password is set from inside the
tracker it protects. A protected tracker re-locks after the same idle period as
the notes side and returns to the list.

Each tracker is a `.swt` file beside the vaults, using the same envelope — same
atomic saves, same `0600`, same optional Argon2 protection. The title stays
readable outside the encryption so the list can name a locked tracker.

## Shortcuts

| Key | Action |
|---|---|
| `Ctrl+F` / `Ctrl+H` | Find / Replace |
| `Ctrl+S` | Save |
| `Ctrl+N` / `Ctrl+T` | New document / new tab |
| `Ctrl+W` | Close folder |
| `Esc` | Close dialog or find panel |

## Settings

Reachable from the startup screen and the folder toolbar. Everything applies and
saves as soon as you change it.

| Section | What is in it |
|---|---|
| **Colour theme** | Dark, Midnight, Light, Sepia, Forest, plus your own — all fourteen colours editable, with live preview, live contrast reporting, and a per-theme startup background (solid, gradient or image). |
| **Editor** | Document text size, 9–32pt. Only the editor scales. |
| **Security** | Idle lock, 0–120 minutes. Whether the generator copies as well as inserts. |
| **Backups** | Previous versions kept beside your folders, and an optional second copy on another drive. |
| **Storage** | Where the vaults and settings file live, with Copy, Open, Change…, **Make portable** and **Use defaults**. |

## Where your data lives

| What | Default location |
|---|---|
| Folders (`.swv`) and trackers (`.swt`) | `~/.local/share/Daybook/Folders/` |
| Preferences and custom themes | `~/.config/Daybook/settings.json` |

Both honour the XDG variables, and both directories are created owner-only —
vault *contents* are encrypted, but a filename is the folder title. One file per
folder, written via temp file plus atomic replace, as plain UTF-8 JSON with
encrypted regions in base64. **Settings → Storage** shows and moves either path;
**Make portable** puts both in `Data/` beside the executable.

The window title reads **Daybook** and never names the open folder — window
titles are readable by other processes.

## Tray

Minimise sends the window to the tray; close quits. The tray menu carries the
log action, so you can record without opening the window. With more than one
tracker it becomes a submenu — one entry per tracker, labelled with its item and
goal countdown — so an entry always lands in the history you meant. A protected
tracker is listed but inert: logging into it needs its password, and that needs
a window.

## Tests

```bash
dotnet run --project Daybook.Tests     # crypto, storage, stats — ~495 checks
dotnet run --project Daybook.UiTests   # drives the real UI headlessly
```

Both exit non-zero on failure. The UI harness writes a PNG of every screen to
`Daybook.UiTests/bin/Debug/net10.0/shots/`, clearing the previous run first.

## Layout

```
Daybook/
  Security/      Argon2id + AES-GCM, SecretKey, password generator
  Text/          Whitespace-delimited token boundaries
  Models/        Vault and tracker shapes, settings, custom themes
  Services/      Storage, backups, tracker, themes, tray, window placement
  ViewModels/    Shell, startup, folder/tab/document, tracker, dialogs
  Views/         Avalonia XAML; App.axaml holds the default palette
assets/icons/   Icon master and the sizes generated from it
tools/          gen_icons.py regenerates the icon set from the master
```

The application was once called SoWrite. That name survives in exactly one
place — `AppPaths.LegacyDirectoryName` — because an existing install keeps its
vaults under `~/.local/share/SoWrite/`, and first launch moves them across. It
has to keep saying SoWrite to find them.

## Known gaps

- Plain text only — no bold/italic or fonts, and no search across documents.
- The vault crypto has **not had a security review**. It reads correctly, but
  that is not an audit, and the code is new.
- The native export save dialog and the idle timer's own tick are exercised by
  hand; the headless harness cannot reach either.

Every design decision, and the reasoning and bugs behind it, is written up in
[docs/DESIGN.md](docs/DESIGN.md).
