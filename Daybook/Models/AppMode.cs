namespace Daybook.Models;

/// <summary>
/// The application's top-level modes.
///
/// Daybook began as a text editor and is growing into a small suite of tools
/// that share one window, one theme, and one encrypted store. A mode is a whole
/// side of the application rather than a screen within one — the switcher moves
/// between them, and everything the previous mode had open is saved and closed
/// on the way out.
/// </summary>
public enum AppMode
{
    /// <summary>Folders, documents, and the password vault.</summary>
    Notes,

    /// <summary>The log tracker.</summary>
    Tracker,

    /// <summary>
    /// Alarms and reminders. Appended rather than inserted: the current mode is
    /// persisted as a number, so reordering these would reopen the wrong side of
    /// the application for everyone who already has a settings file.
    /// </summary>
    Alarms,
}
