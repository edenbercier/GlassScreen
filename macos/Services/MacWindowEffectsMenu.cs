using System;
using Avalonia.Controls;

namespace GlassScreenMac.Services;

internal sealed class MacWindowEffectsMenu : IDisposable
{
    private readonly WindowEffectsService _windowEffects;

    private readonly NativeMenuItem _alwaysOnTop = new("Always on Top")
    {
        ToggleType = MenuItemToggleType.CheckBox
    };

    private readonly NativeMenuItem _clickThrough = new("Click-through")
    {
        ToggleType = MenuItemToggleType.CheckBox
    };

    public NativeMenu Menu { get; } = new();

    public MacWindowEffectsMenu(WindowEffectsService windowEffects)
    {
        _windowEffects = windowEffects;

        _alwaysOnTop.Click += OnAlwaysOnTopClicked;
        _clickThrough.Click += OnClickThroughClicked;
        SyncCheckmarks();

        Menu.Items.Add(_alwaysOnTop);
        Menu.Items.Add(_clickThrough);

        _windowEffects.ToggleStateChanged += OnToggleStateChanged;
    }

    public void Dispose()
    {
        _windowEffects.ToggleStateChanged -= OnToggleStateChanged;
        _alwaysOnTop.Click -= OnAlwaysOnTopClicked;
        _clickThrough.Click -= OnClickThroughClicked;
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

    private void SyncCheckmarks()
    {
        _alwaysOnTop.IsChecked = _windowEffects.AlwaysOnTop;
        _clickThrough.IsChecked = _windowEffects.ClickThrough;
    }
}
