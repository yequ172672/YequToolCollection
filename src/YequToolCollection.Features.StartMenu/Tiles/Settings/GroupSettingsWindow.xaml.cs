using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Icons;
using YequToolCollection.Features.StartMenu.Tiles.Layout;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Tiles.Settings;

public sealed class GroupTileOption : INotifyPropertyChanged
{
    private bool _isSelected;
    private ImageSource? _icon;
    private AppEntry? _app;

    public required string Key { get; init; }
    public required string Name { get; init; }

    public required ImageSource? Icon
    {
        get => _app?.Icon ?? _icon ?? GenericAppIcon.Image;
        init => _icon = value;
    }

    public TileItem? ExistingTile { get; init; }
    public bool CanRemove => ExistingTile?.IsTileFolder != true;

    public AppEntry? App
    {
        get => _app;
        init
        {
            _app = value;
            if (_app is not null)
            {
                _app.PropertyChanged += App_PropertyChanged;
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Detach()
    {
        if (_app is not null)
        {
            _app.PropertyChanged -= App_PropertyChanged;
        }
    }

    private void App_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppEntry.Icon))
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        }
    }
}

public partial class GroupSettingsWindow : YequToolCollection.UI.ShellWindow, INotifyPropertyChanged
{
    private readonly ObservableCollection<GroupTileOption> _options;
    private readonly RangeObservableCollection<GroupTileOption> _availableOptions = [];
    private readonly ObservableCollection<GroupTileOption> _includedOptions = [];
    private readonly bool _isFolderContents;
    private bool _isReady;
    private TileGroup _previewGroup = new();
    private string _validationMessage = string.Empty;

    public GroupSettingsWindow(
        Window owner,
        TileGroup group,
        IReadOnlyList<AppEntry> apps,
        IReadOnlySet<string>? excludedTargets = null)
        : this(owner, group, apps, isFolderContents: false, excludedTargets)
    {
    }

    public GroupSettingsWindow(
        Window owner,
        TileItem folder,
        IReadOnlyList<AppEntry> apps,
        IReadOnlySet<string>? excludedTargets = null)
        : this(owner, CreateFolderContentsGroup(folder, StartMenuPresentation.Text(owner, "Folder")), apps, isFolderContents: true, excludedTargets)
    {
    }

    private GroupSettingsWindow(
        Window owner,
        TileGroup group,
        IReadOnlyList<AppEntry> apps,
        bool isFolderContents,
        IReadOnlySet<string>? excludedTargets)
    {
        _options = CreateOptions(group, apps, excludedTargets);
        _isFolderContents = isFolderContents;
        foreach (var option in _options.Where(option => option.IsSelected))
        {
            _includedOptions.Add(option);
        }

        InitializeComponent();
        StartMenuPresentation.AttachToOwner(this, owner);
        StartMenuPresentation.TrackEditors(this, NameBox, SearchBox);
        DataContext = this;
        NameBox.Text = group.Name;
        WidthBox.SelectedValue = group.WidthUnits.ToString();
        HeightBox.SelectedValue = group.HeightUnits.ToString();
        if (isFolderContents)
        {
            Title = StartMenuPresentation.Text(this, "FolderContents2");
            DialogTitleText.Text = StartMenuPresentation.Text(this, "FolderContents2");
            GroupPropertiesPane.Visibility = Visibility.Collapsed;
            GroupPropertiesColumn.Width = new GridLength(0);
            PropertiesGapColumn.Width = new GridLength(0);
        }

        _isReady = true;
        RefreshAvailableOptions();
        RefreshPreview();
        UpdateSelectionButtons();
    }

    public IReadOnlyList<GroupTileOption> AvailableOptions => _availableOptions;
    public ObservableCollection<GroupTileOption> IncludedOptions => _includedOptions;

    public TileGroup PreviewGroup
    {
        get => _previewGroup;
        private set
        {
            _previewGroup = value;
            OnPropertyChanged();
        }
    }

