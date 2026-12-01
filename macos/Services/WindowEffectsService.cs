using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace GlassScreenMac.Services;

public sealed class WindowEffectsService
{
    private const string ObjectiveCLibrary =
        "/usr/lib/libobjc.A.dylib";

    private readonly Window _window;

    // GlassScreen's desired window state.
    private double _opacity = 1.0;
    private bool _clickThrough;
    private bool _alwaysOnTop;

    public bool ClickThrough => _clickThrough;
    public bool AlwaysOnTop => _alwaysOnTop;

    public event EventHandler? ToggleStateChanged;

    public WindowEffectsService(Window window)
    {
        _window = window ??
            throw new ArgumentNullException(nameof(window));
    }

    public void SetOpacity(double opacity)
    {
        _opacity = Math.Clamp(opacity, 0.1, 1.0);
        Reapply();
    }

    public void SetClickThrough(bool enabled)
    {
        if (_clickThrough == enabled)
        {
            return;
        }

        _clickThrough = enabled;
        Reapply();
        ToggleStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetAlwaysOnTop(bool enabled)
    {
        if (_alwaysOnTop == enabled)
        {
            return;
        }

        _alwaysOnTop = enabled;
        Reapply();
        ToggleStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Reapply()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        // Resolve the browser window's current handle each time.
        var handle = _window.TryGetPlatformHandle();
        if (handle is { HandleDescriptor: "NSWindow" } && handle.Handle != IntPtr.Zero)
        {
            ApplyEffects(handle.Handle);
        }
    }

    public void Restore()
    {
        bool togglesChanged = _clickThrough || _alwaysOnTop;
        _opacity = 1.0;
        _clickThrough = false;
        _alwaysOnTop = false;
        Reapply();

        if (togglesChanged)
        {
            ToggleStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplyEffects(IntPtr nativeWindow)
    {
        SendDouble(
            nativeWindow,
            "setAlphaValue:",
            _opacity);

        SendBool(
            nativeWindow,
            "setIgnoresMouseEvents:",
            _clickThrough);

        nint level =
            _alwaysOnTop ? 3 : 0;

        SendInteger(
            nativeWindow,
            "setLevel:",
            level);
    }

    private static IntPtr GetSelector(string selectorName)
    {
        return sel_registerName(selectorName);
    }

    private static void SendDouble(
        IntPtr target,
        string selector,
        double value)
    {
        objc_msgSend_double(
            target,
            GetSelector(selector),
            value);
    }

    private static void SendBool(
        IntPtr target,
        string selector,
        bool value)
    {
        objc_msgSend_bool(
            target,
            GetSelector(selector),
            value);
    }

    private static void SendInteger(
        IntPtr target,
        string selector,
        nint value)
    {
        objc_msgSend_integer(
            target,
            GetSelector(selector),
            value);
    }

    [DllImport(ObjectiveCLibrary)]
    private static extern IntPtr sel_registerName(
        string name);

    [DllImport(
        ObjectiveCLibrary,
        EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_double(
        IntPtr receiver,
        IntPtr selector,
        double value);

    [DllImport(
        ObjectiveCLibrary,
        EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(
        IntPtr receiver,
        IntPtr selector,
        [MarshalAs(UnmanagedType.I1)] bool value);

    [DllImport(
        ObjectiveCLibrary,
        EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_integer(
        IntPtr receiver,
        IntPtr selector,
        nint value);
}