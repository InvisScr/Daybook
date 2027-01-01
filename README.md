# Daybook

A small desktop suite for Linux, built with C# and Avalonia — no Wine. Three
modes share one window, picked from the rail on the left:

- **Notes** — a plain-text word processor that doubles as a copy/paste password
  keeper, with optional per-item encryption.
- **Tracker** — a habit and event log: one click to record, with statistics,
  hour and weekday distributions, and a month grid.
- **Alarms** — go off at a time and date, with a sound, a desktop notification,
  a banner, or any combination.

## Install

Download the Linux x64 archive and its matching `.sha256` file from
[Releases](../../releases). In the download directory, substitute your
version below and check that the checksum reports `OK` before extracting.

```bash
version=0.2.0
name="daybook-$version-linux-x64"
sha256sum --check --strict "$name.tar.gz.sha256" &&
tar -xzf "$name.tar.gz" &&
cd "$name" &&
./Daybook
```

It is a single self-contained executable — no .NET runtime to install — for
x86-64 Linux. For sound, alarms use whichever of `paplay`, `pw-play`, `aplay`
or `ffplay` is present; desktop notifications need `notify-send` (most desktops
ship both).

To run from source instead, with the .NET 10 SDK:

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

Protected items re-lock on folder close, window close and **Lock all**.
The default idle timeout is 10 minutes. Setting it to zero disables idle locking.
Set protection before adding sensitive content. Older backups and exported
files keep their original protection.

## Tracker

Pick an item, press the button, and it is logged with a timestamp — plus an undo
and an optional remark. Stat cards, today's log, hour-of-day and weekday
distributions, and a month grid whose days open a detail view. Exports CSV;
imports from Tracker Bro.

Any total, average, forecast or the time since the last entry can have a
**goal**: click **Set goal** on its card and choose Under, At most, At least or
(for totals) Exactly. "Midnight, usual, under 9" stops being met when an entry
pushes the forecast to 9, and is met again once enough of the day has passed. The
**All goals** card says how many are met, and whether all or any one is enough;
**Goal remaining** counts down to when the numbers will be met by waiting, then
says **Checklist** if one is left to finish, and **—** once nothing is. It says
**Log more** when entries are needed, and **Not today** when the goals can no
longer be met today. Above that is how long to wait anyway: the time since the
last entry first, then midnight for a limit on today's total, or for a forecast,
when it would drop far enough if today carried on past midnight. If waiting is
not the answer, it names the goal in the way. The tray menu shows the countdown
for today only.
Only a goal's **On** switch decides whether it counts. Hiding its card does not,
and the list of goals never shows a current number, so you can keep a goal
without watching the figure.

The switch has a middle setting, **On (hidden)**: the goal counts, but its card
shows only **Met** or **Not met**, not what the goal is. It still pulses if that
is on, and clicking the status opens the goal. A goal that is off shows just
**Off**. Checklists work the same way, and can also show **Late** or **Missed**.

