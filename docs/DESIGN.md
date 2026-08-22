# SoWrite — design notes

The long-form version: every decision, its reasoning, and the traps found along
the way. For a quick tour, see the [README](../README.md).

A small dark-themed plain-text word processor for Linux that doubles as a
copy/paste password keeper. Built with C# and Avalonia, so it runs natively on
Nobara — no Wine.

## Running

```bash
dotnet run --project SoWrite
```

## How it is organised

You start on a **folder list** — just titles, nothing decrypted. Opening a
folder gets you **tabs**, and each tab holds a **collapsed one-line listing of
its documents**. Closing the folder saves, locks everything, and returns you to
the list.

```
Folders  →  Folder  →  Tabs  →  Documents  →  Editor
```

**Renaming and deleting a folder both live on the folder list**, side by side on
its row — they are things done *to* a folder rather than things done inside one,
and neither needs the folder open. Renaming works on a protected folder without
unlocking it, because the title is stored in the clear anyway; the ciphertext is
read and written straight back without a key ever being derived, and the
modified time is left alone so a retitle does not reshuffle the list or claim
the contents changed.

Once a folder is open its name is the **top header** of the screen, labelled and
set above the toolbar buttons rather than sitting among them.

## Password protection

Three independent levels, each with its own password and optional hint. **Every
level encrypts document contents** — they differ in how much surrounding
structure they also hide:

| Level | What it encrypts | What stays readable |
|---|---|---|
| **Folder** | Every tab, every document title, every document body. | The folder title only, so the startup list can be drawn without asking for a password. |
| **Tab** | The tab's whole document list — **all titles and all bodies**, as a single blob. | The tab's name. |
| **Document** | That document's body. | Its title, so you can still find it in the listing. |

A **tab** password is the strongest of the three in practice: because it encrypts
the document list as one unit, a locked tab reveals not even how many documents
it holds or what they are called. That is why a locked tab shows an empty
document list rather than a list of locked documents.

They nest freely: a protected document inside a protected tab inside a protected
folder needs all three passwords, peeled outermost-first.

> **Protection is per-item, so a new item starts unprotected.** Adding a tab to a
> folder that has no folder password gives you a plaintext tab until you set a
> password on it. If you would rather nothing can ever land unencrypted, put a
> password on the **folder** — that encrypts the whole payload, and any tab or
> document password then nests inside it as a second layer.

### Crypto

- **Argon2id** for key derivation (64 MiB, 3 passes, 2 lanes; parameters are
  stored per-item so old files keep opening).
- **AES-256-GCM** for encryption, so a wrong password and a tampered file are
  both rejected rather than silently returning garbage.
- Fresh 16-byte salt and 12-byte nonce; the nonce is regenerated on every save.
- Derived keys are cached in memory while an item is unlocked (Argon2id is
  deliberately slow, and re-deriving on every save would be felt) and zeroed the
  moment it re-locks.

### Locking

Protected items re-lock on **close folder**, on **window close**, via the
**Lock all** button, and after **10 minutes idle** (`IdleTimeout`). Locking
flushes pending edits to ciphertext, then clears the plaintext and the key.

Locking also **takes the find/replace panel off screen**, at either tab or
document level. Search and replace terms are themselves sensitive — you search a
vault for the thing you are looking for — so leaving them painted over a locked
document would defeat the lock. The panel and its terms come back when you
unlock; the intent is remembered, not discarded.

## Settings

