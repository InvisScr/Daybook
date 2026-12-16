# Changelog

Each release's section below becomes its notes on GitHub.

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
