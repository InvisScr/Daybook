# Changelog

Each release's section below becomes its notes on GitHub.

## Unreleased

- **Goals on every number.** Totals, averages, the time since the last entry and
  both midnight forecasts can each have a goal, set from the foot of the card. A
  goal on the forecast, such as "Midnight, usual, under 9", counts down to when
  it will next be met.
- The **All goals** card combines them: all of them, or any one. Goals still
  count when their card is hidden, until you switch them off.
- **Goal interval** and **Daily goal** are no longer cards of their own. Existing
  ones move to "Time since last" and "Today's total", switched on. If an item had
  both, the tray and Goal remaining now wait for both.
- New items start with no goals, instead of a one-hour interval.
- The tray says "goal met" instead of "due now".
- **One bad file no longer stops the second copy.** The other files are still
  copied, and the warning names the one that was not.
- **Checklists.** Add Routine and To-do cards to an item from **Cards ▾**. A
  Routine's ticks clear at midnight and a To-do's stay. Finishing one can count
  toward your goals: today, by a set time, or before the next few logs. A
  Routine can also repeat at intervals, and each line counts how often it was
  met, late and not met.
- When the goals cannot be met today, **Goal remaining** shows how long to wait
  anyway, past midnight if need be, above "Not today".
- **Goals can be hidden on their card.** A goal's On box has a middle setting,
  **On (hidden)**: it still counts and pulses, but the card shows only
  whether it is met. A goal that is off shows just "Off".
- **An older Daybook does not know about these goals or checklists.** It drops
  them if it saves a tracker this version has updated, so update every copy that
  shares one.

## [0.2.0] — storage and privacy fixes

Download `daybook-0.2.0-linux-x64.tar.gz` and its matching `.sha256` file.
Check the download with `sha256sum --check --strict daybook-0.2.0-linux-x64.tar.gz.sha256`
before extracting it. Existing encrypted folders and trackers need no conversion.

- **If you use a second backup copy, set it up again after updating.** Copying
  to a location chosen in 0.1.0 stops until you do. Go to Settings → Backups →
  **Choose…** and pick a new, empty directory. The old directory is refused
  because it is not empty, and the files in it are left as they are.
- Daybook checks the storage location again when you unlock a folder or tracker.
  If a drive is unavailable, reconnect the original location and retry.
- The first-run screen now explains that new folders start without a password.
  Choose **Folder password** before adding private content.
- Quick Log no longer creates a new unprotected tracker when an existing
  tracker cannot be read. Open the Tracker list to check storage before retrying.
- If the last session cannot be saved, Daybook hides private tracker details
  and offers **Retry** or **Exit anyway**. Retry after restoring access to
  avoid reopening a different item from the previous session.
- Creating a folder now reports storage errors and distinguishes an opening
  failure after the folder was saved. Refresh the list to open that folder.
- Damaged manual orders no longer determine which item reopens. You can
  still browse and open items explicitly.
- Backup and relocation checks now account for settings changed by another
  running copy. Verify the selected backup drive before registering an
  existing mirror. Older backups retain their original protection.

## [0.1.0] — first release

A desktop suite for Linux, built with C# and Avalonia. Three modes share one
window: **Notes**, **Tracker** and **Alarms**.

**Download** `daybook-0.1.0-linux-x64.tar.gz`, unpack it, and run `./Daybook`.
It is self-contained — no .NET install needed. x86-64 Linux only.

### Notes
- Folders → tabs → documents, plain text with word wrap, find/replace, and
  export to `.txt` / `.md`.
- Optional password protection at three levels — folder, tab, document —
  using Argon2id and AES-256-GCM. Protected items re-lock when idle.
- A password generator (8–64 characters, per-class toggles).

### Tracker
- One-click logging with optional amounts and units, several trackers, each
  with its own optional password.
- Statistics, hour and weekday distributions, a month grid, and a
  "by midnight" projection.
- Logging from the tray menu without opening the window.

### Alarms
- One-off, daily, weekly, every-few-weeks, monthly and interval alarms, with
  snooze, end dates, and sound, notification and banner delivery.

### Everywhere
- Themes and per-screen backgrounds, drag-to-reorder lists, session restore.
- Automatic backups of previous versions, with an optional second copy on
  another drive.
- Storage that can be moved, or made portable beside the executable.

### Known limits
- The vault encryption has **not had an independent security audit**.
- Sound needs one of `paplay`, `pw-play`, `aplay` or `ffplay`; notifications
  need `notify-send`.