Reachable from **Settings** on the startup screen and in the folder toolbar.
Stored as JSON at `~/.config/SoWrite/settings.json` by default — separate from
the vaults, so preferences can be synced or deleted without touching encrypted
data. That separation is also the easy way to lose your themes while carefully
backing up your folders, so **Settings → Storage** shows both locations and can
move either (see [Where your data lives](#where-your-data-lives)). A corrupt or
hand-edited file falls back to defaults rather than refusing to start.

| Setting | Notes |
|---|---|
| **Colour theme** | Dark, Midnight, Light, Sepia, Forest, plus any you make yourself. Applies and saves as soon as you pick it. |
| **Editor text size** | 9–32 point, with a live sample. Only the document editor scales; the toolbars and lists stay put. |
| **Storage** | Where your folders and this settings file live, with Copy, Open and Change… for each, plus **Make portable** and **Use defaults**. Moving applies immediately after confirmation. |
| **Idle lock** | 0–120 minutes. Zero disables idle locking (and idle saving) entirely. |
| **Copy + Insert** | When on, generating a password copies it to the clipboard as well as inserting it. The generator's button says which it will do. |
| **Window placement** | Saved automatically on close — position, size, maximized state, and therefore which monitor. |

The built-in themes are defined in
[ThemeManager.cs](../SoWrite/Services/ThemeManager.cs); adding one is a single
palette entry. Every **built-in** theme is checked by the test suite for 7:1
contrast on body text and 3:1 on muted text.

The editor's text size is pushed into the application's resources the same way a
palette is ([TypographyManager.cs](../SoWrite/Services/TypographyManager.cs)), so
the slider resizes the real editor and saves the new size as you drag it. It is
clamped on load as well as in the slider, so a hand-edited
`"editorFontSize": 0` cannot produce an editor with invisible text.

> **FluentTheme overrides text colour on focus and hover**, with values
> hardcoded per light/dark variant rather than taken from any palette — a
> focused editor went pure white regardless of the theme. `TextBox:focus` and
> `TextBox:pointerover` in [App.axaml](../SoWrite/App.axaml) put the palette back.
> Both are load-bearing and both are covered by tests: the editor needs the
> focus rule, the plain fields need the hover one.

### Making your own theme

**New…** in Settings opens a theme editor, starting from whichever theme is
selected. **Duplicate** does the same from any theme including the built-ins;
**Edit** and **Delete** apply only to your own, which are marked ✎ in the picker.

All fourteen colours are editable, grouped as Surfaces, Text, Accent and Status,
each with a note saying what it actually paints. The whole app repaints as you
change a colour — a palette can only really be judged against the app it will be
used in, not against a swatch grid. Cancel in the theme editor puts its preview
back; accepting the editor saves the custom theme immediately.

> **Contrast is reported, never enforced.** The editor shows body-text and
> muted-text contrast live and warns when either falls below the 7:1 / 3:1 the
> built-ins must meet, then lets you save anyway. It is your screen and your
> eyes; the app says what it thinks and then does as it is told.

The **Dark theme** checkbox is separate from the colours because only you know
which way a mid-tone palette is meant to read. It tells FluentTheme how to draw
the parts SoWrite does not paint itself — scrollbars, checkbox ticks.

### The startup background

The **folder list you land on** can be painted three ways, chosen per theme in
the theme editor's *Startup background* section:

| Mode | What it does |
|---|---|
| **Solid** | The theme's Page colour, flat. What every built-in theme does. |
| **Gradient** | A two-stop fade from the Page colour to a second colour of your choosing, running top-to-bottom, left-to-right, or on either diagonal. |
| **Image** | Any image file, **stretched**, **centred**, or **tiled**. |

**Only that one screen takes it.** The editor, the document lists and the
toolbars stay on the flat Page colour, because they are surfaces you read text
off and none of them survives being painted over a photograph. The folder rows
themselves keep their opaque panel fill, so a folder title stays legible
whatever is behind it — the wordmark and the toolbar's flat buttons are the only
things sitting directly on the background.

> **The background belongs to a theme, not to the app.** That means the built-in
> themes are all solid and cannot be changed; **Duplicate** one in Settings and
> edit the copy. The upside is that switching themes switches the background
> with it, rather than leaving a photograph behind under a palette that no
> longer suits it.

The gradient's near end is always the theme's **Page** colour rather than a
third setting, so a gradient theme still degrades to a sensible flat colour on
every other screen. Leaving the far colour unset fades to the Panel colour.

**An image is referenced where it lies, never copied into the vault.** Nothing
large is duplicated, and nothing unrelated lands next to your encrypted folders.
The cost is that moving or deleting the file breaks the background — so it falls
back to the flat Page colour, and the theme editor says the file cannot be read
rather than silently clearing your choice. A path that names something which is
not an image at all does the same thing.

In `settings.json` the whole thing is five more fields on a custom theme, stored
as words rather than numbers so hand-editing stays practical:

```json
{
  "name": "Ocean",
  "background": "#0B1E2D",
  "backgroundMode": "gradient",
  "gradientTo": "#1C4B6E",
  "gradientDirection": "diagonalDown",
  "backgroundImage": "",
  "backgroundImageFit": "stretch"
}
```

`backgroundMode` is `solid`, `gradient` or `image`; `gradientDirection` is
`vertical`, `horizontal`, `diagonalDown` or `diagonalUp`; `backgroundImageFit`
is `stretch`, `center` or `tile`. Anything unrecognised falls back to the first
of its list rather than throwing, the same way an unparseable colour does.

Custom themes live in the same `settings.json` as everything else, under
`customThemes`, so there is still one file to sync or delete:

```json
{
  "theme": "Ocean",
  "customThemes": [
    { "name": "Ocean", "isDark": true, "background": "#0B1E2D", "text": "#E8F1F8" }
  ]
}
```

Hand-editing is a supported way in — that is the whole import format. Any colour
you leave out falls back to the Dark theme's, so a partial entry gives a usable
theme rather than black on black. The file is treated as untrusted: a colour
that will not parse falls back rather than throwing, a name that shadows a
built-in or repeats another custom one is dropped, and a `theme` naming
something that no longer exists reverts to Dark.

### Multi-monitor

Window position is stored as absolute desktop coordinates, which is what encodes
the monitor — a window on a left-hand second screen simply has a negative X. On
launch the saved rectangle is checked against the screens that currently exist,
so unplugging a monitor makes the window fall back to centring rather than
opening somewhere unreachable.

> **Wayland caveat:** Wayland does not let an application position its own
> windows, by design. Under a Wayland session the size and maximized state are
> restored but the compositor decides placement; the position is honoured under
> X11/XWayland. Nothing is lost either way — the saved coordinates are simply
> ignored.

## Picking up where you left off

- Each **tab reopens the document you last had open in it**, not the first one —
  both when switching tabs and when reopening the folder later.
- Each **document reopens at the caret position** you left it at, **and at the
  scroll offset** — the same lines back on screen, in the same places.
- The folder reopens on the **tab** that was active when you closed it.
- **Switching hands the keyboard to the editor**, so the restored caret is
  visible and you can type straight away. A text box paints no caret at all
  while unfocused, so without this the position was being restored correctly and
  simply not shown. Any other field that currently holds the keyboard keeps it —
  a title being renamed or a find term being typed is not interrupted by a
  switch happening underneath it.

Caret moves do not by themselves mark a document dirty, so a cursor move rides
along with the next real save rather than provoking one. If you only scroll
around and change nothing, the position may not survive to the next session.

> **The scroll offset is stored separately from the caret, not derived from it.**
> Restoring only the caret scrolls just far enough to bring it into view, so
> where it lands depends on where the *previous* document had left the scrollbar:
> arriving from a document scrolled above it parks the caret at the bottom of the
> viewport, arriving from one scrolled below parks it at the top. That is a whole
> screen of difference for an identical stored position, and it is why switching
> away and back used to land near the right spot rather than on it — measured at
> 444px apart on a 461px viewport. It also means a scroll away from the caret is
> now remembered as itself instead of snapping back to the caret.
>
> The offset is restored at `DispatcherPriority.Loaded`, one pass later than the
> caret. The caret's own scrolling happens in a layout pass rather than inside
> the assignment, so an offset written any earlier is simply overwritten by it —
> which is exactly what the "scroll away from the caret" test in the UI harness
> pins down.

## When it saves

There is **no periodic auto-save**. Edits are written when:

- you **leave the document** (switch to another document or another tab),
- you **close the folder** or **quit** the app,
- the session goes **idle** (`IdleTimeout`, 10 minutes by default — set it to
  zero to disable), or
- you press **Ctrl+S** / **Save**.

Structural changes — creating, renaming or deleting a tab or document, and any
password change — are written immediately, since those are not the kind of thing
you want to lose. Saves are skipped entirely when nothing is dirty.

## Storage

**One file per folder**, not one file for everything:
`<vault directory>/<title>.swv`, `chmod 600`. A folder's file holds all of that
folder's tabs and documents; a second folder gets its own file alongside it.

The vault directory defaults to `~/.local/share/SoWrite/Folders` — see
[Where your data lives](#where-your-data-lives) for how to find or change it.

Written via a temp file plus atomic replace, so a crash cannot leave a
half-written vault. The format is plain UTF-8 JSON (no BOM), with encrypted
regions carried as base64 — easy to inspect and to recover by hand if you ever
need to.

> **Encryption is opt-in, and nothing is encrypted until you set a password.**
> A folder with no folder, tab or document password stores its documents as
> readable text inside the `.swv`. The `chmod 600` keeps other users out, but it
> is not encryption: anything that reads your home directory — a backup, a cloud
> sync, a restore disk — sees the contents. If you are keeping passwords in a
> folder, set a password on it.

> **Note:** folder titles are always stored in the clear so the startup list can
> be drawn without unlocking everything, as are tab titles when the folder itself
> has no password. Put secrets in documents, not in names.

### The window title never names the open folder

The titlebar reads **SoWrite** and nothing else, whatever is open. Window titles
are readable by other processes on the desktop, so putting the folder name there
would broadcast which vault you have open to anything that cares to look — a
leak that no amount of encryption at rest would cover. The cost is that several
instances are harder to tell apart in a window switcher; that trade is
deliberate. The UI harness asserts the `Window.Title` directly, so the binding
cannot quietly come back.

### Checking a vault yourself

You do not have to take any of the above on trust. The format is plain JSON, so
you can see exactly what is and is not encrypted:

```bash
# Settings → Storage → Copy gives you the exact directory; it is not always
# the default one.
python3 -m json.tool ~/.local/share/SoWrite/Folders/YourFolder.swv | head -40
```

- A **protected folder** has a `protection` object and no `payload`.
- A **protected tab** has a `protection` object and `"docs": null` — the null is
  the point: there is no plaintext document list at all.
- A **protected document** has a `protection` object and no `content`.

The most direct check is a canary: pick a word you know is inside a document and
grep the raw file for it.

```bash
grep -c 'some-word-from-your-notes' ~/.local/share/SoWrite/Folders/YourFolder.swv
```

`0` means it is not there in the clear. Anything above zero means that content is
not encrypted, and the item holding it needs a password.

Check the path first. If the file is not there, `grep` prints an error rather
than a count, and an error skimmed quickly looks a lot like a pass.

### Where your data lives

SoWrite writes exactly two things, and by default they are in two different
places:

| What | Default location |
|---|---|
| Your folders (`.swv`) | `~/.local/share/SoWrite/Folders/` |
| Preferences and custom themes | `~/.config/SoWrite/settings.json` |

Both honour `XDG_DATA_HOME` / `XDG_CONFIG_HOME`. Their directories are created
owner-only (`0700`): vault *contents* are encrypted, but a vault's filename is
the folder title, so a world-readable directory would list what you keep.

**Settings → Storage** shows the paths actually in use, copies them, opens them
in your file manager, and moves either one somewhere else.

**Make portable** moves both into a `Data/` folder beside the executable, so the
application directory holds everything and one backup covers it all.

The choice is recorded in `paths.json` next to the executable:

```json
{ "dataDirectory": "Data/Folders", "settingsFile": "Data/settings.json" }
```

Relative paths resolve against the application directory, which is what keeps a
portable install portable when you move the folder. Each key is independent —
omit one and that path stays at its default. A missing, empty or malformed
`paths.json` falls back to the defaults rather than guessing, and the reason is
shown in the Storage section.

`~` and `$VAR` / `${VAR}` expand, on **every** read — including on values the
app wrote itself. So paths chosen in the picker are stored with any `$` escaped
as `$$`, which is also how you write a literal dollar by hand. Two limitations
worth knowing: `~user` is not supported (write the path in full), and an unset
variable, an unterminated `${`, or a `~user` form is reported and the default
used, rather than being taken literally — a directory really named `$MYVAULTS`
is not what anyone meant.

The Storage section also offers **Use defaults**, which moves both the vaults
and the settings file back to the standard locations and deletes `paths.json`.

Moving is all-or-nothing *within a run*: a destination already holding a file of
the same name is refused before anything is moved, and any failure part-way
through puts back everything it had moved — reporting it if the undo could not
be completed. Two divergent copies of a password store is a worse outcome than
any single location.

If the configured location is not there on launch — an unplugged drive, an
unmounted share — SoWrite says so and waits, rather than creating an empty
directory in its place and showing a folder list with nothing in it. That
distinction matters: an empty list looks exactly like having no folders, and
acting on it means writing new vaults onto whatever filesystem happens to be
mounted at that path, which then shadows or blocks the real one. **Try again**
re-checks; **Change location…** opens Storage settings. The default location is
treated differently and is created on first run, which is what it is for.

The limit of the all-or-nothing guarantee: rollback happens in the running
process, and there is no on-disk journal. If SoWrite is **killed** mid-move — force-quit, OOM,
power loss — files can be left split across the two locations, and nothing
detects it on the next launch. The move runs off the UI thread, so the window
stays responsive while it happens — a cross-filesystem relocation degrades to a
full byte copy and can take a while. Let it finish rather than force-quitting.

One caveat on "before anything is touched": checking that a destination is
writable means creating it and writing a probe file, which happens *before* the
confirmation dialog. Cancelling can therefore leave an empty directory behind.
No vault or settings file is touched before you confirm.

## Editing

- Plain text with word wrap. The open document's name sits above the editor as a
  labelled header, not as body text.
- **The document title is the field that renames it.** It is a text box at all
  times, painted with no border or surface so it reads as a heading; hovering it
  shows an I-beam and a faint outline, and clicking puts the caret where you
  clicked. The click target is the full width of the header, not just the
  letters. There is no Rename button for documents — a button next to an
  editable title is one control too many.

  Enter or clicking away applies the new name, Escape abandons it, and a blank
  name leaves the old one alone. Because the field is also the header, an edit
  that is rejected or abandoned winds the real title back rather than leaving
  the discarded text on display. Typing does not write straight through: edits
  go to a draft and reach the disk once, on commit, not per keystroke.

  A rename in progress is discarded when the document locks or you switch away —
  the half-typed name belonged to the document you were on. If the caret is
  still in the field after such a switch it re-points at whichever document is
  open now, so it never sits focused with nothing behind it. Locked documents
  cannot be renamed; the title is all of them that is still readable.
- **Find / Replace** with match-case and whole-word, wrapping search.
- **Context menu**: Cut, Copy, Paste, Select word, Select line, Select all,
  Find/Replace, Insert generated password.
- **Double-click selects a whole whitespace-delimited token** — everything from
  the previous space or line start to the next space or line end, excluding the
  spaces. This is deliberately coarser than a normal word-select, which stops at
  punctuation and would bisect a password like `Y*jSz]&Aa}h@h2`. The Select word
  menu item does the same thing. See [TextTokens.cs](../SoWrite/Text/TextTokens.cs).
- **Export** writes an unencrypted `.txt`/`.md` copy outside the vault (with a
  confirmation, since it leaves the encrypted store).
- **The tab strip scrolls with the mouse wheel** when there are more tabs than
  fit. There is deliberately no scrollbar: the overlay one expanded on hover and
  covered most of the tab labels. Selecting a tab that is off-screen scrolls it
  back into view.

### Shortcuts

| Key | Action |
|---|---|
| `Ctrl+F` / `Ctrl+H` | Find / Replace |
| `Ctrl+S` | Save |
| `Ctrl+N` | New document |
| `Ctrl+T` | New tab |
| `Ctrl+W` | Close folder |
| `Esc` | Close dialog or find panel |
| `Enter` / `Shift+Enter` | In the find box: next / previous match |

## Password generator

Available from the startup screen and the folder toolbar, and inline on every
set-password dialog. Length 8–64, per-class toggles, optional "no look-alikes"
(drops `0O1lI|` and friends), an entropy estimate, and Copy / Insert-at-caret.
Uses the OS CSPRNG and guarantees at least one character from every enabled
class.

## Tests

Two console harnesses, both exit non-zero on failure:

```bash
dotnet run --project SoWrite.Tests     # crypto + storage round trips
dotnet run --project SoWrite.UiTests   # drives the real UI headlessly
```

`SoWrite.Tests` covers encryption round trips, wrong-password and
tamper rejection, nonce freshness, generator recipes, and the nesting rules —
including asserting that secrets never appear in the file on disk. Renaming a
protected folder gets its own checks, since it is a read-modify-write of a file
whose payload that code path never decrypts: the ciphertext, salt, nonce and
hint must all come back unchanged, and the original password must still open it. It also
covers the contrast maths and custom-theme loading, including hostile
`settings.json` files. Storage locations get their own block: pointer-file
resolution and its fallbacks, path containment and comparison, and relocation —
that a colliding destination is refused before anything moves, and that a move
failing part-way puts every file back.

> **The default location has to be absolute.** On Unix
> `Environment.GetFolderPath` returns an empty string for an XDG directory that
> does not exist yet — which a fresh account's `~/.local/share` does not. The
> combined path then comes out *relative*, so vaults land wherever the app was
> launched from and appear to move between launches. `AppPaths.XdgDirectory`
> falls back to the spec's own default, and the regression test was confirmed to
> fail against the old code rather than merely pass against the new.

> **Portability tests must use the production path shape.**
> `AppContext.BaseDirectory` always ends in a directory separator. An earlier
> containment check compared against `root + separator`, so it never matched and
> every "portable" path was silently written out absolute — copying the
> application folder to another machine pointed it back at the original. Every
> test passed, because they all supplied an app directory without the trailing
> separator.

> **Contrast anchors have to be mid-tones.** Black-on-white is 21:1 and a
> colour against itself is 1:1 under *any* monotonic channel curve, so those
> cases cannot tell a correct sRGB linearisation from a plain gamma — a wrong
> formula passed all three until `#808080` on white (3.9494) was added.

> **Threading note:** unlocking runs Argon2id on a background thread, so
> `DocumentViewModel.TryUnlock` and `TabViewModel.TryUnlock` marshal their state
> changes back to the UI thread. `Documents` is bound to a ListBox and must only
> be mutated there. Decrypt off-thread, apply on-thread.

`SoWrite.UiTests` runs the actual Avalonia views headlessly: it creates a
folder, adds documents, does a replace-all, renames a document by clicking its
title, protects and locks and unlocks at both document and tab level, closes the
folder, and re-reads the vault from disk. It drives the Storage section too:
cancelling a move reports it as cancelled rather than done, a settings-only move
leaves an open folder open, moving vaults with a folder open is refused, and a
colliding destination is refused without even asking. An absent vault directory
gets its own screen — asserted not to create the directory, to stay put when
Try again still fails, and to recover the folder list once the location is back.
A 300-folder relocation asserts the dispatcher keeps running while the move is
in flight (measured ~86,000 passes off-thread against exactly 1 when the work
was inline). It also writes PNGs of
every screen to `bin/Debug/net10.0/shots/`, clearing the previous run's first.

> **The shots directory is wiped on every run, deliberately.** Screenshots are
> numbered in the order they are taken, so adding a test shifts every number
> after it and the old files survive under names the new run never reuses.
> Reading one of those and taking it for the current build is an easy and
> convincing mistake — a stale startup screen was once read as evidence that a
> button had failed to render, when the button was there in the run's own PNG.

The rename clicks land through the headless input stack at the title's real
coordinates, so hit-testing and focus are exercised rather than assumed. That is
how a second click arriving only as a `DoubleTapped` — and so doing nothing —
was caught back when the title was a `TextBlock` with a tap handler. The field
now arms on focus instead, which has no such gap, and the harness asserts the
click leaves it both armed *and* focused: armed without focus would not receive
typing, focused without arming would swallow it. It also measures the field's
width against the header's, since a click target sized to the glyphs would pass
every behavioural check while being a fraction of the area.

It also drives the theme editor end to end — live preview, contrast warnings,
name collisions, rename, delete — and asserts that the dialog **cards** fit
inside the window. Every view-model assertion passes happily with a dialog's
buttons pushed off the bottom of the screen.

The startup background is checked by **sampling rendered pixels** rather than by
inspecting the brush, since a brush that is built perfectly and never bound to
anything is invisible from the view model. The harness reads single pixels out
of the captured frame and probes points chosen so the three image fits disagree
with each other: a 64px two-colour tile lands its halves the opposite way round
under stretching and under tiling at the same two coordinates, and only the
centred fit leaves the far corner showing the page colour.

> **Pick probe colours that a channel swap would change.** The first version of
> the sampler read the buffer as BGRA when it is RGBA, and every image probe
> passed anyway — `#00FF00` and `#FF00FF` are both unchanged by exchanging red
> and blue. Only the solid-colour check, which uses the theme's own `#16181D`,
> caught it. The probes are now orange and azure, which are each other's swap,
> so a channel error fails all of them.

> **Measure the card, not the button.** The obvious check — translate the Save
> button's position and compare it to the window height — reads as *inside* the
> window even when the button is far outside it, if any ancestor scrolls. That
> made the check silently vacuous. Settings and the theme editor therefore put
> their bodies in a ScrollViewer with the buttons pinned outside it, and the
> modal overlay deliberately does **not** scroll the card, so the card is
> constrained by the window and the measurement stays honest.

## Project layout

```
SoWrite/
  Security/      Argon2id + AES-GCM, SecretKey, password generator
  Text/          Whitespace-delimited token boundaries (double-click select)
  Models/        Serializable vault shapes (VaultFile, tabs, documents),
                 settings and custom themes
  Services/      VaultStore (file I/O), AppPaths (where everything is stored),
                 StorageRelocator (moving it), settings, themes, contrast maths,
                 window placement, clipboard, file manager, save dialog
  ViewModels/    Shell, startup, folder/tab/document, find-replace, dialogs
  Views/         Avalonia XAML; App.axaml holds the default palette
```

## Known gaps

- The native **export** save dialog is wired but exercised only by hand — the
  headless harness cannot open a system file picker.
- The **idle timer** itself (`DispatcherTimer`) does not tick under the headless
  test platform, so the harness calls `CheckIdle()` directly. The idle decision,
  save, lock and once-per-stretch guard are all covered; only the timer's
  delivery is untested.
- Plain text only: no bold/italic or fonts.
- No search across documents; find/replace works within the open document.
