using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using OledLens.Services;

namespace OledLens.Controls;

/// <summary>
/// Hosts genuine native Win32 GDI controls across Segoe UI, Tahoma, Verdana, Arial, and Consolas
/// so the user can directly observe GDI ClearType vs Standard Grayscale (including ≤16px gasp aliasing).
/// </summary>
public sealed class NativeGdiTextHost : HwndHost
{
    private IntPtr _hwndContainer;
    private readonly List<IntPtr> _childHwnds = [];
    private readonly List<IntPtr> _hFonts = [];

    private static readonly (string Font, int Px, string Sample)[] Samples =
    [
        ("Segoe UI", 14, "Segoe UI 14px (Smooth in Standard & ClearType): The quick brown fox 0123456789 Il1| O0"),
        ("Tahoma", 14, "Tahoma 14px (Jagged/Aliased in GDI Standard, Smooth in ClearType): Explorer & Classic Dialogs 0123"),
        ("Verdana", 14, "Verdana 14px (Jagged/Aliased in GDI Standard, Smooth in ClearType): Settings & Legacy Tables"),
        ("Arial", 14, "Arial 14px (Jagged/Aliased <=17px in GDI Standard): Web fallbacks & Classic Win32"),
        ("Consolas", 14, "Consolas 14px (Smooth in both): var crisp = gdiType == 2 ? \"ClearType\" : \"Standard\"; [{()}]")
    ];

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        int w = Math.Max(320, (int)ActualWidth);
        int h = Math.Max(140, (int)ActualHeight);

        _hwndContainer = NativeMethods.CreateWindowEx(
            0,
            "STATIC",
            string.Empty,
            NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE,
            0,
            0,
            w,
            h,
            hwndParent.Handle,
            IntPtr.Zero,
            IntPtr.Zero,
            IntPtr.Zero);

        if (_hwndContainer != IntPtr.Zero)
        {
            int rowHeight = Math.Max(24, h / Samples.Length);
            for (int i = 0; i < Samples.Length; i++)
            {
                var (fontName, px, sampleText) = Samples[i];
                IntPtr child = NativeMethods.CreateWindowEx(
                    0,
                    "STATIC",
                    sampleText,
                    NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE,
                    8,
                    4 + i * rowHeight,
                    Math.Max(200, w - 16),
                    rowHeight - 2,
                    _hwndContainer,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);

                if (child != IntPtr.Zero)
                {
                    _childHwnds.Add(child);
                    IntPtr hFont = NativeMethods.CreateFontW(
                        -px,
                        0,
                        0,
                        0,
                        400,
                        0,
                        0,
                        0,
                        1,
                        0,
                        0,
                        NativeMethods.DEFAULT_QUALITY,
                        0,
                        fontName);

                    if (hFont != IntPtr.Zero)
                    {
                        _hFonts.Add(hFont);
                        _ = NativeMethods.SendMessage(child, NativeMethods.WM_SETFONT, hFont, new IntPtr(1));
                    }
                }
            }
        }

        return new HandleRef(this, _hwndContainer);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (_hwndContainer == IntPtr.Zero || _childHwnds.Count == 0) return;

        int w = Math.Max(200, (int)rcBoundingBox.Width);
        int h = Math.Max(120, (int)rcBoundingBox.Height);
        int rowHeight = Math.Max(22, (h - 8) / _childHwnds.Count);

        for (int i = 0; i < _childHwnds.Count; i++)
        {
            _ = NativeMethods.MoveWindow(_childHwnds[i], 8, 4 + i * rowHeight, Math.Max(180, w - 16), rowHeight - 2, true);
        }
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        foreach (IntPtr child in _childHwnds)
        {
            NativeMethods.DestroyWindow(child);
        }
        _childHwnds.Clear();

        if (_hwndContainer != IntPtr.Zero)
        {
            NativeMethods.DestroyWindow(_hwndContainer);
            _hwndContainer = IntPtr.Zero;
        }

        foreach (IntPtr hFont in _hFonts)
        {
            NativeMethods.DeleteObject(hFont);
        }
        _hFonts.Clear();
    }
}
