using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace Lightbox.App.Services;

/// <summary>
/// Hands a title-bar drag to Windows' own move loop, which is where snapping
/// lives: drag to the top to maximise, to a side to take half the screen, off a
/// maximised window to restore it under the pointer.
/// </summary>
/// <remarks>
/// This is the call Avalonia's Win32 <c>BeginMoveDrag</c> makes, without its
/// <c>IsPrimary</c> check — the check that throws "BeginMoveDrag Failed" for a
/// pen whose driver also emulates a mouse (B507). The loop is modal: it returns
/// when the drag ends. Anywhere else, or on a window with no HWND (the headless
/// tests), it does nothing and says so, and the caller moves the window itself.
/// </remarks>
internal static class SystemWindowMove
{
    /// <summary>Runs Windows' move loop on <paramref name="window"/>; false
    /// when there is no Win32 window to run it on.</summary>
    public static bool Run(TopLevel window)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return false;
        ReleaseCapture();
        SendMessageW(handle.Handle, WM_SYSCOMMAND, SC_MOUSEMOVE, IntPtr.Zero);
        // The loop swallowed the release; tell the window the button is up, as
        // Avalonia does after the same call.
        SendMessageW(handle.Handle, WM_LBUTTONUP, IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_LBUTTONUP = 0x0202;

    /// <summary>SC_MOVE with HTCAPTION in its low bits: a move driven by the
    /// pointer, the one Aero Snap applies to.</summary>
    private static readonly IntPtr SC_MOUSEMOVE = 0xF012;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
