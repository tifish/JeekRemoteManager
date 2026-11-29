using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using JeekRemoteManager.Models;

namespace JeekRemoteManager.ViewModels;

/// <summary>
/// A node in the connection tree: either a folder or a single connection.
/// <see cref="FullPath"/> is the file-system path it maps to.
/// </summary>
public partial class TreeNodeViewModel : ViewModelBase
{
    private const double IndentPixelsPerLevel = 16;

    public TreeNodeViewModel(string fullPath, bool isFolder, Connection? connection = null)
    {
        FullPath = fullPath;
        IsFolder = isFolder;
        Connection = connection;
        _name = System.IO.Path.GetFileNameWithoutExtension(fullPath);
        if (isFolder)
            _name = System.IO.Path.GetFileName(fullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
        _editName = _name;
        _shortName = connection?.ShortName ?? "";
        Children.CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowExpander));
    }

    public bool IsFolder { get; }

    public bool IsConnection => !IsFolder;

    /// <summary>Nesting level in the connection tree (0 for top-level nodes).</summary>
    public int Depth { get; set; }

    /// <summary>Left indentation for the flattened virtualized tree row.</summary>
    public Thickness IndentMargin => new(Depth * IndentPixelsPerLevel, 0, 0, 0);

    /// <summary>True when this row should display an expand/collapse chevron.</summary>
    public bool ShowExpander => IsFolder && Children.Count > 0;

    /// <summary>
    /// True for the synthetic "Recent" group and the connection nodes it contains.
    /// Recent connection nodes are shortcuts: selecting one redirects to the real
    /// tree node; structural operations are gated off on the group itself.
    /// </summary>
    public bool IsRecent { get; init; }

    /// <summary>Parent folder node, or null for top-level nodes. Set while building the tree.</summary>
    public TreeNodeViewModel? Parent { get; set; }

    /// <summary>The loaded connection for connection nodes; null for folders.</summary>
    public Connection? Connection { get; }

    /// <summary>Absolute path to the folder or connection file this node represents.</summary>
    [ObservableProperty]
    private string _fullPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _name;

    /// <summary>Mirrors <see cref="Models.Connection.ShortName"/>; refreshed when the connection is saved.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _shortName;

    /// <summary>Text shown in the tree: the name, prefixed with the short name when set.</summary>
    public string DisplayName => Models.Connection.FormatDisplayName(ShortName, Name);

    [ObservableProperty]
    private string _editName = string.Empty;

    [ObservableProperty]
    private bool _isNameEditing;

    [ObservableProperty]
    private bool _isExpanded = true;

    /// <summary>True while this node is the source of a pending "cut" operation.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NodeOpacity))]
    private bool _isCut;

    /// <summary>Dimmed while cut, to signal the pending move.</summary>
    public double NodeOpacity => IsCut ? 0.5 : 1.0;

    /// <summary>True while this node is the highlighted drop target of a tree drag.</summary>
    [ObservableProperty]
    private bool _isDragOver;

    public ObservableCollection<TreeNodeViewModel> Children { get; } = new();

    public bool IsSshConnection => Connection?.Type == ConnectionType.Ssh;

    /// <summary>Notifies bindings when the underlying connection's type changed in place.</summary>
    public void NotifyConnectionTypeChanged()
    {
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(IsSshConnection));
    }

    /// <summary>Icon glyph shown in the tree for this node.</summary>
    public string Glyph => IsRecent && IsFolder
        ? "\U0001F551"                                   // clock face (recent group)
        : IsFolder
            ? "\U0001F4C1"                               // folder
            : (Connection?.Type ?? ConnectionType.Ssh).ToGlyph();
}
