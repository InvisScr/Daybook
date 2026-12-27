# Daybook — design notes

The long-form version: every decision, its reasoning, and the traps found along
the way. For a quick tour, see the [README](../README.md).

A small plain-text word processor for Linux that doubles as a copy/paste
password keeper. Built with C# and Avalonia, so it runs natively on Nobara — no
Wine.

## Running

```bash
dotnet run --project Daybook
```

## How it is organised

Three modes share one window, picked from the rail: **Notes**, **Tracker** and
**Alarms**. A mode is a whole side of the application rather than a screen
within one, and each keeps its own screen while another is showing, so stepping
across to check something does not close what you were working on.

`AppMode` is persisted as a **number**, so its members are appended and never
reordered — and the clamp that guards that number is written against the last
mode that exists rather than a literal, because getting it wrong there does not
fail to compile, it silently pins the application to Notes on every launch.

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
- Key-derivation settings read from a file are bounded (1–8 lanes, 1–6 passes,
  at most 128 MiB) before any work is done, so a hostile envelope is reported as
  damage rather than exhausting memory. At most two derivations run at once.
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
Stored as JSON at `~/.config/Daybook/settings.json` by default — separate from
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
[ThemeManager.cs](../Daybook/Services/ThemeManager.cs); adding one is a single
palette entry. Every **built-in** theme is checked by the test suite for 7:1
contrast on body text and 3:1 on muted text.

The editor's text size is pushed into the application's resources the same way a
palette is ([TypographyManager.cs](../Daybook/Services/TypographyManager.cs)), so
the slider resizes the real editor and saves the new size as you drag it. It is
clamped on load as well as in the slider, so a hand-edited
`"editorFontSize": 0` cannot produce an editor with invisible text.

> **FluentTheme overrides text colour on focus and hover**, with values
> hardcoded per light/dark variant rather than taken from any palette — a
> focused editor went pure white regardless of the theme. `TextBox:focus` and
> `TextBox:pointerover` in [App.axaml](../Daybook/App.axaml) put the palette back.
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
the parts Daybook does not paint itself — scrollbars, checkbox ticks.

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

## Alarms

An alarm is a schedule and a choice of how it should announce itself. There are
four schedules — once, every day, certain days, at intervals — and they arrive as
schedule *kinds* rather than as a new file format, which is what the shape was
chosen for on day one.

The interval one was called "every so often" first, and renamed after that was
read as an alarm choosing its own moment somewhere inside the gap rather than
going off on the dot.

### A one-off's date is optional

Most one-off alarms are "wake me at seven", and seven means the next seven.
Leaving the date alone gives exactly that: the alarm lands on today if that time
is still ahead and tomorrow if it has gone. Picking a date is for the times it is
not — a dentist appointment in a fortnight — and it stays exact when you do.

A time equal to *now* counts as passed and lands tomorrow. Setting an alarm for
the moment you are setting it is not a request for it to go off while your hand
is still on the control, and it is the same instinct that stops a new alarm
defaulting to the current minute.

A `DatePicker` offers no way to un-pick a day, so the screen carries **a switch**
— *On a particular day* — and the picker only exists while it is on.

Two earlier attempts were worse in instructive ways. A flat button reading "Any
day" beside the date ran together with it as one phrase — "September 8 2026  Any
day" — because flat buttons in Daybook are styled as text, and a control that
governs a field must not look like part of its value. Then a checkbox with the
picker left on screen but disabled: the theme dims a `DatePicker` so slightly
that both states rendered the same picture, and even faded, a field kept on
screen with nothing to say is still something to read and reason about. It is
simply absent now.

The switch is the same control the alarm's own on/off uses, so it reads as a
setting rather than as part of the date — but **recoloured to Daybook's own
accent**, because two identical switches on one screen look like two of the same
thing. That colour is set on the control rather than taken from the theme, which
is deliberate: it has to stay distinct from the alarm switch whatever accent the
theme picks, and following the theme would make both purple together.

The chosen day is kept while the switch is off, so turning it back on returns
what you had instead of an empty box.

Which of the two an alarm means is **recorded** (`AlarmSchedule.OnDate`). `At` is
a concrete instant either way, so this changes nothing about when the alarm
fires; it is what lets the screen show the toggle as it was left, and what makes
changing the time re-resolve rather than keep a day nobody chose. Absent means
"a day was picked", because every alarm written before the toggle existed had
one.

New alarms default to **the next seven o'clock** rather than tomorrow's. Always
tomorrow was too far the other way: an alarm set at five in the morning almost
certainly means today.

Resolution goes through the same wall-clock helper the repeats use, so "the next
seven" is seven on the morning the clocks change too.

### The schedule is a rule, and it never moves

A repeating alarm stores **no instant at all**. A daily alarm is `{ "kind":
"daily", "time": "07:00:00" }` and stays exactly that after it has gone off a
hundred times; when anything needs a time, `AlarmOccurrence` works one out from
the rule. Nothing is rewritten when an alarm rings.

The alternative was to store the next instant and advance it after each ring,
which is less code and was rejected for two reasons:

- **It drifts across a daylight-saving boundary.** Adding twenty-four hours to a
  07:00 alarm on the night the clocks go forward lands it at 08:00, where it
  stays for six months. Computing "the next 07:00 in local time" cannot, because
  the offset is looked up for the day the occurrence lands on. There is a test
  that walks a daily alarm through four hundred consecutive days and asserts it
  reads 07:00 on every one of them, and another that finds this machine's real
  transition and asserts the two occurrences either side of it are **23 hours**
  apart rather than 24.
- **It puts every future ring at the mercy of the advance step.** The stored
  schedule would be derived state that can disagree with the rule it came from,
  and a bug in advancing does not give you a slightly wrong time — it gives you
  an alarm that will not stop.

A repeating alarm therefore needs something else to make an occurrence *spent*,
because `Outcome` cannot: there is always another one coming. That job goes to
`FiredAt`, which records the occurrence last handled. It is why `FiredAt` must be
the time the alarm was **due** and not the time anybody noticed — it is compared
against the occurrence, not shown.

Two consequences worth stating:

- **A repeat is anchored to the moment it was set.** Without that floor, a daily
  07:00 alarm created at 06:59 has an occurrence "yesterday at 07:00" as far as
  the arithmetic goes, and its very first tick would announce it as missed — a
  brand-new alarm reporting that it failed to go off on a day it did not exist
  on. `Anchor` is required by `interval`, which has to count from somewhere, and
  is a lower bound for the other two. It is the **starting line, not the first
  bell**: an interval alarm's occurrences begin one whole gap after it. Treating
  the anchor as an occurrence made choosing "at intervals" ring the alarm the
  instant it was chosen, and again on every change to the number of minutes,
  because both of those write the anchor as *now*.
- **Coming back from four days away gives one row per alarm, and the row says
  four.** The scheduler asks for the latest occurrence on or before now, so the
  older ones are never enumerated as separate entries — four rows saying the
  same thing is one fact printed four times, and the alarm is one thing that
  wants one row. But "Missed" on its own after a holiday is true and useless, so
  `MissedCount` records how many went unheard and the row reads *"Missed 4
  alarms — last was due at 7:00 AM"*. The window runs from whichever is latest
  of the heartbeat, the occurrence last handled, and the moment the rule began:
  the heartbeat alone would over-count an alarm added since the last tick, and
  `FiredAt` alone would over-count one that has never fired at all.
  An alarm that rings *late* for its newest occurrence still reports the older
  ones behind it, since being back inside the wake grace says nothing about the
  fortnight before it.
- **The missed card names them, it does not only count them.** The aggregate
  sits on the first line and a roll call follows it — `Long gone — 1:00 AM —
  missed 1`, one line per alarm. The count alone was not enough, because the
  list *below* that card holds every alarm there is, in time order: "2 of your
  alarms went off while Daybook was closed" leaves you reading eleven rows to
  work out which two it meant, at the moment you least want to. The roll call
  states the number even when it is one, because it is a column rather than a
  sentence and a missing `1` beside a `4` reads as an omission.
- **A live alarm never erases the missed record.** The two answer different
  questions — "this is happening now" and "these did not happen while you were
  away" — so they are separate fields. `Outcome` says what happened *most
  recently*; `MissedAt` and `MissedCount` are a report that stands until it is
  dismissed. When both lived in `Outcome`, a repeating alarm ringing on time
  this morning overwrote `missed` with `rang` and took the whole summary off the
  screen, and silencing the banner acknowledged the missed record along with the
  noise. Dismissing the banner now clears only the noise; dismissing the summary
  clears only the report, leaving the outcome on the record either way.

A weekly alarm with no days ticked is refused rather than read as "every day" —
an alarm with nothing chosen is an unfinished one, and guessing would make it go
off seven times as often as anybody asked. The screen says so on the spot rather
than leaving something that looks set and is not.

**"I don't know this kind" and "this one isn't finished" are separate questions**,
answered by `IsKnownKind` and `IsSupported`. Both stop an alarm going off, and
they were briefly the same flag — so choosing "Certain days" and not yet ticking
any put up the forward-compatibility strip, telling the user their copy of
Daybook was too old to read a schedule it had written itself a second earlier.
Only an unrecognised *kind* earns that strip; a known kind with a gap in it names
the gap. This was found by running the application, not by the harness, which had
only ever asserted that such a schedule would not fire.

### An interval's starting time

"Every 3 hours starting at 8:00 AM" is the first ring and the rhythm after it:
8, 11, 2, 5. Set before 8:00, the first ring is 8:00; set at 10:30, the next is
11:00 — the rhythm holds rather than restarting from the moment of setting, and
the 8:00 that went by before the alarm was set is not reported missed.

It is stored as `startsAt`, but **that field is only shown back; the rings come
from `Anchor`**, placed on the rhythm by `AlarmOccurrence.IntervalAnchor` — the
last point of start, start + gap… at or before the moment of setting. The anchor
was already the starting line, one gap before the first ring, with nothing
before it owed as missed, so this needed no new rule. It also means a build
from before starting times — which reads only the anchor — rings at the same
times, unlike the end date and the week gap. A test drops `startsAt` and
checks the same twenty rings come out.

**On the list, a switched-off interval shows its start; a switched-on one, its
next ring.** The row's big time used to be the next ring whatever the switch
said, worked out from the clock — so a switched-off interval showed a ring that
was never going to happen, and a new one each time the list was rebuilt (every
minute, for a one-minute interval, on leaving and coming back). Off, it now
shows `startsAt`, or with no start chosen the `Anchor` — the moment it was set,
which is what it counts from — and neither moves, since switching an alarm off
or on does not touch the anchor. On, it shows the next ring, and the row
refreshes it on the shell's one-second clock the same way it does the countdown:
read only when the list was rebuilt, it sat on a ring already gone. Daily,
weekly and monthly rows are unaffected; they show the rule's time of day, which
does not move either way.

The start is today's date at the chosen time, so a gap that does not divide the
day keeps its rhythm from that day. Changing the gap recomputes the anchor from
the start. The rhythm is elapsed time, like every interval: across a clock
change, "every 3 hours from 8:00" goes on being three hours apart, and so shifts
by an hour on the wall clock. That is right for something like medication.

### Snooze

A snooze is **one extra ring on top of the rule**, kept in `snoozedUntil`, and
never a change to the schedule. The schedule does not move (see above), so
snoozing this morning's daily alarm cannot touch tomorrow's; and the snoozed
ring does not move `FiredAt`, which is what stops a repeat ringing its own
occurrence again. It is judged separately — `AlarmScheduler.ClassifySnooze`,
`EvaluateSnoozes` — but by the same timing rules as an occurrence, so a snooze
that came due while Daybook was closed rings late inside the wake grace and is
reported missed past it. A late snoozed ring is announced as on time, since the
"was due at" wording reads the occurrence and the snooze is not one.

**Snoozing switches a rung one-off back on.** It switched itself off as it rang
— precisely the moment somebody presses Snooze — and left that way the list
showed a snoozed alarm as off, with no switch to turn it off by. It has a ring
still to come, so the switch says so; once the snoozed ring has rung, it goes
off again the way it did the first time. The same for a repeat that has ended.
Both switches follow the alarm live from the shell's one-second clock, guarded
so following is not taken for somebody flicking them, because snoozing from
the banner or tray changes the switch without rebuilding the list.

