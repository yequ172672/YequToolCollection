using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace YequToolCollection.Features.StartMenu.Applications;

public sealed class AppEntry : INotifyPropertyChanged, IApplicationListItem
{
    private bool _isExpanded;

    public required string Name { get; init; }
    public required string LaunchTarget { get; init; }
    public required string SortLetter { get; init; }
    public string SortName => Name;
    public required string Initial { get; init; }
    public required DateTime AddedAt { get; init; }

    public string PackageInstallPath { get; init; } = string.Empty;
    public string AppUserModelId { get; init; } = string.Empty;
    public string CatalogIdentity { get; init; } = string.Empty;
    public bool IsCustom { get; init; }
    public ObservableCollection<AppEntry> Children { get; init; } = [];

    public bool IsFolder => Children.Count > 0;

    public bool CanOpenFileLocation
    {
        get
        {
            var extension = Path.GetExtension(LaunchTarget);
            return !IsFolder
                   && ((IsCustom && File.Exists(LaunchTarget))
                       || extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                       || extension.Equals(".url", StringComparison.OrdinalIgnoreCase)
                       || extension.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
            {
                return;
            }

            _isExpanded = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(FolderChevron));
        }
    }

    public string FolderChevron => IsExpanded ? "\uE70E" : "\uE76C";

    public event PropertyChangedEventHandler? PropertyChanged;

    public static AppEntry Application(string name, string launchTarget, DateTime addedAt,
        string packageInstallPath = "", string appUserModelId = "", bool isCustom = false,
        string catalogIdentity = "")
    {
        var (initial, sortLetter) = GetIndex(name);
        return new AppEntry
        {
            Name = name,
            LaunchTarget = launchTarget,
            SortLetter = sortLetter,
            Initial = initial,
            AddedAt = addedAt,
            PackageInstallPath = packageInstallPath,
            AppUserModelId = appUserModelId,
            CatalogIdentity = catalogIdentity,
            IsCustom = isCustom,
        };
    }

    public static AppEntry Folder(string name, IEnumerable<AppEntry> children)
    {
        var (initial, sortLetter) = GetIndex(name);
        return new AppEntry
        {
            Name = name,
            LaunchTarget = string.Empty,
            SortLetter = sortLetter,
            Initial = initial,
            AddedAt = DateTime.MinValue,
            Children = new ObservableCollection<AppEntry>(children),
        };
    }

    public static IEnumerable<AppEntry> FlattenApplications(IEnumerable<AppEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!entry.IsFolder)
            {
                yield return entry;
                continue;
            }

            foreach (var child in FlattenApplications(entry.Children))
            {
                yield return child;
            }
        }
    }

    internal static IReadOnlyList<AppEntry> VisibleCatalog(IEnumerable<AppEntry> entries, IReadOnlySet<string> hidden)
    {
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Filter(entries);

        AppEntry[] Filter(IEnumerable<AppEntry> level)
        {
            var visible = new List<AppEntry>();
            foreach (var entry in level)
            {
                if (entry.IsFolder)
                {
                    var children = Filter(entry.Children);
                    if (children.Length > 0) visible.Add(Folder(entry.Name, children));
                    continue;
                }
                var identity = string.IsNullOrEmpty(entry.CatalogIdentity)
                    ? LaunchTargetIdentity.GetKey(entry.LaunchTarget) : entry.CatalogIdentity;
                if (!hidden.Contains(identity) && shown.Add(identity)) visible.Add(entry);
            }
            return visible.ToArray();
        }
    }

    private static (string Initial, string SortLetter) GetIndex(string name)
    {
        var first = name.Trim().FirstOrDefault();
        var initial = first == default ? "?" : char.ToUpper(first).ToString();
        var sortLetter = Win10AppGrouping.GetGroupKey(name);
        return (initial, sortLetter);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
