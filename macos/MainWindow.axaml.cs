
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using GlassScreenMac.Services;
using GlassScreenMac.Views;

namespace GlassScreenMac;

public partial class MainWindow : Window
{
    private enum YouTubeResultsMode
    {
        Videos,
        Channels,
        ChannelVideos
    }

    private enum PageKind
    {
        Welcome,
        Website,
        YouTubeResults
    }

    // One snapshot of a screen in the current tab.
    private sealed record HistoryEntry(
        PageKind Kind,
        string Title,
        string? Address = null,
        bool IsPlayer = false,
        string SearchQuery = "",
        YouTubeResultsMode ResultsMode = YouTubeResultsMode.Videos,
        IReadOnlyList<YouTubeVideo>? Videos = null,
        IReadOnlyList<YouTubeChannel>? Channels = null,
        YouTubeChannel? SelectedChannel = null);

    private sealed class BrowserTab
    {
        public required Border TabControl { get; init; }
        public required TextBlock TitleText { get; init; }
        public required Image Icon { get; init; }
        public Bitmap? WebsiteIcon { get; set; }
        public Uri? FaviconPage { get; set; }
        public CancellationTokenSource? FaviconRequest { get; set; }
        public NativeWebView? WebView { get; init; }
        public BrowserHistoryRecorder? HistoryRecorder { get; init; }
#if DEBUG
        public MacMediaDiagnostics? MediaDiagnostics { get; set; }
#endif

        public string Title { get; set; } = "New Tab";
        public string? Address { get; set; }
        public bool HasNavigated { get; set; }

        public bool ShowingYouTubeResults { get; set; }
        public string SearchQuery { get; set; } = "";

        public YouTubeResultsMode ResultsMode { get; set; } =
            YouTubeResultsMode.Videos;

        public IReadOnlyList<YouTubeVideo> Videos { get; set; } =
            Array.Empty<YouTubeVideo>();

        public IReadOnlyList<YouTubeChannel> Channels { get; set; } =
            Array.Empty<YouTubeChannel>();

        public YouTubeChannel? SelectedChannel { get; set; }

        public bool LoadingResults { get; set; }
        public int SearchVersion { get; set; }

        // Each tab has its own Back / Forward history.
        public List<HistoryEntry> History { get; } = new();

        public int HistoryIndex { get; set; } = -1;
    }

    private static readonly HttpClient ThumbnailClient = new();

    private readonly WindowEffectsService _windowEffects;
    private readonly GlassScreenFullScreenService _fullScreenService;
    private readonly MacGlobalShortcutService _globalShortcuts;
    private readonly YouTubeSearchService? _youTubeSearchService;
    private readonly YouTubePlayerHost _youTubePlayerHost = new();
    private readonly Bitmap _glassScreenTabIcon = LoadTabIcon("glassscreen-logo.png");
    private readonly Bitmap _youTubeTabIcon = LoadTabIcon("youtube-tab.png");

    private readonly List<BrowserTab> _tabs = new();
    private readonly HashSet<BrowserTab> _playerTabs = new();

    private readonly BrowserHistoryStore _browserHistory = new();
    private BrowserTab? _historyTab;
    private BrowserTab? _activeTab;
    private string _displayedAddress = string.Empty;

    private bool _playerExpanded;
    private bool _windowFilled;

    private PixelPoint _previousPosition;
    private double _previousWidth;
    private double _previousHeight;

    internal WindowEffectsService WindowEffects => _windowEffects;
    internal bool IsPlayerExpanded => _playerExpanded;
    internal bool CanTogglePlayerExpansion => _playerExpanded ||
        (_activeTab is { HasNavigated: true, ShowingYouTubeResults: false } tab &&
            _playerTabs.Contains(tab));
    internal bool CanRestoreFilledSize => _windowFilled &&
        _previousWidth > 0 && double.IsFinite(_previousWidth) &&
        _previousHeight > 0 && double.IsFinite(_previousHeight) &&
        !IsFullscreenSizingActive;

    internal event EventHandler? PlayerControlsChanged;

    private bool IsFullscreenSizingActive =>
        _fullScreenService.IsFullScreen || WindowState == WindowState.FullScreen;

    public MainWindow()
    {
        InitializeComponent();
        HistoryPage.Initialize(_browserHistory);
        HistoryPage.OpenRequested += OpenHistoryVisit;

        _windowEffects = new WindowEffectsService(this);
        _fullScreenService = new GlassScreenFullScreenService(this);
        _globalShortcuts = new MacGlobalShortcutService();

        _youTubePlayerHost.Start();

        string? youtubeApiKey =
            Environment.GetEnvironmentVariable("YOUTUBE_API_KEY");

        // Use the bundled key when launched from Finder.
        if (string.IsNullOrWhiteSpace(youtubeApiKey))
        {
            string keyFile = Path.Combine(
                AppContext.BaseDirectory,
                "Config",
                "youtube-key.txt");

            if (File.Exists(keyFile))
            {
                youtubeApiKey = File.ReadAllText(keyFile).Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(youtubeApiKey))
        {
            _youTubeSearchService =
                new YouTubeSearchService(youtubeApiKey);
        }

        // Drag GlassScreen using its header.
        WindowDragHandle.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(WindowDragHandle)
                .Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(e);
                e.Handled = true;
            }
        };

