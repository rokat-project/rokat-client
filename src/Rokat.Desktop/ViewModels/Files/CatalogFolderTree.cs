using System.Collections.ObjectModel;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Builds paths and move destinations from the last complete server folder snapshot.</summary>
internal sealed class CatalogFolderTree
{
    private readonly Dictionary<Guid, FileFolderDto> _folders = [];
    public ObservableCollection<CatalogDestination> Destinations { get; } = [];
    public BatchObservableCollection<CatalogBreadcrumb> Breadcrumbs { get; } = [];

    public Guid? ParentOf(Guid? id) => id is { } key ? _folders.GetValueOrDefault(key)?.ParentFolderId : null;

    public bool IsWithin(Guid candidate, Guid folder) => ParentChain(candidate).Any(item => item.FolderId == folder);
    public bool HasChildren(Guid folder) => _folders.Values.Any(item => item.ParentFolderId == folder);

    public TextValue Location(Guid? id) => id is null
        ? TextValue.Resource("UiCatalogRoot")
        : _folders.TryGetValue(id.Value, out var folder)
            ? folder.Name
            : TextValue.Resource("UiCatalogUnknownFolder");

    public void Clear()
    {
        _folders.Clear();
        Destinations.Clear();
    }

    public void Replace(IReadOnlyList<FileFolderDto> all, IEnumerable<FileFolderDto> visible, Guid? current)
    {
        Clear();
        foreach (var item in all) _folders[item.FolderId] = item;
        foreach (var item in visible) _folders[item.FolderId] = item;
        Destinations.Add(new CatalogDestination(null, TextValue.Resource("UiCatalogRoot")));
        foreach (var destination in all.Select(item => (item.FolderId, Path: FolderPath(item.FolderId)))
                     .OrderBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase))
            Destinations.Add(new CatalogDestination(destination.FolderId, destination.Path));
        ShowPath(current);
    }

    private Stack<FileFolderDto> ParentChain(Guid? folderId)
    {
        var chain = new Stack<FileFolderDto>();
        var visited = new HashSet<Guid>();
        while (folderId is { } id && visited.Add(id) && _folders.TryGetValue(id, out var folder))
        {
            chain.Push(folder);
            folderId = folder.ParentFolderId;
        }

        return chain;
    }

    private string FolderPath(Guid id)
    {
        return string.Join(" / ", ParentChain(id).Select(folder => folder.Name));
    }

    public void ShowPath(Guid? current)
    {
        List<CatalogBreadcrumb> path =
        [
            new(null, TextValue.Resource("UiFiles"), current is null),
            .. ParentChain(current).Select(folder =>
                new CatalogBreadcrumb(folder.FolderId, folder.Name, folder.FolderId == current))
        ];
        if (current is { } id && path[^1].Id != id)
            path.Add(new CatalogBreadcrumb(id, Location(current), true));
        if (!Breadcrumbs.SequenceEqual(path)) Breadcrumbs.ReplaceWith(path);
    }
}