**Cards ▾ → Add checklist** adds a card of things to tick off, as many per item
as you like. A **Routine**'s ticks clear at midnight; a **To-do**'s stay until you
clear them (switch between the two from the card's **⋯** menu). Finishing
everything on it can be a goal too: **today**, **by a set time**, or **before the
next few logs**, which counts down as you log. You choose whether finishing late
still counts. A checklist is one goal, met only when all of it is ticked, and an
empty one is always met.

A Routine can also repeat **at intervals**. The clock starts when the goal is
turned on, and the ticks clear each time a new interval begins:

- Each line counts how it went. **1 / 3 / 2** is once met, three times late and
  twice not met.
- A line left unticked is not met. If finishing late counts, the card first turns
  late, and you have the next interval to tick it. That tick clears after a
  couple of seconds, so the line can be ticked again for the interval already
  running.
- Intervals keep passing while Daybook is closed. Turning the goal off pauses
  them, and turning it on again starts a new one.
- **⋯ → Reset interval** begins again from now, with the counts at zero.

Right-click any stat card or checklist and choose **Open in its own window** for a
live copy of it that you can put anywhere and resize. The original stays on the
tracker. A stat card's copy follows whichever item is selected; a checklist's is
there while its own item is. The copies stay up when Daybook is in the tray or on
Notes or Alarms, close when the tracker is closed or locks, and come back where
you left them the next time it is opened.

The Tracker rail button opens a list of trackers, the way Notes opens a list of
folders: one tracker per thing you are keeping count of, each with its own
items, history and — like a folder — its own optional password. Trackers are
created, renamed and deleted from that list; the password is set from inside the
tracker it protects. A protected tracker re-locks after the same idle period as
the notes side and returns to the list.

Each tracker is a `.swt` file beside the vaults, using the same envelope — same
atomic saves, same `0600`, same optional Argon2 protection. The title stays
readable outside the encryption so the list can name a locked tracker.

## Alarms

Set a time, say how often, pick what it should do, and that is the alarm. It can
go off:

- **once**
- **every day**
- **on certain days**, every week or every few weeks (every 3 weeks on Thursdays)
- **monthly**, on a date (the 14th) or on a weekday (the last Friday)
- **at intervals**, counting from when you set it, or from a **starting time**
  you choose — every 3 hours starting at 8:00 AM rings at 8, 11, 2, 5…; set at
  10:30, it keeps that rhythm and rings next at 11:00

A repeating alarm stores the rule rather than a date, so an alarm set for 07:00
is still 07:00 after the clocks change.

An alarm that skips weeks asks which day it **starts** on, because "every 3
weeks on Thursdays" doesn't say which Thursdays until you pick the first one. It
fills in the next chosen day for you and shows the next date it will go off, so
you can check it landed on the right weeks. Changing the alarm's time doesn't
move the start.

A monthly alarm set for the 29th, 30th or 31st goes off on the **last day** of a
month too short to have it, rather than skipping that month — the screen says so
beside the picker. "Last day" and "last Friday" are choices of their own.

Any repeat can be given an **end date** with *Until a date*. The end date is
inclusive: the alarm still goes off on that day. Once its last occurrence has
gone off it **switches itself off**, the same as a one-off does, and its switch
refuses to come back on — **“Its end date has passed”** — until the end date is
moved later or turned off. Moving it later arms the alarm again by itself.

For a one-off the **date is optional**: leave *On a particular day* switched off
and the alarm goes off the next time the clock reads that time — today if it is
still ahead, tomorrow if it has gone. Switch it on to choose a day, and the date
picker appears; the day you pick is kept if you switch it off again.

A one-off **switches itself off once it has gone off** — otherwise a 7:00 alarm
that had already rung sat in the list looking exactly like a daily 7:00 waiting
for tomorrow. Switching it back on, or giving it a new time, arms it again and
moves it ahead of the clock rather than ringing on the spot. One set for a
*particular* day cannot move like that, so its switch says so — **“That day has
passed — pick a new date.”** — and picking one arms it.

Each one
chooses its own channels independently — **a sound**, **a desktop
notification**, **a banner inside Daybook** — because they fail in different
ways and suit different moments. The sound is any file you point at, previewed
from the card so you find out it is the wrong one now rather than at seven in
the morning.

**How long it keeps sounding** is up to each alarm: once, a set number of times,
for a set length of time, or until you dismiss it. A length can be given in
milliseconds, seconds or minutes, with fractions — 1.53 seconds, 250 ms, 1.5
minutes — and reads back in the unit you typed it in. So that a short sound is
not lost to the audio output waking up, Daybook wakes it with a second of
silence just before an alarm is due; a preview starts a second after you press
it for the same reason. The preview follows the same
setting and counts the rings as it goes, so an alarm meant to be hard to sleep
through can be tried out before you rely on it.

Alarms are listed the way folders and trackers are — one row each, carrying the
time, the name, a summary of when it next goes off, and the switch that arms it,
so an alarm can be turned off without opening anything. For an interval alarm
the time is its **next ring** while it is switched on, moving on by itself as
each ring passes, and its **starting time** while it is switched off — the
Starting at time if one is set, otherwise when it was set, which is what it
counts from. Clicking a row opens
that alarm on its own screen, with **← Alarms** to go back; its name is the
header, and renaming it is clicking the header and typing, exactly as a
document's title works.

There is no dialog and nothing to accept: every change is written to disk as you
make it.

The alarms run from launch in **whatever mode the window is in**, so one set
here goes off while you are writing a note. That is why the banner sits in the
window's chrome above the mode rather than on the Alarms screen.

Several alarms going off at once get **a banner each**, named, with a Dismiss on
each — so you can see which they are and clear them one at a time. The tray's
**Dismiss alarm** clears them all at once, for when the window is hidden.

An alarm can offer **Snooze** once you switch on *Allow snooze* on its screen —
it is off unless you do — and set how long for, in seconds or minutes, fractions
allowed (ten minutes to start with). Its banner then has Snooze with a box
beside it holding that length, which you can change for that one snooze without
changing the alarm. The tray's **Snooze alarm** snoozes everything ringing that
allows it, each for its own length. A snoozed alarm says so on its row and its
screen, and its switch is **on** — it has a ring to come — so switching it off
calls the snooze off; so does **Cancel snooze** on its screen, or turning
*Allow snooze* off. A one-off goes back to off once its snoozed ring has rung. A snooze survives Daybook being
closed, and one that comes due while it is closed rings late or is reported
missed, by the same rules as the alarm itself.

**If Daybook was closed or the machine was asleep** when an alarm came due, what
happens depends on how overdue it is:

| How late | What happens |
|---|---|
| Daybook was running through the moment | It rings. |
| Daybook was away, but it is less than the **wake grace** overdue (10 minutes by default) | It rings, and says the time it was meant to be. |
| Daybook was away and it is older than that | It is listed on the Alarms screen, **silently**. |

Anything missed is summarised at the top of the Alarms screen — the number, and
then which ones by name:

```
2 of your alarms went off while Daybook was closed.
Morning — 7:00 AM — missed 4
Evening — 6:30 AM — missed 4
```

A repeating alarm that went unheard several times says how many rather than just
that it was missed. One line per alarm, not one per morning.

A lid opened at 07:05 on a 07:00 alarm should make a noise; one opened at 09:00
should not. The grace is set on the Alarms screen — it is a rule about alarms —
and `0` turns late ringing off entirely.

Nothing asks the operating system whether it was suspended. A closed
application, a sleeping machine and a dispatcher that never got a turn look
identical from outside and want the same answer, so the decision comes from
comparing three timestamps: the alarm's time, the clock, and a heartbeat written
on every tick.

Alarms live in **`alarms.json` beside the vaults, in the clear** — the one store
Daybook does not encrypt. An alarm has to be readable before any password has
been typed, or it cannot go off on a machine that has just started up. The name
you give an alarm is therefore plain text on disk.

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
| Folders (`.swv`), trackers (`.swt`) and alarms (`alarms.json`) | `~/.local/share/Daybook/Folders/` |
| Preferences and custom themes | `~/.config/Daybook/settings.json` |

Both locations honour the XDG variables. Daybook creates its directories with
owner-only permissions. Folder and tracker filenames and titles remain readable.
Only password-protected content is encrypted. Daybook writes each file through
a temporary file and an atomic replacement. **Settings → Storage** shows and
moves either path. **Make portable** puts both in `Data/` beside the executable.

The window title reads **Daybook** and never names the open folder — window
titles are readable by other processes.

## Tray

Minimise sends the window to the tray when a tray is available. Close quits.
If Daybook cannot save your last session, restore access to the settings
location and choose **Retry**. **Exit anyway** can leave the previous session
on disk, so a different folder or tracker may open next time.

Use the tray log action to record an entry without bringing the window forward.
With several trackers you can choose one from a submenu. Unlock a protected
tracker in Daybook first. If an expected tracker is missing or an entry was
not saved, open the Tracker list and check storage before trying again.

It also carries **Show alarms**, **Snooze alarm** and **Dismiss alarm** — the
last two enabled only while one is ringing, so a noise that started with the window hidden can be
stopped without bringing the whole application back. A ringing alarm takes over
the icon's tooltip until it is dismissed.

## Tests

```bash
dotnet run --project Daybook.Tests     # core, storage, compatibility and alarms
dotnet run --project Daybook.UiTests   # drives the real UI headlessly
```

Both exit non-zero on failure. The UI harness writes a PNG of every screen to
`Daybook.UiTests/bin/Debug/net10.0/shots/`, clearing the previous run first.

The UI harness can be split to finish sooner. Build once, then run these at the
same time, each with `dotnet run --no-build --project Daybook.UiTests --` in
front: `--screens`, `--checklists`, `--security-1`, `--security-2` and
`--security-3`. With no switch it runs everything.

## Releasing

1. Bump `<Version>` in `Daybook/Daybook.csproj`.
2. Add a `## [x.y.z]` section to `CHANGELOG.md` — it becomes the release notes.
3. Commit, then tag and push: `git tag vx.y.z && git push origin vx.y.z`.

The **Release** workflow checks the tag matches the project version, runs both
harnesses, builds the self-contained tarball and attaches it to a **draft**
release. Nothing is public until the draft is published on GitHub.

To reproduce the Linux release build locally, use the SDK version in
`global.json` and run these commands from the repository root.

```bash
dotnet restore Daybook -r linux-x64 --locked-mode -p:DaybookReleaseAudit=true \
  -p:Configuration=Release -p:PublishSingleFile=true -p:SelfContained=true \
  -p:NuGetLockFilePath=packages.release.lock.json
dotnet publish Daybook --no-restore -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -o publish
```

## Layout

```
Daybook/
  Security/      Argon2id + AES-GCM, SecretKey, password generator
  Text/          Whitespace-delimited token boundaries
  Models/        Vault, tracker and alarm shapes, settings, custom themes
  Services/      Storage, backups, tracker, alarms, sound, notifications,
                 themes, tray, window placement
  ViewModels/    Shell, startup, folder/tab/document, tracker, alarms, dialogs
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
- The project has regression tests for encrypted files and documented security
  fixes. The vault encryption has not had an independent external audit.
- The native export save dialog and the idle timer's own tick are exercised by
  hand; the headless harness cannot reach either.
- Alarms need `notify-send` for notifications and one of `paplay`, `pw-play`,
  `aplay` or `ffplay` for sound. Missing ones are reported in the banner rather
  than failing quietly, but no automated test can confirm a sound was audible.
- An alarm's **end date**, and an **every-few-weeks** gap, are ignored by copies
  of Daybook from before they existed. Those copies read the alarm as an
  ordinary repeat — ringing past the end, or every week instead of every few —
  though they keep both settings intact when they save. Monthly alarms are safe
  the other way round: an older copy refuses to fire a kind it cannot read
  rather than guessing. Yearly alarms and "the fifth Friday" are not
  supported.

Every design decision, and the reasoning and bugs behind it, is written up in
[docs/DESIGN.md](docs/DESIGN.md).

## License

[MIT](LICENSE).
