using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using GlassScreenMac.Models;
using GlassScreenMac.Services;

namespace GlassScreenMac.Views;

public partial class BrowserHistoryView : UserControl
{
    private sealed record HistoryDay(DateTime Date, string Heading)
    {
        public ObservableCollection<HistoryRow> Rows { get; } = new();
    }

    private sealed class HistoryRow(BrowserVisit visit, string time, bool isSelected) : INotifyPropertyChanged
    {
        private bool _isSelected = isSelected;

        public BrowserVisit Visit { get; } = visit;
        public string Time { get; } = time;
        public string Domain { get; } = Uri.TryCreate(visit.Url, UriKind.Absolute, out var uri)
            ? uri.IdnHost : string.Empty;
        public string SiteInitial => Domain.Length > 0 ? Domain[..1].ToUpperInvariant() : "•";

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                    return;

                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<HistoryDay> _days = new();
    private readonly HashSet<long> _selectedVisits = new();
    private BrowserVisit? _lastVisit;
    private int _loadedCount;
    private bool _deleting;
    private BrowserHistoryStore? _store;
    private int _queryVersion;
    private bool _loading;

    internal event Action<string>? OpenRequested;

    public BrowserHistoryView()
    {
        InitializeComponent();
        VisitsList.ItemsSource = _days;
    }

    internal void Initialize(BrowserHistoryStore store) => _store = store;

    internal void Activate()
    {
        SearchBox.Focus();

        _ = LoadAsync(append: false);
    }

    internal void Deactivate()
    {
        _queryVersion++;
        ClearSelection();
    }

    internal void VisitsChanged()
    {
        if (IsVisible && !_deleting && _selectedVisits.Count == 0 &&
            _loadedCount <= BrowserHistoryStore.PageSize)
        {
            _ = LoadAsync(append: false);
        }
    }

    private async void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_store == null)
            return;

        ClearSelection();
        VisitsScroll.Offset = default;
        int version = ++_queryVersion;
        LoadMoreButton.IsEnabled = false;
        await Task.Delay(150);
        if (version == _queryVersion)
            await LoadAsync(append: false);
    }

    private async void OnLoadMoreClicked(object? sender, RoutedEventArgs e)
    {
        if (!_loading)
            await LoadAsync(append: true);
    }

    private async Task LoadAsync(bool append)
    {
        if (_store == null || !IsVisible)
            return;

        int version = ++_queryVersion;
        _loading = true;
        LoadMoreButton.IsEnabled = false;
        string search = SearchBox.Text?.Trim() ?? "";
        var before = append ? _lastVisit : null;

        try
        {
            var visits = await _store.SearchAsync(search, before);
            if (version != _queryVersion)
                return;

            if (!append)
            {
                _days.Clear();
                _lastVisit = null;
                _loadedCount = 0;
            }

            var day = _days.LastOrDefault();
            int count = Math.Min(visits.Count, BrowserHistoryStore.PageSize);
            for (int i = 0; i < count; i++)
            {
                var visit = visits[i];
                var local = visit.VisitedAt.ToLocalTime();
                if (day == null || day.Date != local.Date)
                {
                    day = new HistoryDay(local.Date, local.ToString("D"));
                    _days.Add(day);
                }

                day.Rows.Add(new HistoryRow(visit, local.ToString("t"), _selectedVisits.Contains(visit.Id)));
                _lastVisit = visit;
            }

            _loadedCount += count;
            LoadMoreButton.IsVisible = visits.Count > count;
            SetStatus(_loadedCount == 0 ? (search.Length == 0 ? "No browsing history yet." : "No matching visits.") : null);
        }
        catch (Exception)
        {
            if (version == _queryVersion)
                SetStatus("Browsing history could not be loaded.");
        }
        finally
        {
            if (version == _queryVersion)
            {
                _loading = false;
                LoadMoreButton.IsEnabled = true;
            }
        }
    }

    private void OnOpenClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: HistoryRow row })
            OpenRequested?.Invoke(row.Visit.Url);
    }

    private void OnHistorySizeChanged(object? sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Width < 900;
        DockPanel.SetDock(Sidebar, compact ? Dock.Top : Dock.Left);
        Sidebar.Width = compact ? double.NaN : 216;
        Sidebar.Padding = compact ? new Thickness(16, 10) : new Thickness(16, 24);
        Sidebar.BorderThickness = compact ? new Thickness(0, 0, 0, 1) : new Thickness(0, 0, 1, 0);
        SidebarLayout.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        SidebarActions.Orientation = compact ? Orientation.Horizontal : Orientation.Vertical;
        HistoryContent.Margin = compact ? new Thickness(18, 14) : new Thickness(32, 26);
    }

    private void OnBrowsingHistoryClicked(object? sender, RoutedEventArgs e)
    {
        VisitsScroll.Offset = default;
        Activate();
    }

    private void OnSelectionClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: HistoryRow row } checkBox)
            return;

        row.IsSelected = checkBox.IsChecked == true;
        if (row.IsSelected)
            _selectedVisits.Add(row.Visit.Id);
        else
            _selectedVisits.Remove(row.Visit.Id);

        UpdateSelectionBar();
    }

    private void OnDeselectClicked(object? sender, RoutedEventArgs e) => ClearSelection();

    private void ClearSelection()
    {
        _selectedVisits.Clear();
        foreach (var day in _days)
        {
            foreach (var row in day.Rows)
                row.IsSelected = false;
        }
        UpdateSelectionBar();
    }

    private void UpdateSelectionBar()
    {
        SelectionBar.IsVisible = _selectedVisits.Count > 0;
        SelectionText.Text = $"{_selectedVisits.Count} selected";
        DeleteSelectedButton.IsEnabled = !_deleting;
    }

    private void OnVisitMenuClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: HistoryRow row } button)
            return;

        var delete = new MenuItem { Header = "Delete from history" };
        delete.Click += async (_, _) => await DeleteVisitsAsync([row.Visit.Id]);
        var menu = new MenuFlyout();
        menu.Items.Add(delete);
        menu.ShowAt(button);
    }

    private async void OnDeleteSelectedClicked(object? sender, RoutedEventArgs e) =>
        await DeleteVisitsAsync(_selectedVisits.ToArray());

    private async Task DeleteVisitsAsync(long[] ids)
    {
        if (_store == null || _deleting || ids.Length == 0)
            return;

        _deleting = true;
        UpdateSelectionBar();
        try
        {
            await _store.DeleteAsync(ids);
            _selectedVisits.ExceptWith(ids);
            await LoadAsync(append: false);
        }
        catch (Exception)
        {
            SetStatus(ids.Length == 1 ? "This visit could not be deleted." : "The selected visits could not be deleted.");
        }
        finally
        {
            _deleting = false;
            UpdateSelectionBar();
        }
    }

    private async void OnClearClicked(object? sender, RoutedEventArgs e)
    {
        if (_store == null || TopLevel.GetTopLevel(this) is not Window owner)
            return;

        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var clear = new Button { Content = "Clear History" };
        var dialog = new Window
        {
            Title = "Clear Browsing History",
            Width = 400,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 16,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Delete all recorded visits from GlassScreen?",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, clear }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        clear.Click += (_, _) => dialog.Close(true);
        if (!await dialog.ShowDialog<bool>(owner))
            return;

        try
        {
            await _store.ClearAsync();
            ClearSelection();
            await LoadAsync(append: false);
        }
        catch (Exception)
        {
            SetStatus("Browsing history could not be cleared.");
        }
    }

    private void SetStatus(string? message)
    {
        StatusText.Text = message;
        StatusText.IsVisible = message != null;
    }
}