    public string ValidationMessage
    {
        get => _validationMessage;
        private set
        {
            if (_validationMessage == value)
            {
                return;
            }

            _validationMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasValidationMessage));
        }
    }

    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);
    public string GroupName => NameBox.Text.Trim();
    public int WidthUnits => ParseSelectedUnits(WidthBox, TileWorkspaceMetrics.LegacyGroupWidthUnits);
    public int HeightUnits => ParseSelectedUnits(HeightBox, 0);
    public IReadOnlyList<GroupTileOption> SelectedOptions => [.. _includedOptions];
    public string SelectedCountText => string.Format(StartMenuPresentation.Text(this, "Value0Items"), _includedOptions.Count);
    public string AvailableCountText => string.Format(StartMenuPresentation.Text(this, "Value0Items"), _availableOptions.Count);

    public event PropertyChangedEventHandler? PropertyChanged;

    internal static TileGroup CreateFolderContentsGroup(TileItem folder, string folderName) => new()
    {
        Name = string.IsNullOrWhiteSpace(folder.Name) ? folderName : folder.Name,
        WidthUnits = Win10TileMetrics.GroupColumns,
        HeightUnits = 0,
        Tiles = [.. folder.FolderTiles.Where(tile => !tile.IsTileFolder)],
    };

    internal static ObservableCollection<GroupTileOption> CreateOptions(
        TileGroup group,
        IReadOnlyList<AppEntry> apps,
        IReadOnlySet<string>? excludedTargets = null)
    {
        var options = new List<GroupTileOption>();
        var existingTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tile in group.Tiles.OrderBy(tile => tile.Row).ThenBy(tile => tile.Column))
        {
            var key = TileKey(tile.LaunchTarget, tile.Id);
            if (!string.IsNullOrWhiteSpace(tile.LaunchTarget))
            {
                existingTargets.Add(LaunchTargetIdentity.GetKey(tile.LaunchTarget));
            }

            options.Add(new GroupTileOption
            {
                Key = key,
                Name = tile.Name,
                Icon = ResolveOptionIcon(tile.Icon, tile.LaunchTarget, tile.UsesFullTileLogo),
                ExistingTile = tile,
                IsSelected = true,
            });
        }

        foreach (var app in AppEntry.FlattenApplications(apps)
                     .Where(app => !string.IsNullOrWhiteSpace(app.LaunchTarget))
                     .GroupBy(app => LaunchTargetIdentity.GetKey(app.LaunchTarget), StringComparer.OrdinalIgnoreCase)
                     .Select(grouping => grouping.First())
                     .Where(app => !existingTargets.Contains(LaunchTargetIdentity.GetKey(app.LaunchTarget)))
                     .Where(app => excludedTargets is null
                                   || !excludedTargets.Contains(LaunchTargetIdentity.GetKey(app.LaunchTarget)))
                     .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            options.Add(new GroupTileOption
            {
                Key = TileKey(app.LaunchTarget, app.Name),
                Name = app.Name,
                Icon = app.Icon,
                App = app,
            });
        }

        return new ObservableCollection<GroupTileOption>(options);
    }

    private static ImageSource ResolveOptionIcon(ImageSource? currentIcon, string launchTarget, bool usesFullTileLogo)
    {
        if (!usesFullTileLogo && currentIcon is not null)
        {
            return currentIcon;
        }

        return ShellIconLoader.Load(launchTarget) ?? currentIcon ?? GenericAppIcon.Image;
    }

    private static string TileKey(string launchTarget, string fallback) =>
        string.IsNullOrWhiteSpace(launchTarget) ? fallback : launchTarget;

    private void RefreshAvailableOptions()
    {
        var query = SearchBox?.Text.Trim();
        var filtered = _options
            .Where(option => !option.IsSelected)
            .Where(option => string.IsNullOrWhiteSpace(query)
                             || option.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(option => option.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        _availableOptions.Clear();
        _availableOptions.AddRange(filtered);
        OnPropertyChanged(nameof(AvailableCountText));
    }

    private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        RefreshAvailableOptions();
        UpdateSelectionButtons();
    }

    private void AddSelection_Click(object sender, RoutedEventArgs e)
    {
        var selected = AvailableList.SelectedItems.OfType<GroupTileOption>().ToArray();
        foreach (var option in selected)
        {
            option.IsSelected = true;
            _includedOptions.Add(option);
        }

        AvailableList.SelectedItems.Clear();
        CompleteContentChange();
    }

    private void RemoveSelection_Click(object sender, RoutedEventArgs e)
    {
        var selected = IncludedList.SelectedItems.OfType<GroupTileOption>()
            .Where(option => option.CanRemove)
            .ToArray();
        foreach (var option in selected)
        {
            option.IsSelected = false;
            _includedOptions.Remove(option);
        }

        IncludedList.SelectedItems.Clear();
        CompleteContentChange();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        var removable = _includedOptions.Where(option => option.CanRemove).ToArray();
        foreach (var option in removable)
        {
            option.IsSelected = false;
            _includedOptions.Remove(option);
        }

        CompleteContentChange();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        if (IncludedList.SelectedItems.Count != 1 || IncludedList.SelectedItem is not GroupTileOption option)
        {
            return;
        }

        var index = _includedOptions.IndexOf(option);
        if (index <= 0)
        {
            return;
        }

        _includedOptions.Move(index, index - 1);
        IncludedList.SelectedItem = option;
        IncludedList.ScrollIntoView(option);
        CompleteContentChange(refreshAvailable: false);
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        if (IncludedList.SelectedItems.Count != 1 || IncludedList.SelectedItem is not GroupTileOption option)
        {
            return;
        }

        var index = _includedOptions.IndexOf(option);
        if (index < 0 || index >= _includedOptions.Count - 1)
        {
            return;
        }

        _includedOptions.Move(index, index + 1);
        IncludedList.SelectedItem = option;
        IncludedList.ScrollIntoView(option);
        CompleteContentChange(refreshAvailable: false);
    }

    private void ContentSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionButtons();
    }

    private void CompleteContentChange(bool refreshAvailable = true)
    {
        if (refreshAvailable)
        {
            RefreshAvailableOptions();
        }

        OnPropertyChanged(nameof(SelectedCountText));
        RefreshPreview();
        UpdateSelectionButtons();
    }

    private void UpdateSelectionButtons()
    {
        if (!_isReady)
        {
            return;
        }

        AddButton.IsEnabled = AvailableList.SelectedItems.Count > 0;
        var selectedOptions = IncludedList.SelectedItems.OfType<GroupTileOption>().ToArray();
        RemoveButton.IsEnabled = selectedOptions.Any(option => option.CanRemove);
        RemoveButton.ToolTip = selectedOptions.Length > 0 && selectedOptions.All(option => !option.CanRemove)
            ? StartMenuPresentation.Text(this, "UseTheFolderTileSMenuToUnpinOrDissolveIt")
            : StartMenuPresentation.Text(this, "RemoveFromCurrentContents");
        var selected = IncludedList.SelectedItems.Count == 1
            ? IncludedList.SelectedItem as GroupTileOption
            : null;
        var selectedIndex = selected is null ? -1 : _includedOptions.IndexOf(selected);
        MoveUpButton.IsEnabled = selectedIndex > 0;
        MoveDownButton.IsEnabled = selectedIndex >= 0 && selectedIndex < _includedOptions.Count - 1;
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        RefreshPreview();
    }

    private void NameBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (!_isReady)
        {
            return;
        }

        var preview = new TileGroup
        {
            Name = string.IsNullOrWhiteSpace(GroupName) ? StartMenuPresentation.Text(this, "NameGroup") : GroupName,
            WidthUnits = WidthUnits,
            HeightUnits = HeightUnits,
            Tiles = [.. SelectedOptions.Select(option => CloneForPreview(option))],
        };
        // A size change is a layout migration, not merely a new clipping boundary.
        // Reflow the preview from its visual item order so it shows the exact placement
        // that will be applied to the real group when the user saves.
        var fits = Win10GroupLayout.Reflow(preview);
        PreviewGroup = preview;
        ValidationMessage = fits
            ? string.Empty
            : string.Format(StartMenuPresentation.Text(this, "TheSelectedTilesDoNotFitInA01GroupIncreaseItsSizeOrRemoveTiles"), WidthUnits, HeightUnits);
        SaveButton.IsEnabled = fits;
        if (!_isFolderContents)
        {
            PreviewSizeText.Text = HeightUnits == 0
                ? string.Format(StartMenuPresentation.Text(this, "Value0Auto10DIPWide"), WidthUnits, preview.PixelWidth)
                : $"{WidthUnits}×{HeightUnits} · {preview.PixelWidth:0} × {preview.PixelHeight:0} DIP";
        }
    }

    private static TileItem CloneForPreview(GroupTileOption option)
    {
        if (option.ExistingTile is { } tile)
        {
            return CloneTile(tile);
        }

        var app = option.App!;
        return new TileItem
        {
            Name = app.Name,
            LaunchTarget = app.LaunchTarget,
            TargetType = TileTargetType.Application,
            Size = TileSize.Medium,
            Icon = option.Icon,
        };
    }

    private static TileItem CloneTile(TileItem tile)
    {
        return new TileItem
        {
            Name = tile.Name,
            Subtitle = tile.Subtitle,
            LaunchTarget = tile.LaunchTarget,
            TargetType = tile.TargetType,
            Arguments = tile.Arguments,
            WorkingDirectory = tile.WorkingDirectory,
            IconPath = tile.IconPath,
            IconSourceKind = tile.IconSourceKind,
            IconSourceValue = tile.IconSourceValue,
            RunAsAdministrator = tile.RunAsAdministrator,
            IsTileFolder = tile.IsTileFolder,
            FolderTiles = [.. tile.FolderTiles.Select(CloneTile)],
            BackgroundColor = tile.BackgroundColor,
            ForegroundColor = tile.ForegroundColor,
            BackgroundImagePath = tile.BackgroundImagePath,
            BackgroundImageScale = tile.BackgroundImageScale,
            ShowTitle = tile.ShowTitle,
            IconSize = tile.IconSize,
            IconPosition = tile.IconPosition,
            Size = tile.Size,
            Icon = tile.Icon,
            BackgroundImage = tile.BackgroundImage,
            UsesFullTileLogo = tile.UsesFullTileLogo,
        };
    }

    private static int ParseSelectedUnits(System.Windows.Controls.ComboBox comboBox, int fallback) =>
        int.TryParse(comboBox.SelectedValue as string, out var value) ? value : fallback;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        RefreshPreview();
        if (!SaveButton.IsEnabled)
        {
            return;
        }

        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void WindowHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            DialogSurface.Opacity = 1;
            DialogSurface.RenderTransform = Transform.Identity;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(180);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        DialogSurface.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration)
        {
            EasingFunction = easing,
        });
        if (DialogSurface.RenderTransform is not TransformGroup { Children.Count: >= 2 } transforms ||
            transforms.Children[0] is not ScaleTransform scale ||
            transforms.Children[1] is not TranslateTransform translate)
        {
            return;
        }

        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.985, 1, duration)
        {
            EasingFunction = easing,
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.985, 1, duration)
        {
            EasingFunction = easing,
        });
        translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, duration)
        {
            EasingFunction = easing,
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var option in _options)
        {
            option.Detach();
        }

        base.OnClosed(e);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}