        // Escape restores the browser controls.
        AddHandler(
            InputElement.KeyDownEvent,
            (_, e) =>
            {
                if (e.Key == Key.Y && e.KeyModifiers == KeyModifiers.Meta)
                {
                    e.Handled = true;
                    OpenHistory();
                }
                else if (e.Key == Key.Escape && _playerExpanded)
                {
                    SetPlayerExpanded(false);
                    e.Handled = true;
                }
            },
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble);

        Opened += (_, _) =>
        {
            _windowEffects.Reapply();

            _globalShortcuts.ClickThroughPressed +=
                ToggleClickThrough;

            _globalShortcuts.AlwaysOnTopPressed +=
                ToggleAlwaysOnTop;

            _globalShortcuts.FullScreenPressed +=
                ToggleFullScreen;

            _globalShortcuts.Start();

            CreateNewTab();
#if DEBUG
            if (Environment.GetEnvironmentVariable("GLASS_SCREEN_MEDIA_DIAGNOSTICS") == "1" &&
                Environment.GetEnvironmentVariable("GLASS_SCREEN_MEDIA_TEST") == "1")
            {
                Navigate("https://www.netflix.com/");
                OpenHistoryVisit("https://www.primevideo.com/");
                OpenHistoryVisit("https://www.disneyplus.com/");
            }
#endif
        };

        Closed += (_, _) =>
        {
            _windowEffects.ToggleStateChanged -= OnWindowEffectTogglesChanged;
            _globalShortcuts.Dispose();
            foreach (var tab in _tabs)
            {
                if (tab.WebView is { } webView)
                {
                    webView.NavigationCompleted -= OnWebViewNavigationCompleted;
                    webView.NavigationCompleted -= OnFaviconNavigationCompleted;
                    webView.NavigationStarted -= OnFaviconNavigationStarted;
                }

                SetTabIcon(tab, null);
                tab.HistoryRecorder?.Dispose();
#if DEBUG
                tab.MediaDiagnostics?.Dispose();
#endif
            }

            _glassScreenTabIcon.Dispose();
            _youTubeTabIcon.Dispose();
            HistoryPage.OpenRequested -= OpenHistoryVisit;
            HistoryPage.Deactivate();
            _browserHistory.Dispose();
            _youTubePlayerHost.Dispose();
        };

        PropertyChanged += (_, args) =>
        {
            if (args.Property == WindowStateProperty)
            {
                _windowEffects.Reapply();
                SyncPlayerControls();
            }
        };

        NewTabButton.Click += (_, _) => CreateNewTab();

        GoButton.Click += (_, _) =>
            Navigate(AddressBar.Text);

        YouTubeButton.Click += async (_, _) =>
            await SearchYouTubeAsync();

        CloseYouTubeResultsButton.Click += (_, _) =>
        {
            GoBack();
        };

        ExpandPlayerButton.Click += (_, _) =>
            TogglePlayerExpansion();

        FillScreenButton.Click += (_, _) =>
            ToggleFillScreen();

        BackButton.Click += (_, _) => GoBack();
        ForwardButton.Click += (_, _) => GoForward();
        ReloadButton.Click += (_, _) => Reload();

