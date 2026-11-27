using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

// Compiled into Windows PowerShell 5.1 by the two UI harnesses, never into the app.
public static class ProxyGuyHarDialogNative
{
    private delegate bool EnumWindow(IntPtr window, IntPtr state);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr state);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, UIntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SetControlText(IntPtr window, uint message, UIntPtr wparam, string text, uint flags, uint timeout, out UIntPtr result);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetControlText(IntPtr window, uint message, UIntPtr wparam, StringBuilder text, uint flags, uint timeout, out UIntPtr result);

    // WinUI tooltip popups can temporarily replace the root exposed by UIA. Leave the
    // cursor over the owned caption, without clicking or stealing another window's focus.
    public static bool LeaveHover(IntPtr owner)
    {
        if (owner == IntPtr.Zero || GetForegroundWindow() != owner) return false;
        var dpi = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            Rect bounds;
            if (!GetWindowRect(owner, out bounds)) return false;
            var point = new Point { X = (bounds.Left + bounds.Right) / 2, Y = bounds.Top + 20 };
            return GetAncestor(WindowFromPoint(point), 2) == owner && SetCursorPos(point.X, point.Y);
        }
        finally { if (dpi != IntPtr.Zero) SetThreadDpiAwarenessContext(dpi); }
    }

    public static IntPtr[] OwnedWindows(IntPtr owner)
    {
        var matches = new List<IntPtr>();
        EnumWindows(delegate(IntPtr candidate, IntPtr unused) {
            if (IsWindowVisible(candidate) && IsOwned(owner, candidate)) matches.Add(candidate);
            return true;
        }, IntPtr.Zero);
        return matches.ToArray();
    }

    public static void SetFileName(IntPtr owner, IntPtr dialog, IntPtr edit, string path)
    {
        RequireControl(owner, dialog, edit, "Edit");
        UIntPtr result;
        if (SetControlText(edit, 0x000C, UIntPtr.Zero, path, 2, 2000, out result) == IntPtr.Zero || result == UIntPtr.Zero)
            throw new InvalidOperationException("Could not set the owned Save As filename.");
    }

    public static string ReadFileName(IntPtr owner, IntPtr dialog, IntPtr edit, int capacity)
    {
        RequireControl(owner, dialog, edit, "Edit");
        var text = new StringBuilder(capacity);
        UIntPtr unused;
        if (GetControlText(edit, 0x000D, new UIntPtr((uint)capacity), text, 2, 2000, out unused) == IntPtr.Zero)
            throw new InvalidOperationException("Could not verify the owned Save As filename.");
        return text.ToString();
    }

    public static void Click(IntPtr owner, IntPtr dialog, IntPtr button)
    {
        RequireControl(owner, dialog, button, "Button");
        if (!PostMessage(button, 0x00F5, UIntPtr.Zero, IntPtr.Zero))
            throw new InvalidOperationException("Could not click the owned Save As button.");
    }

    public static void Dismiss(IntPtr owner, IntPtr dialog)
    {
        if (!IsOwned(owner, dialog) || !HasClass(dialog, "#32770") || !PostMessage(dialog, 0x0010, UIntPtr.Zero, IntPtr.Zero))
            throw new InvalidOperationException("Could not dismiss the owned Save As dialog.");
    }

    private static void RequireControl(IntPtr owner, IntPtr dialog, IntPtr control, string className)
    {
        if (dialog != GetForegroundWindow() || !IsOwned(owner, dialog) || !HasClass(dialog, "#32770") ||
            !IsChild(dialog, control) || !HasClass(control, className))
            throw new InvalidOperationException("The control is not in the workspace-owned foreground Save As dialog.");
    }

    private static bool IsOwned(IntPtr owner, IntPtr dialog)
    {
        if (owner == IntPtr.Zero) return false;
        for (IntPtr p = GetWindow(dialog, 4); p != IntPtr.Zero; p = GetWindow(p, 4))
            if (p == owner) return true;
        return false;
    }

    private static bool HasClass(IntPtr window, string expected)
    {
        var name = new StringBuilder(32);
        return GetClassName(window, name, name.Capacity) != 0 && name.ToString() == expected;
    }
}
