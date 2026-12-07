namespace Leaflet.App.Files;

/// <summary>A folder or archive shown in the tree or the thumbnail list, which can be renamed in place.</summary>
public interface IFileItem
{
    string Path { get; }

    string Name { get; }

    /// <summary>A folder (not an archive), which files can be dropped in.</summary>
    bool IsFolderItem { get; }

    /// <summary>The name is being edited in place (F2).</summary>
    bool IsRenaming { get; set; }

    /// <summary>Files dragged over the item would go into it.</summary>
    bool IsDropTarget { get; set; }

    /// <summary>Cut to the clipboard and not pasted yet: shown faded.</summary>
    bool IsCut { get; set; }
}