        AddressBar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                Navigate(AddressBar.Text);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && HasAddressBarEdit)
            {
                UpdateAddressBar(discardEdit: true);
                e.Handled = true;
            }
        };

        WelcomeSearchBar.AddHandler(
            InputElement.KeyDownEvent,
            (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    Navigate(WelcomeSearchBar.Text);
                }
            },
            RoutingStrategies.Tunnel);

        OpacitySlider.PropertyChanged += (_, args) =>
        {
            if (args.Property == Slider.ValueProperty)
            {
                UpdateOpacity();
            }
        };

        ClickThroughCheckBox.Click += (_, _) =>
        {
            _windowEffects.SetClickThrough(
                ClickThroughCheckBox.IsChecked == true);
        };

        AlwaysOnTopCheckBox.Click += (_, _) =>
        {
            _windowEffects.SetAlwaysOnTop(
                AlwaysOnTopCheckBox.IsChecked == true);
        };

        _windowEffects.ToggleStateChanged += OnWindowEffectTogglesChanged;
        SyncWindowEffectCheckboxes();
    }

    private void CreateNewTab()
    {
        var webView = new NativeWebView { IsVisible = false };
        var recorder = new BrowserHistoryRecorder(webView, _browserHistory,
            _youTubePlayerHost.BaseAddress, HistoryPage.VisitsChanged);
#if DEBUG
        var mediaDiagnostics = MacMediaDiagnostics.Attach(webView, () =>
            $"opacity={(int)OpacitySlider.Value}% top={_windowEffects.AlwaysOnTop} " +
            $"clickThrough={_windowEffects.ClickThrough}");
#endif
        BrowserContent.Children.Add(webView);
        MacWebViewService.EnableElementFullscreen(webView);

        var tab = AddTab("New Tab", webView, recorder);
        webView.NavigationCompleted += OnWebViewNavigationCompleted;
        webView.NavigationCompleted += OnFaviconNavigationCompleted;
        webView.NavigationStarted += OnFaviconNavigationStarted;
#if DEBUG
        tab.MediaDiagnostics = mediaDiagnostics;
#endif
        PushHistory(tab, new HistoryEntry(PageKind.Welcome, "New Tab"));
        SelectTab(tab);
        WelcomeSearchBar.Text = string.Empty;
        WelcomeSearchBar.Focus();
    }

    private void OnHistoryMenuItemClick(object? sender, RoutedEventArgs e) => OpenHistory();

    private void OpenHistory()
    {
        _historyTab ??= AddTab("History");
        SelectTab(_historyTab);
    }

    private void OpenHistoryVisit(string url)
    {
        CreateNewTab();
        Navigate(url);
    }

    private BrowserTab AddTab(string title, NativeWebView? webView = null,
        BrowserHistoryRecorder? recorder = null)
    {
        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(
                Color.Parse("#202124")),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var closeButton = new Button
        {
            Width = 22,
            Height = 22,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new TextBlock
            {
                Text = "×",
                FontSize = 14,
                Foreground = new SolidColorBrush(
                    Color.Parse("#555B5E"))
            }
        };

        var tabGrid = new Grid
        {
            ColumnDefinitions =
                new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 7
        };

        var logo = new Image
        {
            Source = _glassScreenTabIcon,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center
        };

        Grid.SetColumn(logo, 0);
        Grid.SetColumn(titleText, 1);
        Grid.SetColumn(closeButton, 2);

        tabGrid.Children.Add(logo);
        tabGrid.Children.Add(titleText);
        tabGrid.Children.Add(closeButton);

        var tabBorder = new Border
        {
            Width = 220,
            Height = 30,
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            BorderThickness = new Thickness(1, 1, 1, 0),
            Padding = new Thickness(8, 0),
            Child = tabGrid
        };

        var tab = new BrowserTab
        {
            TabControl = tabBorder,
            TitleText = titleText,
            Icon = logo,
            WebView = webView,
            HistoryRecorder = recorder,
            Title = title
        };

        tabBorder.PointerPressed += (_, _) =>
            SelectTab(tab);

        closeButton.Click += (_, e) =>
        {
            e.Handled = true;
            CloseTab(tab);
        };

        _tabs.Add(tab);
        TabPanel.Children.Add(tabBorder);

        return tab;
    }

    private void SelectTab(BrowserTab tab)
    {
        if (_playerExpanded)
        {
            SetPlayerExpanded(false);
        }

        bool changingTabs = _activeTab != tab;
        _activeTab = tab;

        foreach (var current in _tabs)
        {
            bool active = current == tab;

            current.TabControl.Background =
                new SolidColorBrush(
                    Color.Parse(
                        active ? "#FFFFFF" : "#E5E8EA"));

            current.TabControl.BorderBrush =
                new SolidColorBrush(
                    Color.Parse("#D4D8DB"));
        }

        RefreshContentVisibility(discardAddressEdit: changingTabs);
        UpdateNavigationButtons();

        if (tab == _historyTab)
            HistoryPage.Activate();
    }

    private void CloseTab(BrowserTab tab)
    {
        int index = _tabs.IndexOf(tab);

        if (index < 0)
            return;

        bool wasActive = tab == _activeTab;

        if (wasActive && _playerExpanded)
        {
            SetPlayerExpanded(false);
        }

        tab.SearchVersion++;

        _playerTabs.Remove(tab);

        SetTabIcon(tab, null);
        TabPanel.Children.Remove(tab.TabControl);
        tab.HistoryRecorder?.Dispose();
#if DEBUG
        tab.MediaDiagnostics?.Dispose();
#endif
        if (tab.WebView is { } webView)
        {
            webView.NavigationCompleted -= OnWebViewNavigationCompleted;
            webView.NavigationCompleted -= OnFaviconNavigationCompleted;
            webView.NavigationStarted -= OnFaviconNavigationStarted;
            BrowserContent.Children.Remove(webView);
        }
        if (tab == _historyTab)
            _historyTab = null;
        _tabs.RemoveAt(index);

        if (_tabs.Count == 0)
        {
            _activeTab = null;
            CreateNewTab();
            return;
        }

        if (wasActive)
        {
            int nextIndex =
                Math.Min(index, _tabs.Count - 1);

            SelectTab(_tabs[nextIndex]);
        }
        else
        {
            RefreshContentVisibility();
        }
    }

    // ---------------------------------------------
    // TAB-SPECIFIC NAVIGATION HISTORY
    // ---------------------------------------------

    private void PushHistory(
        BrowserTab tab,
        HistoryEntry entry)
    {
        // Visiting a new page after pressing Back
        // discards the old Forward history.
        int removeFrom = tab.HistoryIndex + 1;

        if (removeFrom < tab.History.Count)
        {
            tab.History.RemoveRange(
                removeFrom,
                tab.History.Count - removeFrom);
        }

        tab.History.Add(entry);
        tab.HistoryIndex = tab.History.Count - 1;

        if (_activeTab == tab)
        {
            UpdateNavigationButtons();
        }
    }

    private void GoBack()
    {
        if (_activeTab == null)
            return;

        var tab = _activeTab;

        if (tab.HistoryIndex > 0)
        {
            tab.SearchVersion++;
            tab.HistoryIndex--;

            RestoreHistoryEntry(
                tab,
                tab.History[tab.HistoryIndex]);
        }
        else if (tab.HasNavigated &&
                 !tab.ShowingYouTubeResults &&
                 tab.WebView is { CanGoBack: true })
        {
            // Native navigation inside an existing website.
            tab.WebView.GoBack();
        }

        UpdateNavigationButtons();
    }

    private void GoForward()
    {
        if (_activeTab == null)
            return;

        var tab = _activeTab;

        if (tab.HistoryIndex < tab.History.Count - 1)
        {
            tab.SearchVersion++;
            tab.HistoryIndex++;

            RestoreHistoryEntry(
                tab,
                tab.History[tab.HistoryIndex]);
        }
        else if (tab.HasNavigated &&
                 !tab.ShowingYouTubeResults &&
                 tab.WebView is { CanGoForward: true })
        {
            tab.WebView.GoForward();
        }

        UpdateNavigationButtons();
    }

    private void RestoreHistoryEntry(
        BrowserTab tab,
        HistoryEntry entry)
    {
        tab.LoadingResults = false;
        tab.Title = entry.Title;
        tab.TitleText.Text = entry.Title;

        tab.SearchQuery = entry.SearchQuery;
        tab.ResultsMode = entry.ResultsMode;

        tab.Videos =
            entry.Videos ?? Array.Empty<YouTubeVideo>();

        tab.Channels =
            entry.Channels ?? Array.Empty<YouTubeChannel>();

        tab.SelectedChannel = entry.SelectedChannel;

        tab.ShowingYouTubeResults =
            entry.Kind == PageKind.YouTubeResults;
        SetTabIcon(tab, tab.ShowingYouTubeResults || entry.IsPlayer
            ? _youTubeTabIcon : _glassScreenTabIcon);

        if (entry.Kind == PageKind.Welcome)
        {
            tab.HasNavigated = false;
            tab.Address = null;
            _playerTabs.Remove(tab);
        }
        else if (entry.Kind == PageKind.Website)
        {
            tab.HasNavigated = true;
            tab.Address = entry.Address;

            if (entry.IsPlayer)
            {
                _playerTabs.Add(tab);
            }
            else
            {
                _playerTabs.Remove(tab);
            }

            if (Uri.TryCreate(
                    entry.Address,
                    UriKind.Absolute,
                    out var uri))
            {
                if (tab.WebView is { } view)
                    StreamingSites.Navigate(view, uri);
            }
        }

        if (_playerExpanded)
        {
            SetPlayerExpanded(false);
        }

        RefreshContentVisibility(discardAddressEdit: true);
        UpdateNavigationButtons();
    }

    private void UpdateNavigationButtons()
    {
        if (_activeTab == null)
        {
            BackButton.IsEnabled = false;
            ForwardButton.IsEnabled = false;
            return;
        }

        var tab = _activeTab;

        bool webPageVisible =
            tab.HasNavigated &&
            !tab.ShowingYouTubeResults;

        BackButton.IsEnabled =
            tab.HistoryIndex > 0 ||
            (webPageVisible && tab.WebView?.CanGoBack == true);

        ForwardButton.IsEnabled =
            tab.HistoryIndex < tab.History.Count - 1 ||
            (webPageVisible && tab.WebView?.CanGoForward == true);
    }

    // ---------------------------------------------
    // CONTENT VISIBILITY
    // ---------------------------------------------

    private void RefreshContentVisibility(bool discardAddressEdit = false)
    {
        bool showingResults =
            _activeTab?.ShowingYouTubeResults == true;

        foreach (var tab in _tabs)
        {
            if (tab.WebView is { } webView)
                webView.IsVisible = tab == _activeTab && tab.HasNavigated && !showingResults;
        }

        bool showingHistory = _activeTab != null && _activeTab == _historyTab;
        if (HistoryPage.IsVisible && !showingHistory)
            HistoryPage.Deactivate();
        HistoryPage.IsVisible = showingHistory;

        NewTabPage.IsVisible =
            _activeTab?.WebView != null &&
            !_activeTab.HasNavigated &&
            !showingResults;

        YouTubeResultsPanel.IsVisible = showingResults;
        ReloadButton.IsEnabled = showingResults ||
            _activeTab is { HasNavigated: true, WebView: not null };

        if (_activeTab != null)
        {
            var tab = _activeTab;

            UpdateAddressBar(discardAddressEdit);

            if (showingResults)
            {
                RenderYouTubeResults(tab);
            }
        }

        SyncPlayerControls();
    }

    private void SyncPlayerControls()
    {
        ExpandPlayerButton.IsEnabled = CanTogglePlayerExpansion;
        FillScreenButton.IsEnabled = _windowFilled ? CanRestoreFilledSize : !IsFullscreenSizingActive;
        PlayerControlsChanged?.Invoke(this, EventArgs.Empty);
    }

    // Compare with the last displayed value so a draft survives Go taking focus.
    private bool HasAddressBarEdit =>
        (AddressBar.Text ?? string.Empty) != _displayedAddress;

    private void UpdateAddressBar(bool discardEdit = false)
    {
        if (_activeTab is not { } tab || (!discardEdit && HasAddressBarEdit))
            return;

        _displayedAddress = tab.ShowingYouTubeResults
            ? tab.SearchQuery
            : tab.Address ?? string.Empty;

        if ((AddressBar.Text ?? string.Empty) != _displayedAddress)
            AddressBar.Text = _displayedAddress;
    }

    // ---------------------------------------------
    // NORMAL WEBSITE NAVIGATION
    // ---------------------------------------------

    private void OnWebViewNavigationCompleted(
        object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (sender is not NativeWebView webView || !e.IsSuccess ||
            e.Request is not { IsAbsoluteUri: true } uri ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        var tab = _tabs.Find(candidate => candidate.WebView == webView);
        if (tab is null || !tab.HasNavigated)
            return;

        tab.Address = uri.AbsoluteUri;

        if (tab == _activeTab && !tab.ShowingYouTubeResults)
        {
            UpdateAddressBar();
            UpdateNavigationButtons();
        }
    }

    private static Bitmap LoadTabIcon(string filename)
    {
        using var stream = Avalonia.Platform.AssetLoader.Open(
            new Uri($"avares://GlassScreenMac/Assets/{filename}"));
        return new Bitmap(stream);
    }

    private static void CancelFaviconRequest(BrowserTab tab)
    {
        var request = tab.FaviconRequest;
        tab.FaviconRequest = null;
        request?.Cancel();
    }

    private static void SetTabIcon(BrowserTab tab, Bitmap? icon)
    {
        CancelFaviconRequest(tab);
        tab.FaviconPage = null;
        tab.Icon.Source = icon;
        tab.WebsiteIcon?.Dispose();
        tab.WebsiteIcon = null;
    }

    private void OnFaviconNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (sender is NativeWebView webView &&
            _tabs.Find(candidate => candidate.WebView == webView) is { } tab)
        {
            CancelFaviconRequest(tab);
        }
    }

    private async void OnFaviconNavigationCompleted(
        object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (sender is not NativeWebView webView || !e.IsSuccess ||
            e.Request is not { IsAbsoluteUri: true, Scheme: "http" or "https" } page ||
            _tabs.Find(candidate => candidate.WebView == webView) is not { HasNavigated: true } tab ||
            tab.ShowingYouTubeResults || _playerTabs.Contains(tab))
        {
            return;
        }

        if (tab.FaviconPage != page)
            SetTabIcon(tab, _glassScreenTabIcon);
        else
            CancelFaviconRequest(tab);

        tab.FaviconPage = page;
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        tab.FaviconRequest = request;
        try
        {
            string? metadata = null;
            try
            {
                metadata = await webView.InvokeScript(WebsiteFaviconLoader.ReadCandidatesScript)
                    .WaitAsync(TimeSpan.FromSeconds(2), request.Token);
            }
            catch (Exception) when (!request.IsCancellationRequested)
            {
                // Pages without readable metadata can still have an origin favicon.
            }

            var bytes = await WebsiteFaviconLoader.LoadAsync(page, metadata, request.Token);
            if (bytes == null || tab.FaviconRequest != request || request.IsCancellationRequested)
                return;

            using var stream = new MemoryStream(bytes, writable: false);
            var icon = new Bitmap(stream);
            var previous = tab.WebsiteIcon;
            tab.WebsiteIcon = icon;
            tab.Icon.Source = icon;
            previous?.Dispose();
        }
        catch (Exception)
        {
            // Favicons are optional, including when the WebView is closed during retrieval.
        }
        finally
        {
            if (tab.FaviconRequest == request)
                tab.FaviconRequest = null;
        }
    }

    private void Navigate(
        string? input,
        bool isPlayer = false,
        string? displayTitle = null)
    {
        if (_activeTab == null)
            return;

        input = input?.Trim();

        if (string.IsNullOrWhiteSpace(input))
            return;

        Uri uri;

        if (Uri.TryCreate(
                input,
                UriKind.Absolute,
                out var absoluteUri) &&
            (absoluteUri.Scheme == Uri.UriSchemeHttp ||
             absoluteUri.Scheme == Uri.UriSchemeHttps))
        {
            uri = absoluteUri;
        }
        else if (!input.Contains(' ') &&
                 input.Contains('.'))
        {
            if (!Uri.TryCreate(
                    "https://" + input,
                    UriKind.Absolute,
                    out uri!))
            {
                return;
            }
        }
        else
        {
            string search = Uri.EscapeDataString(input);

            uri = new Uri(
                $"https://www.google.com/search?q={search}");
        }

        if (_activeTab == _historyTab)
            CreateNewTab();

        var tab = _activeTab!;

        tab.SearchVersion++;
        tab.ShowingYouTubeResults = false;
        tab.LoadingResults = false;

        if (_playerExpanded)
        {
            SetPlayerExpanded(false);
        }

        tab.Address = uri.ToString();
        tab.HasNavigated = true;

        tab.Title =
            displayTitle ?? GetDisplayTitle(input, uri);

        tab.TitleText.Text = tab.Title;

        if (isPlayer)
        {
            _playerTabs.Add(tab);
        }
        else
        {
            _playerTabs.Remove(tab);
        }

        SetTabIcon(tab, isPlayer ? _youTubeTabIcon : _glassScreenTabIcon);
        PushHistory(
            tab,
            new HistoryEntry(
                PageKind.Website,
                tab.Title,
                Address: uri.ToString(),
                IsPlayer: isPlayer));

        RefreshContentVisibility(discardAddressEdit: true);

        StreamingSites.Navigate(tab.WebView!, uri);
    }

    private static string GetDisplayTitle(
        string input,
        Uri uri)
    {
        if (!input.Contains(' ') &&
            input.Contains('.'))
        {
            return uri.Host.Replace(
                "www.",
                string.Empty,
                StringComparison.OrdinalIgnoreCase);
        }

        return input.Length <= 24
            ? input
            : input[..24] + "…";
    }

    private void Reload()
    {
        var tab = _activeTab;
        if (tab?.ShowingYouTubeResults == true)
        {
            RefreshContentVisibility();
        }
        else if (tab is { HasNavigated: true, HistoryRecorder: { } recorder })
        {
            if (!recorder.Refresh())
                System.Diagnostics.Trace.TraceWarning("The active WebView did not accept Refresh.");
        }
    }

    // ---------------------------------------------
    // WINDOW EFFECTS
    // ---------------------------------------------

    private void OnWindowEffectTogglesChanged(object? sender, EventArgs e)
    {
        SyncWindowEffectCheckboxes();
    }

    private void SyncWindowEffectCheckboxes()
    {
        ClickThroughCheckBox.IsChecked = _windowEffects.ClickThrough;
        AlwaysOnTopCheckBox.IsChecked = _windowEffects.AlwaysOnTop;
    }

    private void ToggleClickThrough()
    {
        _windowEffects.SetClickThrough(!_windowEffects.ClickThrough);
    }

    private void ToggleAlwaysOnTop()
    {
        _windowEffects.SetAlwaysOnTop(!_windowEffects.AlwaysOnTop);
    }

    private void ToggleFullScreen()
    {
        _fullScreenService.Toggle();
        _windowEffects.Reapply();
        SyncPlayerControls();
    }

    private void UpdateOpacity()
    {
        double opacity =
            OpacitySlider.Value / 100.0;

        OpacityValue.Text =
            $"{(int)OpacitySlider.Value}%";

        _windowEffects.SetOpacity(opacity);
    }

    // ---------------------------------------------
    // YOUTUBE SEARCH
    // ---------------------------------------------

    private async Task SearchYouTubeAsync()
    {
        var tab = _activeTab;
        if (tab == null || tab == _historyTab)
            return;

        string? query = AddressBar.Text?.Trim();
        if (string.IsNullOrWhiteSpace(query) && NewTabPage.IsVisible)
        {
            query = WelcomeSearchBar.Text?.Trim();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            Navigate("https://www.youtube.com/");
            return;
        }

        if (_youTubeSearchService == null)
        {
            NavigateToYouTubeResults(query);
            return;
        }

        int version = ++tab.SearchVersion;

        tab.LoadingResults = true;
        tab.ShowingYouTubeResults = true;
        tab.SearchQuery = query;
        tab.ResultsMode = YouTubeResultsMode.Videos;
        tab.SelectedChannel = null;
        tab.Videos = Array.Empty<YouTubeVideo>();

        SetTabIcon(tab, _youTubeTabIcon);
        RefreshContentVisibility(discardAddressEdit: true);

        try
        {
            var videos =
                await _youTubeSearchService.SearchAsync(query);

            if (version != tab.SearchVersion ||
                !_tabs.Contains(tab))
            {
                return;
            }

            tab.Videos = videos;
            tab.LoadingResults = false;

            tab.Title = $"YouTube: {query}";
            tab.TitleText.Text = tab.Title;

            SaveResultsHistory(tab);

            if (_activeTab == tab)
            {
                RefreshContentVisibility();
            }

            Console.WriteLine(
                $"Found {videos.Count} videos.");
        }
        catch (Exception ex)
        {
            if (version != tab.SearchVersion || !_tabs.Contains(tab))
                return;

            tab.LoadingResults = false;

            Console.WriteLine(
                $"YouTube search failed: {ex.Message}");

            if (_activeTab == tab)
            {
                NavigateToYouTubeResults(query);
            }
        }
    }

    private void NavigateToYouTubeResults(string query)
    {
        Navigate($"https://www.youtube.com/results?search_query={Uri.EscapeDataString(query)}");
    }

    private async Task LoadVideosAsync(BrowserTab tab)
    {
        if (_youTubeSearchService == null)
            return;

        int version = ++tab.SearchVersion;

        tab.ResultsMode = YouTubeResultsMode.Videos;
        tab.LoadingResults = true;
        tab.ShowingYouTubeResults = true;
        tab.SelectedChannel = null;

        if (_activeTab == tab)
        {
            RefreshContentVisibility();
        }

        try
        {
            var videos =
                await _youTubeSearchService.SearchAsync(
                    tab.SearchQuery);

            if (version != tab.SearchVersion ||
                !_tabs.Contains(tab))
            {
                return;
            }

            tab.Videos = videos;
            tab.LoadingResults = false;

            SaveResultsHistory(tab);

            if (_activeTab == tab)
            {
                RefreshContentVisibility();
            }
        }
        catch (Exception ex)
        {
            if (version != tab.SearchVersion)
                return;

            tab.LoadingResults = false;

            Console.WriteLine(
                $"Video search failed: {ex.Message}");

            if (_activeTab == tab)
                RefreshContentVisibility();
        }
    }

    private async Task LoadChannelsAsync(BrowserTab tab)
    {
        if (_youTubeSearchService == null)
            return;

        int version = ++tab.SearchVersion;

        tab.ResultsMode = YouTubeResultsMode.Channels;
        tab.LoadingResults = true;
        tab.ShowingYouTubeResults = true;
        tab.SelectedChannel = null;

        if (_activeTab == tab)
        {
            RefreshContentVisibility();
        }

        try
        {
            var channels =
                await _youTubeSearchService.SearchChannelsAsync(
                    tab.SearchQuery);

            if (version != tab.SearchVersion ||
                !_tabs.Contains(tab))
            {
                return;
            }

            tab.Channels = channels;
            tab.LoadingResults = false;

            SaveResultsHistory(tab);

            if (_activeTab == tab)
            {
                RefreshContentVisibility();
            }
        }
        catch (Exception ex)
        {
            if (version != tab.SearchVersion)
                return;

            tab.LoadingResults = false;

            Console.WriteLine(
                $"Channel search failed: {ex.Message}");

            if (_activeTab == tab)
                RefreshContentVisibility();
        }
    }

    private async Task OpenChannelAsync(
        BrowserTab tab,
        YouTubeChannel channel)
    {
        if (_youTubeSearchService == null)
            return;

        int version = ++tab.SearchVersion;

        tab.SelectedChannel = channel;
        tab.ResultsMode = YouTubeResultsMode.ChannelVideos;
        tab.LoadingResults = true;
        tab.ShowingYouTubeResults = true;

        if (_activeTab == tab)
        {
            RefreshContentVisibility();
        }

        try
        {
            var videos =
                await _youTubeSearchService
                    .SearchChannelVideosAsync(
                        channel.ChannelId);

            if (version != tab.SearchVersion ||
                !_tabs.Contains(tab))
            {
                return;
            }

            tab.Videos = videos;
            tab.LoadingResults = false;

            SaveResultsHistory(tab);

            if (_activeTab == tab)
            {
                RefreshContentVisibility();
            }
        }
        catch (Exception ex)
        {
            if (version != tab.SearchVersion)
                return;

            tab.LoadingResults = false;

            Console.WriteLine(
                $"Channel videos failed: {ex.Message}");

            if (_activeTab == tab)
                RefreshContentVisibility();
        }
    }

    private void SaveResultsHistory(BrowserTab tab)
    {
        PushHistory(
            tab,
            new HistoryEntry(
                PageKind.YouTubeResults,
                tab.Title,
                SearchQuery: tab.SearchQuery,
                ResultsMode: tab.ResultsMode,
                Videos: tab.Videos,
                Channels: tab.Channels,
                SelectedChannel: tab.SelectedChannel));
    }

    // ---------------------------------------------
    // YOUTUBE RESULTS UI
    // ---------------------------------------------

    private void RenderYouTubeResults(BrowserTab tab)
    {
        YouTubeResultsList.Children.Clear();

        bool channelVideos =
            tab.ResultsMode ==
            YouTubeResultsMode.ChannelVideos;

        YouTubeResultsTitle.Text = channelVideos
            ? Decode(tab.SelectedChannel?.Title)
            : $"YouTube — {tab.SearchQuery}";

        var modeButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Margin = new Thickness(0, 0, 0, 12)
        };

        var videosButton = new Button
        {
            Content = "Videos",
            MinWidth = 95,
            Height = 34,
            HorizontalContentAlignment =
                HorizontalAlignment.Center,
            VerticalContentAlignment =
                VerticalAlignment.Center,
            Background =
                tab.ResultsMode == YouTubeResultsMode.Videos
                    ? new SolidColorBrush(Color.Parse("#DCEFF4"))
                    : Brushes.White
        };

        var channelsButton = new Button
        {
            Content = "Channels",
            MinWidth = 95,
            Height = 34,
            HorizontalContentAlignment =
                HorizontalAlignment.Center,
            VerticalContentAlignment =
                VerticalAlignment.Center,
            Background =
                tab.ResultsMode == YouTubeResultsMode.Channels
                    ? new SolidColorBrush(Color.Parse("#DCEFF4"))
                    : Brushes.White
        };

        videosButton.Click += async (_, _) =>
        {
            if (tab.ResultsMode != YouTubeResultsMode.Videos)
            {
                await LoadVideosAsync(tab);
            }
        };

        channelsButton.Click += async (_, _) =>
        {
            if (tab.ResultsMode != YouTubeResultsMode.Channels)
            {
                await LoadChannelsAsync(tab);
            }
        };

        modeButtons.Children.Add(videosButton);
        modeButtons.Children.Add(channelsButton);

        YouTubeResultsList.Children.Add(modeButtons);

        if (channelVideos)
        {
            var backButton = new Button
            {
                Content = "← Back to Channels",
                Padding = new Thickness(12, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 12)
            };

            backButton.Click += (_, _) => GoBack();

            YouTubeResultsList.Children.Add(backButton);
        }

        if (tab.LoadingResults)
        {
            YouTubeResultsList.Children.Add(
                new TextBlock
                {
                    Text = "Loading YouTube results...",
                    FontSize = 15,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(8, 16)
                });

            return;
        }

        if (tab.ResultsMode == YouTubeResultsMode.Channels)
        {
            if (tab.Channels.Count == 0)
                ShowEmptyResults("No channels found.");

            foreach (var channel in tab.Channels)
            {
                AddChannelResult(tab, channel);
            }
        }
        else
        {
            if (tab.Videos.Count == 0)
                ShowEmptyResults("No videos found.");

            foreach (var video in tab.Videos)
            {
                AddVideoResult(video);
            }
        }
    }

    private void ShowEmptyResults(string message)
    {
        YouTubeResultsList.Children.Add(
            new TextBlock
            {
                Text = message,
                FontSize = 15,
                Foreground = Brushes.Gray,
                Margin = new Thickness(8, 16)
            });
    }

    private void AddVideoResult(YouTubeVideo video)
    {
        var thumbnail = CreateThumbnail(
            video.ThumbnailUrl,
            width: 160,
            height: 90,
            circular: false);

        var title = new TextBlock
        {
            Text = Decode(video.Title),
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.Black,
            TextWrapping = TextWrapping.Wrap
        };

        var channel = new TextBlock
        {
            Text = Decode(video.ChannelTitle),
            FontSize = 12,
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap
        };

        var details = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                title,
                channel
            }
        };

        var layout = new Grid
        {
            ColumnDefinitions =
                new ColumnDefinitions("160,*"),
            ColumnSpacing = 16
        };

        Grid.SetColumn(thumbnail, 0);
        Grid.SetColumn(details, 1);

        layout.Children.Add(thumbnail);
        layout.Children.Add(details);

        var button = new Button
        {
            Content = layout,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment =
                HorizontalAlignment.Stretch,
            Padding = new Thickness(10),
            Background = Brushes.White
        };

        button.Click += (_, _) =>
            PlayYouTubeVideo(video);

        YouTubeResultsList.Children.Add(button);
    }

    private void AddChannelResult(
        BrowserTab tab,
        YouTubeChannel channel)
    {
        var thumbnail = CreateThumbnail(
            channel.ThumbnailUrl,
            width: 76,
            height: 76,
            circular: true);

        var title = new TextBlock
        {
            Text = Decode(channel.Title),
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.Black,
            TextWrapping = TextWrapping.Wrap
        };

        var description = new TextBlock
        {
            Text = Decode(channel.Description),
            FontSize = 12,
            Foreground = Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3
        };

        var details = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                title,
                description
            }
        };

        var layout = new Grid
        {
            ColumnDefinitions =
                new ColumnDefinitions("80,*"),
            ColumnSpacing = 16
        };

        Grid.SetColumn(thumbnail, 0);
        Grid.SetColumn(details, 1);

        layout.Children.Add(thumbnail);
        layout.Children.Add(details);

        var button = new Button
        {
            Content = layout,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment =
                HorizontalAlignment.Stretch,
            Padding = new Thickness(12),
            Background = Brushes.White
        };

        button.Click += async (_, _) =>
            await OpenChannelAsync(tab, channel);

        YouTubeResultsList.Children.Add(button);
    }

    private static string Decode(string? value)
    {
        return WebUtility.HtmlDecode(value ?? "");
    }

    private Border CreateThumbnail(
        string url,
        double width,
        double height,
        bool circular)
    {
        var image = new Image
        {
            Width = width,
            Height = height,
            Stretch = Stretch.UniformToFill
        };

        var frame = new Border
        {
            Width = width,
            Height = height,
            CornerRadius = circular
                ? new CornerRadius(width / 2)
                : new CornerRadius(8),
            ClipToBounds = true,
            Background = new SolidColorBrush(
                Color.Parse("#E8ECEF")),
            Child = image
        };

        _ = LoadThumbnailAsync(image, url);

        return frame;
    }

    private static async Task LoadThumbnailAsync(
        Image image,
        string url)
    {
        if (!Uri.TryCreate(
                url,
                UriKind.Absolute,
                out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return;
        }

        try
        {
            byte[] bytes =
                await ThumbnailClient.GetByteArrayAsync(uri);

            using var stream = new MemoryStream(bytes);
            var bitmap = new Bitmap(stream);

            Dispatcher.UIThread.Post(() =>
            {
                image.Source = bitmap;
            });
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"Thumbnail load failed: {ex.Message}");
        }
    }

    // ---------------------------------------------
    // EMBEDDED YOUTUBE PLAYER
    // ---------------------------------------------

    private void PlayYouTubeVideo(YouTubeVideo video)
    {
        Uri playerUri =
            _youTubePlayerHost.GetPlayerUri(
                video.VideoId);

        Navigate(
            playerUri.ToString(),
            isPlayer: true,
            displayTitle: Decode(video.Title));
    }

    internal void TogglePlayerExpansion()
    {
        if (!CanTogglePlayerExpansion)
            return;

        SetPlayerExpanded(!_playerExpanded);
    }

    private void SetPlayerExpanded(bool expanded)
    {
        _playerExpanded = expanded;

        TabStripBorder.IsVisible = !expanded;
        NavigationToolbarBorder.IsVisible = !expanded;
        BottomControlsBar.IsVisible = !expanded;

        ExpandPlayerButton.Content =
            expanded ? "Show Browser" : "Expand Player";

        RefreshContentVisibility();
        _windowEffects.Reapply();
    }

    // ---------------------------------------------
    // FILL SCREEN (NOT NATIVE MACOS FULLSCREEN)
    // ---------------------------------------------

    private void ToggleFillScreen()
    {
        if (_windowFilled)
        {
            RestoreFilledSize();
            return;
        }

        if (IsFullscreenSizingActive)
            return;

        var screen = Screens.ScreenFromWindow(this);
        if (screen == null)
            return;

        if (WindowState != WindowState.Normal)
            WindowState = WindowState.Normal;

        _previousPosition = Position;
        _previousWidth = Width;
        _previousHeight = Height;

        var workingArea = screen.WorkingArea;
        double scale = screen.Scaling;

        Position = workingArea.Position;
        Width = workingArea.Width / scale;
        Height = workingArea.Height / scale;

        _windowFilled = true;
        FillScreenButton.Content = "Restore Size";
        _windowEffects.Reapply();
        SyncPlayerControls();
    }

    internal void RestoreFilledSize()
    {
        if (!CanRestoreFilledSize)
            return;

        Position = _previousPosition;
        Width = _previousWidth;
        Height = _previousHeight;
        _windowFilled = false;
        FillScreenButton.Content = "Fill Screen";
        _windowEffects.Reapply();
        SyncPlayerControls();
    }
}
