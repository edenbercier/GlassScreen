using System;
using Avalonia.Controls;

namespace GlassScreenMac.Services;

internal sealed class MacWindowEffectsMenu : IDisposable
{
    private readonly WindowEffectsService _windowEffects;
    private readonly MainWindow? _playerWindow;
    private readonly NativeMenuItem _playerExpansion = new("Expand Player");
    private readonly NativeMenuItem _restoreSize = new("Restore Size");

    private readonly NativeMenuItem _alwaysOnTop = new("Always on Top")
    {
        ToggleType = MenuItemToggleType.CheckBox
    };

    private readonly NativeMenuItem _clickThrough = new("Click-through")
    {
        ToggleType = MenuItemToggleType.CheckBox
    };

    public NativeMenu Menu { get; } = new();

    public MacWindowEffectsMenu(WindowEffectsService windowEffects, MainWindow? playerWindow = null)
    {
        _windowEffects = windowEffects;
        _playerWindow = playerWindow;

        _alwaysOnTop.Click += OnAlwaysOnTopClicked;
        _clickThrough.Click += OnClickThroughClicked;
        SyncCheckmarks();

        Menu.Items.Add(_alwaysOnTop);
        Menu.Items.Add(_clickThrough);

        if (_playerWindow != null)
        {
            Menu.Items.Add(new NativeMenuItemSeparator());
            Menu.Items.Add(_playerExpansion);
            Menu.Items.Add(_restoreSize);
            _playerExpansion.Click += OnPlayerExpansionClicked;
            _restoreSize.Click += OnRestoreSizeClicked;
            _playerWindow.PlayerControlsChanged += OnPlayerControlsChanged;
            OnPlayerControlsChanged(this, EventArgs.Empty);
        }

        _windowEffects.ToggleStateChanged += OnToggleStateChanged;
    }

    public void Dispose()
    {
        _windowEffects.ToggleStateChanged -= OnToggleStateChanged;
        _alwaysOnTop.Click -= OnAlwaysOnTopClicked;
        _clickThrough.Click -= OnClickThroughClicked;
        if (_playerWindow != null)
        {
            _playerWindow.PlayerControlsChanged -= OnPlayerControlsChanged;
            _playerExpansion.Click -= OnPlayerExpansionClicked;
            _restoreSize.Click -= OnRestoreSizeClicked;
        }
    }

    private void OnAlwaysOnTopClicked(object? sender, EventArgs e)
    {
        _windowEffects.SetAlwaysOnTop(!_windowEffects.AlwaysOnTop);
    }

    private void OnClickThroughClicked(object? sender, EventArgs e)
    {
        _windowEffects.SetClickThrough(!_windowEffects.ClickThrough);
    }

    private void OnToggleStateChanged(object? sender, EventArgs e)
    {
        SyncCheckmarks();
    }

    private void OnPlayerExpansionClicked(object? sender, EventArgs e) =>
        _playerWindow?.TogglePlayerExpansion();

    private void OnRestoreSizeClicked(object? sender, EventArgs e) =>
        _playerWindow?.RestoreFilledSize();

    private void OnPlayerControlsChanged(object? sender, EventArgs e)
    {
        if (_playerWindow is not { } window)
            return;

        _playerExpansion.Header = window.IsPlayerExpanded ? "Unexpand Player" : "Expand Player";
        _playerExpansion.IsEnabled = window.CanTogglePlayerExpansion;
        _restoreSize.IsEnabled = window.CanRestoreFilledSize;
    }

    private void SyncCheckmarks()
    {
        _alwaysOnTop.IsChecked = _windowEffects.AlwaysOnTop;
        _clickThrough.IsChecked = _windowEffects.ClickThrough;
    }
}
