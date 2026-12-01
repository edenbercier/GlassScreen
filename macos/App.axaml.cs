using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using GlassScreenMac.Services;

namespace GlassScreenMac;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var mainWindow = new MainWindow();
            desktop.MainWindow = mainWindow;

            if (OperatingSystem.IsMacOS())
            {
                InitializeMacMenus(desktop, mainWindow.WindowEffects);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializeMacMenus(
        IClassicDesktopStyleApplicationLifetime desktop,
        WindowEffectsService windowEffects)
    {
        using var iconStream = AssetLoader.Open(
            new Uri("avares://GlassScreenMac/Assets/glassscreen-logo.png"));
        var icon = new WindowIcon(iconStream);

        var menuBar = new MacWindowEffectsMenu(windowEffects);
        var trayIcon = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "GlassScreen",
            Menu = menuBar.Menu,
            IsVisible = true
        };

        var dockMenu = new MacWindowEffectsMenu(windowEffects);
        NativeDock.SetMenu(this, dockMenu.Menu);

        desktop.Exit += DisposeMacMenus;

        void DisposeMacMenus(object? sender, ControlledApplicationLifetimeExitEventArgs e)
        {
            desktop.Exit -= DisposeMacMenus;
            dockMenu.Dispose();
            menuBar.Dispose();
            trayIcon.Dispose();
        }
    }
}