Switching an alarm off **by hand** calls off its snooze, because "off" has to
mean nothing more will ring. So does re-arming it with a new time, **Cancel
snooze** on its screen, and turning *Allow snooze* off.
`AlarmScheduler.CallOffSnooze` is the one place that does it, and it puts a rung
one-off's switch back off as well — left on with nothing to ring, it would be
the "looks armed and never rings" state the one-off design exists to prevent.
The scheduler still waits for a snooze before it looks at `IsEnabled`, so the
ring comes whatever the switch says in between.

**Snooze is off unless an alarm allows it** (`snoozeOn`, default false): an
alarm meant to get somebody up should not grow a button that puts it off. Only
alarms that allow it get Snooze on their banner, and the tray's entry snoozes
only those, enabled only while one is ringing.

**The length** is per alarm (`snoozeMs`, with `snoozeUnit` for display, the same
arrangement as the sound's length), default ten minutes, clamped between a
second and a day. Each banner carries a box holding that length; changing it
there applies to that one snooze and does not touch the alarm. The tray has no
box, so it snoozes each ringing alarm for its own length. It reads the ringing
set and not the banners, like the tray's Dismiss — an alarm that asked for no
banner is ringing all the same, and the tray is its only way out.

Snoozing leaves the ringing set the same way a dismiss does — banner, sound,
tray and row all follow from that — and saves through the service, which
re-aims the timer at the snooze and primes the audio output a second before it
if the alarm has a sound.

**The alarm screen scrolls, with the scrollbar always drawn while there is more
to see.** Two things were wrong. Fluent's scrollbar auto-hides to a hairline until
hovered, so nothing said there was more below. And the gap around the form was
the `ScrollViewer`'s `Padding`, which Avalonia leaves *out of the scrollable
extent*: scrolled to the end, the last 44 px of the settings — Delete included —
were still below the window and could not be reached. The gap is now a margin on
the content.

The Notes, Trackers and Alarms lists were moved to the same arrangement, with
the scrollbar drawn, for consistency. They had **not** been losing anything:
they pad only the sides and the bottom, and with that padding put back the test
still finds the last row and the gap beneath it in reach — the loss on the alarm
screen needed its 24 px of *top* padding. The harness guards the markup so no
scrolling screen puts top or bottom padding on its viewer again; right-hand
padding, as the theme editor uses to keep the bar off its content, is allowed.

### Every few weeks

"Every 3 weeks on Thursdays" is a **weekly** alarm with `everyWeeks: 3` and a
start, `weeksFrom` — not a kind of its own, because it is the same days picker
asking the same question, with a gap. An ordinary weekly alarm stores both as
null, exactly as one written before this existed.

**The start is the user's, not the anchor.** The rule does not say which
Thursdays until somebody says which one is first, and the bin collection is this
week or it is not. `Anchor` could not carry that: it is reset to now on every
edit, so changing the alarm's time would silently move the whole cycle onto the
current week. The screen fills the start in once — the first chosen day on or
after today, so a Friday set-up for Thursdays starts next Thursday rather than
with an off week nobody chose — and then leaves it alone. It shows the next date
spelt out beside it, because "In 9 days" does not tell you whether that is the
right week.

Weeks are counted in **whole Monday-to-Sunday weeks** from the week the start
falls in, and nothing goes off before the start day itself. So every other week
on Monday and Thursday rings on *both* days of an on week, rather than each day
keeping a fortnight of its own, and a cycle started on a Thursday does not ring
on that week's Monday. A start in the past is fine and keeps its phase: two
alarms set today counting from 15 and 22 October are a week apart.

The day-at-a-time walk in `AlarmOccurrence` grows with the gap — a whole cycle
plus a week — so 52 weeks apart (the most allowed) still finds its next and its
last occurrence. A gap above one week without a start is not a schedule
(`IsSupported` is false), rather than a guess at which weeks were meant.

### Monthly, and rules that end

Two monthly kinds rather than one with two shapes: `monthly` (`dayOfMonth`, 1–31
or `-1` for the last day) and `monthly-weekday` (`week`, 1–4 or `-1` for the
last, and `weekday`). One kind with two optional sets of fields is a file that
can hold both, and then something has to decide which one it meant; two kinds
cannot disagree with themselves. They are also two different sentences — "the
14th" and "the second Tuesday" land on the same day only by accident — which is
why the picker offers them as two entries rather than one with a second question.

**A day the month does not have falls back to the month's last day.** The 31st in
April goes off on the 30th; in February, the 28th or 29th. Skipping is what a
calendar does, and it is the wrong answer for an alarm: "the 31st" for the rent
would fall silent five months a year with nothing to say so, and an alarm that
quietly does not go off is the failure this whole mode exists to prevent. The
screen says so beside the picker, but only when a day that can fall short is
chosen. "Last day" is a choice of its own (`-1`) rather than "the 31st", so the
file says what was meant.

**No fifth week.** Only some months have a fifth Friday, so offering it means
either a silently skipped month or a guess, and the case anybody means by it is
"the last", which every month has.

Each month has exactly one occurrence, which is what lets `AlarmOccurrence` walk
a month at a time and stop after three, the way the weekly case walks a day at a
time and stops after eight. Tests walk 24 consecutive months of "the 31st" and
of "the last Friday", and pin the edges an off-by-a-week gets wrong: a month
that *starts* on the weekday asked for (first Tuesday of September 2026 is the
1st) and one that *ends* on it (last Monday of November 2026 is the 30th).

**An end date (`until`) is a local date, inclusive, on any repeating kind.** A
date, because that is the question people ask — "until the 30th" — and an
instant would need a time of day nobody chose. Inclusive, because "until the
30th" that stopped on the 29th would be a day short of what it says. It is
applied in exactly two places, both in `AlarmOccurrence`: `Next` returns nothing
past it, and `LatestOnOrBefore` treats any moment past it as the end. Every
other question — what is due, how many went unheard, how long to sleep — goes
through those two, so a rule cannot be ended in one place and still running in
another.

The `LatestOnOrBefore` half is the subtle one. Past the end, the most recent
occurrence is **the last one there was, not none**. Coming back on the 20th to a
daily alarm that ended on the 11th has to report the 10th and 11th as missed and
switch the alarm off; answering "none" would have the final unheard mornings
vanish because the rule stopped before anybody looked, and answering "this
morning" would report mornings after the end.

**"Ended" is not "the date is behind us".** `HasEnded` asks whether there is a
next occurrence at all. An end date of today with this evening's ring still to
come has not ended; one set before the rule's first occurrence — a monthly alarm
on the 28th, set on the 3rd to end on the 20th — has ended already, although its
date is a fortnight off. The screen warns about both as the thing to change.

### Why the alarms file is the one thing not encrypted

`alarms.json` sits beside the vaults, in the clear. That is a deliberate trade
and the reason is simple: an alarm has to be readable the moment the application
starts, before any password has been typed, or it cannot go off on a machine
that has just booted. An alarm clock that only works after you have
authenticated is not an alarm clock.

The cost is that the **name you give an alarm is plain text on disk**, unlike
everything else Daybook stores. The Alarms screen and the README both say so.

It is still written `0600`, and it is registered with `VaultFileIo` as a file
the application manages. That registration matters more than it looks: the
directory hardening treats a file it does not recognise as evidence the
directory belongs to the user and leaves the permissions alone — so one
unregistered plain-text file would have switched off owner-only mode for **every
encrypted folder sitting next to it**. Trackers fell into that trap once
already. The set-aside `alarms.json.bad` counts as ours for the same reason.

### Rang, late, and missed

The whole feature turns on one persisted value: `lastSeen`, a heartbeat written
on every scheduler tick and flushed again on exit. Comparing it against the
clock says whether anything was awake when an alarm came due.

| `now - lastSeen` | `now - due` | Outcome |
|---|---|---|
| within 90s, and the alarm is not older than the heartbeat | any | **Rang** — the app was here. Sounds. |
| stale | ≤ wake grace | **Late** — sounds, and names the time it was meant to be. |
| stale | > wake grace | **Missed** — listed on the Alarms screen, silently. |

The wake grace defaults to ten minutes and lives on the Alarms screen rather
than in the settings dialog, because it is a rule about alarms. Zero disables
late ringing.

**Nothing asks the operating system why it was away.** A quit process, a
suspended machine and a starved dispatcher are indistinguishable from outside
and want the same answer, and asking `logind` would mean a DBus dependency to
learn nothing that changes the outcome.

Two consequences worth stating:

- The **first tick happens at `Start()`**, not after the first interval. That
  tick is the entire reason for starting: waiting would let an alarm two minutes
  late — still worth a noise — age past the wake grace and be filed as missed.
- The scheduler never sleeps longer than **sixty seconds**, however distant the
  next alarm. The cap is about the heartbeat, not the alarms: sleeping six hours
  would leave `lastSeen` six hours stale, and everything due in between would
  then look as though the machine had been asleep.

An alarm is spent once it has an outcome. Without that check the same overdue
alarm would be found again on every tick and ring forever. Editing its time
re-arms it — an alarm given a new time is a live alarm again, and leaving the
old outcome on it would mean the new time silently never arrives.

### A one-off switches itself off

Being spent already stopped it firing twice, but nothing on the row said so. An
alarm still switched on, showing a time, is an alarm that looks armed — and the
worst case is precisely the ordinary one, a **dateless** alarm, where the time is
all there is to read: a 7:00 one-off that had rung was indistinguishable from a
daily 7:00 waiting for tomorrow. The switch is the one part of a row that can
tell those apart, so the ringing turns it off.

Only a one-off — or a repeat whose **end date** has just run out, which is in
exactly the same position: it has had its last moment. Asked from the occurrence
just handled rather than from now, so an alarm caught up after a week away does
not depend on how long the week was. Any other repeat that turned itself off on
ringing would be an alarm cancelling itself.

That leaves two things to get right on the way back, both of them consequences
rather than extras:

- **Switching it back on rolls it forward.** Re-arming an alarm whose time is an
  hour behind us puts an overdue alarm in the list, and the next tick rings it —
  the switch would make a noise instead of setting an alarm. A dateless one moves
  to the next time the clock reads that. A **dated** one cannot: it was asked for
  on a particular day, and quietly moving it to another would be answering a
  different question. So that switch **refuses** — see below.
- **Editing a spent alarm's time switches it back on too.** Reusing yesterday's
  alarm by giving it a new time is the obvious thing to do with it, and the
  result has to be armed — an alarm that looks set, is set, and never goes off is
  the worst of the three states it could be in. Only for one that **switched
  itself off**: an alarm switched off by hand was switched off deliberately, and
  adjusting its time is not a request to have it back. This used to read the
  outcome alone, which was wrong for repeats — a daily alarm has an outcome as
  soon as it has rung once, so one switched off by hand came back on the moment
  its time was touched. It now means a spent one-off, or a repeat that had
  ended, and only when the edit leaves it something to go off for.

### A day that has gone cannot be armed

The switch on a dated one-off whose day is behind us **winds back and says
“That day has passed — pick a new date.”** — on the row and on the open alarm
alike, from one string, because two screens refusing for the same reason should
not word it two ways. A repeat whose end date has run out is refused the same
way, with **“Its end date has passed — pick a later one, or turn the end date
off.”** Both switches ask `AlarmSummary.WhyCannotArm`, so the two screens cannot
come to refuse different things.

Allowing it was the obvious thing and it was wrong in a way that took running the
code to see. I described the consequence as "it rings immediately"; it does not.
The alarm is a week overdue, so it is far past the wake grace, so it is
classified **missed** — which is the silent path — and the missed rule switches
it off again. Measured end to end:

```
re-enabled a week later:  At=9/13 7:00 AM   (not rolled, by design)
next tick:                rang=0  outcome=missed  enabled=False
row reads:                Sunday 13 Sep · Missed — was due at 7:00 AM
```

So the switch appeared to do nothing at all, and left behind a missed report
about a day that had already been dealt with. Refusing is both quieter and more
honest, and it points at the one control that fixes it — the date picker is on
the same screen, and choosing a day ahead re-arms the alarm on its own.

**The wind-back has to be posted to the dispatcher, never done inline.** Avalonia
will not let a bound control be written back during its own update, so setting
the property from inside the change notification is silently swallowed: the view
model and the alarm both go false while the switch sits there in the on position
— which is the exact "this does nothing" appearance the refusal exists to remove.
Asserting on the view model passed the whole time; only driving the real
`ToggleSwitch` caught it.

The row also had to stop leading with `Off`. That check ran before the outcome,
so the moment an alarm switched itself off on ringing, `Missed — was due at 7:00
AM` became `Off` — the fix meant to make an alarm's state clearer would have
erased the one thing most worth reading about it. `Off` now means off *with
nothing to report*.

### The screens

The alarms side is a **list and an open thing**, like the other two: an
`AlarmsViewModel` listing every alarm and an `AlarmViewModel` for the one you
clicked. That is the shape of the whole application — a list of named things,
opened by clicking one — and an alarm that unfolded inside its own list would
have been the only screen in Daybook that did not work that way.

The list gives each alarm one row: the time, the name, a one-line summary, and
the on/off switch. The switch is on the row and **outside the button that
opens it**, because turning an alarm off is the commonest thing anyone does to
one and it should neither require opening it nor open it by accident.

The open alarm's toolbar is the open tracker's, deliberately: `← Alarms`, then
the accent rule and an `ALARM` label over the name, with the summary, the switch
and Settings on the right. Delete lives here rather than on the list, where you
can see what you are deleting. The mouse's back button steps out of it, the same
step the header button makes.

Two things follow from list-and-open that are easy to get wrong:

- **The list is built once and kept**, unlike the tracker list which is rebuilt
  per navigation. It subscribes to `AlarmService.Changed` so it follows an alarm
  going off, and a fresh instance per Back would leave the old one subscribed —
  a handler and a dead view model added every time you pressed Back.
- **Returning refreshes it.** An alarm can come back renamed, rescheduled,
  re-armed or deleted, and the deletion is the one the row cannot survive.

**The countdowns move with the clock.** "In 3 min" is only true for a minute, and
the rows were originally built by `Refresh`, which ran only on navigation — so a
list left open went on claiming an alarm was three minutes away long after it had
rung, and only telling you the truth if you walked away and came back.

**The countdown counts in seconds under an hour**, and rounds rather than
truncates above it. Truncating is what made an alarm set nine minutes out read
"In 8 min" the instant it was set — a minute apparently vanishing — and it did
the same thing a band higher, showing "In 2 days" for one three days off. It was
worst on an interval, where the gap is measured from the moment you chose it, so
the alarm appeared to ring late against its own countdown. Under an hour the
seconds are shown and the arithmetic is legible; above it they are rounded away
rather than thrown away, which is never more than half a unit out and never reads
as a unit having gone missing.

An interval's `Anchor` is cut to a **whole second** for the same reason. It is
what the occurrences are counted from, so a fraction kept there lands every
future one part-way through a second — an alarm ringing at `23:15:22.6026745`,
and a countdown that can never reach a round number. The one-off default already
drops seconds so an alarm fires on the minute it says; this is the same instinct.

They ride the **clock that is already ticking every second for the rail** rather
than each screen keeping a timer of its own. That is the same reason the tray
tooltip is handed over inside an existing refresh: a second writer on the same
text is how one of them ends up wiping the other. The cost is a handful of short
strings rebuilt per second and thrown away unchanged, because each row compares
the new wording against the old and raises a binding change only when it differs
— one update a minute, and none in between. The row's big time is compared and
refreshed the same way, which is what moves a switched-on interval on to its
next ring.

`AlarmSummary` is a static formatter shared by both. The row you clicked and the
header you land on describe the same alarm and must not word it two different
ways; two copies of that logic would drift, and the drift would be visible.
It drops its countdown when the day already says the same thing — "Tomorrow ·
In 1 day" is one fact twice — and keeps it where it is the more precise of the
two ("Tomorrow · In 22 h 11 min"). A repeat reads its rule on this line too —
"Weekdays · In 14 h".

The name is renamed **by clicking the header and typing**, as a document's is —
there is no "Name" box restating what the toolbar already shows. What is typed
goes to a draft applied on Enter or on leaving the field, so Escape abandons it
and a rename reaches the disk once rather than per keystroke. Unlike
`FolderViewModel`'s version there is no armed/unarmed flag: that exists because
one header field serves every document in turn and can keep focus across a
switch, whereas this screen is one alarm and is discarded when you leave it.

### The three channels

Each alarm picks its own, because they fail differently: a sound is useless in a
meeting, a notification is easy to miss, and the banner is only seen if the
window is up. Each is attempted independently and none can stop the others.

**Sound** shells out, the way `ShellService` hands a path to `xdg-open` —
Avalonia has no audio, and a media stack is a lot of dependency for one short
file. The player is chosen **by file extension**, not by taking the first one
installed:

| Extension | Players, best first |
|---|---|
| `.wav` | `paplay`, `pw-play`, `aplay`, `ffplay` |
| `.ogg` `.oga` `.opus` `.flac` | `paplay`, `pw-play`, `ffplay` |
| `.mp3` `.m4a` `.aac` | `ffplay` only |

Returning "nothing can play this" is a real answer. `aplay` handed an `.ogg`
writes noise or nothing and exits happily, so falling back to any-player-at-all
would fail in the one way that matters: silently, at the moment the alarm was
needed, looking exactly like an alarm that was never set. The check runs when
the file is chosen, while there is still time to pick another.

**How long the sound goes on** is the alarm's own choice, out of four: once, a
counted number of times, for a stretch of time, or until it is dismissed. One
picker rather than several limits that all apply at once — "five times or two
minutes, whichever comes first" is two rules about one noise, and a screen
stating both describes something nobody asked for. A timed repeat is cut off
part-way through its last play rather than allowed to finish, because a
two-minute limit that runs to two minutes and six seconds is not a limit.

The repeat hangs off **the player process exiting**, never off a timer set from
the file's length. That is the whole reason it works everywhere: nothing in
Daybook can measure how long an `.oga` is without `ffprobe` or `soxi`, neither of
which is implied by the players it relies on — and none of that matters, because
"it stopped" is the only fact a repeat needs. The same limitation is why the
progress shown while one plays is a count of rings and not a countdown of
seconds: "Ring 2 of 5" is something this application knows exactly, and "8
seconds left" is not.

**A length may be fractional and in milliseconds**, and it is stored as
`repeatMs` — not by making `repeatSeconds` fractional, which would have been the
obvious change and a destructive one. Older builds parse `repeatSeconds` as an
integer, a `1.53` there fails the whole file, and a file that fails is set aside
as `.bad`: every alarm gone from that copy, over the length of one sound. So
`repeatSeconds` is still written, rounded and never below one (older builds read
zero as "no limit"), and only `repeatMs` is read. If the two disagree, an older
build has changed the length — it writes the field it knows and carries the
other through stale — and the seconds win.

The unit it was typed in is kept beside it as `repeatUnit`, for display only, so
1.53 seconds does not reopen as 1530 ms. It cannot disagree with the length,
because it is not part of it: a wrong unit only shows the same length in other
units. The number box formats with up to three decimals; a whole-number format
looked fine while typing and then drew a stored 0.75 as "1", which the next edit
would have saved.

**The output is woken before the sound.** The sound server suspends an output
after a few idle seconds (WirePlumber's default is five), and resuming it takes
a few hundred milliseconds that come off the front of whatever woke it — the
first note of an alarm, or all of a quarter-second one. So a silent WAV is
looped through `paplay`/`pw-play` first, and kept going until the run is over,
which also stops the output dozing off between rings.

- **The scheduler starts it a second early.** For an alarm with a sound, the
  service ticks once at `due − WarmUp` and primes the output, so at the due time
  the sound starts at once and on time. Only a preview, or an alarm caught up on
  waking, waits the second in `Play` itself; the preview says "Starting…" for it.
  A prime with nothing after it lets go after five seconds.
- **Only through the sound server.** Never `aplay`: a silent stream sent
  straight to a raw ALSA device would *hold* it, and the alarm could not open it.
  Without a server player there is no warm-up, and sound plays as it always did.
- **Lengths count from the real sound.** Both the cut-off timer and the elapsed
  time the repeat decision reads start when the first ring does, not when the
  warm-up did — counting the wait would take a second off every timed limit.
  The two are separate, and a test exists for each because removing either
  alone went unnoticed by the other.
- **A sound that starts late can fail late.** After a warm-up, `Play` has
  already returned, so a player that will not start is reported through a
  callback onto the alarm's banner (or the preview's line), rather than lost.

This fixes the output resuming, not the player's own launch, which is far
shorter. No test can hear whether a start was clipped: the harness checks the
order and timing of what is started and stopped, not the sound.

Two consequences of hanging it off the process:

- **A run carries a token, bumped before anything is killed.** Killing a player
  makes it exit, and an exit is the signal that starts the next repeat, so an
  outgoing player's death must not be read as its sound ending naturally. The
  case this really guards is one alarm's sound replacing another's, where a new
  repeat rule is installed before the old player has finished dying.
- **A play that ends almost instantly did not play.** Three of those in a row
  mean the sound device is the problem rather than the file, and "until
  dismissed" answers each one by starting another — which is not an alarm
  ringing but a process spawned in a tight loop. Three rather than one, because
  a first play cut short by a busy machine is ordinary, and an alarm that gave up
  on its own first stumble would be worse than the fault it was avoiding.

`AlarmDelivery` gained `[JsonExtensionData]` at the same time, which it had
always lacked. Without it a build older than repeating would have dropped every
repeat field on its first save, leaving an alarm set to ring until dismissed
ringing once, with nothing on screen to say it had changed — the same failure the
schedule was protected from on day one. A repeat mode this build cannot read
plays the sound **once**, which is the opposite reading to an unknown schedule
kind and deliberately so: an unreadable schedule means "I cannot work out when
this alarm is" and the safe answer is silence, whereas an unreadable repeat mode
means only "I cannot work out how long to keep making this noise" and the alarm
itself is still perfectly legible. Refusing there would silence an alarm over a
detail of its sound.

**Notifications** use `notify-send` and are fire-and-forget. A button on the
popup does *not* need a DBus client, as this section used to say: `notify-send`
0.8 has `-A/--action` (prints the chosen action) and `-w/--wait`. Snooze was
nonetheless kept off the popup, by choice. A popup with a button means a
tracked child process per notification; `--wait` cannot say *why* it closed —
expiry, its X and the desktop's "clear all" look the same; and with no
notification daemon running it exits at once, which must not be read as a
snooze. The banner and the tray do the job without any of that.
The label is the user's own words, so it goes in the argument list as a single
entry behind a `--` terminator — a label of `-u critical` is text, not two more
flags.

**The banner** is one banner *per ringing alarm*, stacked. Each carries its own
name, the time it means if that is not now, and its own Dismiss.

It began as a single banner that counted them, and that was wrong in the way
that mattered: three alarms at once read "3 alarms", which is the least useful
thing it could have said. The question at that moment is *which* of your alarms
these are, and the count could not answer it — while the one button on offer
cleared all three, so pressing it took the evidence away rather than revealing
it. A count is a summary of something you can already see; here there was
nothing to see.

The sound is the awkward part of dismissing one at a time, because there is only
ever one playing — `SoundService` holds a single process. It is stopped when no
alarm still ringing asked for a sound, rather than the moment any one of them is
dismissed: silencing a quiet alarm should not silence a noisy one still going.

**One banner per alarm, not per occurrence.** A repeat left undismissed rings
again on its next occurrence, and the first version of this added a fresh
identical row each time — an interval alarm set to every minute grew an unbounded
column of the same name, which is a worse version of the count it replaced. The
banner it already has counts instead: *"interval — rang 4 times"*. Also found by
running the application; the harness test fires three different alarms once each
and structurally cannot reach this.

The tray's **Dismiss alarm** still clears the lot, because it exists for an alarm
going off with the window hidden, where there are no banners to press.

The banner lives in the window's chrome, above the mode's content, not on
the Alarms screen. An alarm set on the Alarms screen almost always goes off
while you are somewhere else, and one you could only see by switching modes
would be no alarm at all. It is not a dialog either — it must not stop you
working. It also carries any channel that failed, so an alarm whose only sound
file has since been deleted says so rather than looking like it never ran.

The tray gets **Dismiss alarm**, enabled only while one is ringing: a noise that
started with the window hidden should not require restoring the whole
application to stop. A ringing alarm also takes over the tray tooltip — handed
over inside the existing one-minute label refresh rather than written by a
second writer, which would have had the timer wipe the alarm message within
sixty seconds.

### Forward compatibility

Both `Alarm` and `AlarmSchedule` carry `[JsonExtensionData]`. A build that meets
a kind it does not know refuses to fire it — refusing to guess is the only safe
reading of a schedule it cannot work out — but it must also hand back every
field it did not understand when it saves. Stripping them would leave a
repeating alarm sitting in the list looking perfectly fine and never going off
again. There is a test that writes a `"yearly"` alarm by hand, edits something
unrelated, saves, and asserts its `"month"` is still in the file.

That fixture has had to move twice — from `"weekly"`, then from `"monthly"` —
because each time the kind it named was implemented, the test went on passing
for the wrong reason. **Re-check it whenever a kind is added.**

**The end date and the every-few-weeks gap are the two fields an older build
will not honour.** They survive its saves, but a build from before them sees an
ordinary daily or weekly alarm, which it can read perfectly well, and keeps
ringing past the end, or every week. That is the lesser failure
— too often, never silent — and the alternative, a new kind for every repeat
that happens to have an end or a gap, would have made those settings change what
the alarm *is*. Monthly alarms have no such gap: older builds do not know the kind, and
refuse it.

## Checklists

A checklist belongs to a tracked item (`TrackerItem.checklists`), and its goal is
stored on it rather than among the item's number goals. `ChecklistState.At` works
out where one stands at a given moment, and `GoalEvaluator` counts it beside the
rest, so the open tracker and the tray cannot disagree. **The countdown leaves
checklists out.** It once required them to be ticked still when the wait was over,
so an unticked one hid the time left, and so did an interval due to clear first.

**Nothing is reset, and nothing is counted down in the file.** Each tick stores
when it was made. A Routine's tick counts only on the day it was made, so
midnight clears it by being passed, whether or not the app was running. "Before
the next 3 logs" stores the 3; what is left is worked out from the entries, so
undoing one, or correcting its time, puts the count right by itself. Only entries
logged after the number was set count, and a Routine's count is whole again each
midnight. Entries with an unknown time are not counted, because they cannot be
put before or after a tick.

**A deadline is judged by the last tick.** Past it, a list is Missed, or Late
where finishing late still counts. Late is drawn in the warning colour rather
than red because it can still be met. A To-do finished on an earlier day is in
time today, and does not pulse again.

**At intervals, the clock runs by itself** from when the goal is switched on, and
midnight has no say. Only the interval last written down is stored: when it
began, and for each line its counts so far and whether it was left over from the
one before (`owed`). `Checklist.TallyAt` works out the rest. That holds because
`Checklist.Settle` runs before every change to the list or its goal, so stored
ticks always belong to the stored interval, and each one since then went by
untouched. Skipping `Settle` would count a change as having been so all along.

**Each interval ends one way for each line**: met, late or not met. A line that
is owed counts as nothing until it is ticked, which is late, or the next interval
goes by without it too, which is not met. So no interval is counted twice.
A late tick is for the interval before, so it clears two seconds after it was made
and leaves the line free for the one running. That too is worked out from the
time of the tick rather than done by a timer.

Switched off, it stands still and misses nothing. Changing the length starts a
new interval, or a shorter one could already have gone by. To-dos are done once
and are not offered this.

An empty checklist is always met: there is nothing left to do. It never pulses.

Turning a Routine into a To-do first drops the ticks midnight had already
cleared. They are still in the file, and would otherwise all come back.

Rows are changed in place and never rebuilt by an edit. Leaving a field is what
commits it, and a rebuild at that moment would take away whatever was being
clicked.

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

The vault directory defaults to `~/.local/share/Daybook/Folders` — see
[Where your data lives](#where-your-data-lives) for how to find or change it.

Written via a temp file plus atomic replace, so a crash cannot leave a
half-written vault. The format is plain UTF-8 JSON (no BOM), with encrypted
regions carried as base64 — easy to inspect and to recover by hand if you ever
need to.

### What guards a write

Several copies of Daybook can share a data directory, and a drive can disappear
while a file is open. Each write therefore goes through `PrivateFile` and
`VaultFileIo.Save`, which refuse rather than guess:

- **A lease per directory.** A writer takes a non-blocking `flock` on the
  directory for the length of the write. If another copy holds it, the save is
  refused and can be retried.
- **The file must be the one that was read.** An editor remembers the hash of the
  bytes it opened. If the file on disk differs, the save stops and asks for it to
  be reopened, instead of overwriting someone else's change.
- **The directory must be the original one.** Once storage is registered, a
  hidden `.daybook-source` file carries its id, matched against `storageId` in the
  settings. A different drive mounted at the same path is treated as unavailable.
- **No symbolic links.** Every component of a storage path is checked, and a link
  anywhere in it is refused — including one above your home directory. Use the
  resolved path.

When a save fails, Daybook tries to write a separate copy to `Recovery/` beside
the *default* settings file, even for a portable install, and shows its path.
That copy has the protection the edit had, so an unprotected folder leaves a
readable one. If a protected folder cannot be saved as it closes, its encrypted
changes wait in memory behind a **Retry save** banner; they do not survive a
forced exit.

`settings.json` also records a fingerprint of each file you have opened
(`fileTrust`, beside the older `vaultCounters`), so a file that was replaced,
rolled back or stripped of its password since is flagged when you open it. This
is a warning, not a proof: anyone who can rewrite both the settings and the data
can defeat it.

### The second copy

A mirror is registered, not just pointed at. **Settings → Backups → Choose…**
writes `.daybook-mirror.json` into the chosen directory, and copying requires
that manifest to match the ids in the settings. The directory must be empty or
already be this store's registered mirror.

> **A second location set up before 0.2.0 has no manifest, so copying to it stops**
> until a location is confirmed again. Its existing files are left alone, which
> also means the same non-empty directory is refused: choose a new, empty one.

A file that cannot be read or written is left as it is and the rest are still
copied. The run then counts as failed: the warning names the file, and the copy
is tried again. An original that cannot be read is never treated as deleted, so
its last good copy stays. A wrong drive, a changed registration or a copy edited
outside Daybook still stops the whole run.

Files removed from the store move to `.daybook-recovery` in the mirror rather
than being deleted. Setting a password does not protect copies made before it.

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

The titlebar reads **Daybook** and nothing else, whatever is open. Window titles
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
python3 -m json.tool ~/.local/share/Daybook/Folders/YourFolder.swv | head -40
```

- A **protected folder** has a `protection` object and no `payload`.
- A **protected tab** has a `protection` object and `"docs": null` — the null is
  the point: there is no plaintext document list at all.
- A **protected document** has a `protection` object and no `content`.

The most direct check is a canary: pick a word you know is inside a document and
grep the raw file for it.

```bash
grep -c 'some-word-from-your-notes' ~/.local/share/Daybook/Folders/YourFolder.swv
```

`0` means it is not there in the clear. Anything above zero means that content is
not encrypted, and the item holding it needs a password.

Check the path first. If the file is not there, `grep` prints an error rather
than a count, and an error skimmed quickly looks a lot like a pass.

### Where your data lives

Daybook writes exactly two things, and by default they are in two different
places:

| What | Default location |
|---|---|
| Your folders (`.swv`) | `~/.local/share/Daybook/Folders/` |
| Preferences and custom themes | `~/.config/Daybook/settings.json` |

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
shown in the Storage section. A `paths.json` that parses but names an unusable
place is different: a settings file that collides with stored data, or a path
through a symbolic link, stops Daybook at a repair message before it opens or
writes anything.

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
unmounted share — Daybook says so and waits, rather than creating an empty
directory in its place and showing a folder list with nothing in it. That
distinction matters: an empty list looks exactly like having no folders, and
acting on it means writing new vaults onto whatever filesystem happens to be
mounted at that path, which then shadows or blocks the real one. **Try again**
re-checks; **Change location…** opens Storage settings. The default location is
treated differently and is created on first run, which is what it is for.

The limit of the all-or-nothing guarantee: rollback happens in the running
process, and there is no on-disk journal. If Daybook is **killed** mid-move — force-quit, OOM,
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
  menu item does the same thing. See [TextTokens.cs](../Daybook/Text/TextTokens.cs).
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
(drops `0O1lI|` and friends), an approximate strength estimate, and Copy / Insert-at-caret.
Uses the OS CSPRNG and guarantees at least one character from every enabled
class.

## Tests

Two console harnesses, both exit non-zero on failure:

```bash
dotnet run --project Daybook.Tests     # crypto + storage round trips
dotnet run --project Daybook.UiTests   # drives the real UI headlessly
```

`Daybook.Tests` covers encryption round trips, wrong-password and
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

Alarms get four blocks. The **scheduler** is pure — no clock, no timer, no files
— so every boundary is asserted at the exact second rather than waited for:
equality is due, one second early is not, and the wake grace is fed from the
constant under test rather than a literal so changing the default cannot quietly
invalidate the assertions. The one that earns its keep is *an alarm is only ever
handed out once*: without it a spent alarm would be found again on every tick
and ring forever. The **store** covers the round trip, hostile JSON, the
set-aside of an unreadable file, and forward compatibility. The **service** is
driven across a simulated close and relaunch through a real file on disk. And
delivery goes through an injected `IAlarmDelivery`, which is what makes *a
missed alarm makes no sound* an assertion rather than a hope — the harness
counts what would have reached the user, and for a missed alarm the count must
be zero.

> **A test that only checks the classification would pass a service that
> dropped a ringing alarm on the floor.** Both the scheduler's verdict and the
> delivery attempt are asserted, separately.

In `Daybook.UiTests` the banner is checked **from Notes**, and its screenshot is
taken there, because showing while you are in another mode is the entire reason
it lives in the window's chrome. Every edit on an alarm card is checked twice:
once on the view model and once by opening a fresh `AlarmStore` and reading the
file back, because an alarm that was set and lost to a crash is the failure this
feature cannot absorb.

> **`XDG_DATA_HOME` is redirected once for the whole harness**, and the argument
> to `AppPaths.Resolve` moves the *pointer file*, not the data. Three alarm
> blocks therefore shared one `alarms.json`, and the missed-alarm test was
> reading the previous block's alarm and reporting "rang" — correctly. Each
> block now clears the file first.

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

`Daybook.UiTests` runs the actual Avalonia views headlessly: it creates a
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

The `*Checks.cs` files in both harnesses are regression tests from the December
2026 security reviews, run from the end of each `Program.cs`. Their labels
(`W03`, `AF02` and so on) match the findings in
[SECURITY-REMEDIATION.md](../SECURITY-REMEDIATION.md).

## Project layout

```
Daybook/
  Security/      Argon2id + AES-GCM, SecretKey, password generator
  Text/          Whitespace-delimited token boundaries (double-click select)
  Models/        Serializable vault, tracker and alarm shapes, settings and
                 custom themes
  Services/      VaultStore (file I/O), AppPaths (where everything is stored),
                 StorageRelocator (moving it), AlarmScheduler/AlarmService,
                 SoundService, NotifyService, settings, themes, contrast maths,
                 window placement, clipboard, file manager, save dialog
  ViewModels/    Shell, startup, folder/tab/document, alarms, find-replace,
                 dialogs
  Views/         Avalonia XAML; App.axaml holds the default palette
```

## Known gaps

- The native **export** save dialog is wired but exercised only by hand — the
  headless harness cannot open a system file picker.
- The **idle timer** itself (`DispatcherTimer`) does not tick under the headless
  test platform, so the harness calls `CheckIdle()` directly. The idle decision,
  save, lock and once-per-stretch guard are all covered; only the timer's
  delivery is untested.
- **Alarms depend on external commands**: `notify-send` for notifications, and
  one of `paplay`/`pw-play`/`aplay`/`ffplay` for sound. A missing one is
  reported in the banner rather than failing quietly, but no automated test can
  confirm a sound was audible — the player choice, the argument building, the
  rang/late/missed decision and the repeat wiring are all covered; whether the
  noise reached the room is hand-checked. The repeat test plays a generated
  half-second of silence through a real player and counts the rings, so it says
  nothing about audibility, only about the chaining.
- **An alarm's end date is ignored by builds from before end dates existed** —
  they keep ringing past it (see *Forward compatibility*); likewise an
  every-few-weeks alarm rings every week there. No yearly alarms and no "fifth
  Friday".
- **No Snooze button on the desktop notification** — snooze is on the banner and
  the tray only (see *Notifications* for why). A build from before snooze
  ignores `snoozedUntil`, so a snooze set here does not ring there.
- Plain text only: no bold/italic or fonts.
- No search across documents; find/replace works within the open document.
