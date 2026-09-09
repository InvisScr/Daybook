using System.Collections.Generic;

namespace Daybook.Models;

/// <summary>
/// The order the user has dragged their folders and trackers into, as file
/// names. Stored in <c>order.json</c> beside the vaults — see
/// <see cref="Services.ListOrderStore"/>.
///
/// File names rather than titles, and rather than full paths: a title can be
/// changed without the file moving, and a full path breaks the moment the
/// storage location is relocated, which is a supported operation. The names are
/// the same ones a directory listing already shows, so recording them here
/// discloses nothing that was not already on the disk in the clear.
///
/// Two lists rather than one merged one. Folders and trackers share a directory
/// but are listed on separate screens, and keeping them apart means neither
/// screen's save can disturb the other's order.
/// </summary>
public sealed class ListOrder
{
    public int Version { get; set; } = CurrentVersion;

    public const int CurrentVersion = 1;

    /// <summary><c>.swv</c> file names, in the order the startup screen shows them.</summary>
    public List<string> Folders { get; set; } = new();

    /// <summary><c>.swt</c> file names, in the order the tracker list shows them.</summary>
    public List<string> Trackers { get; set; } = new();
}
