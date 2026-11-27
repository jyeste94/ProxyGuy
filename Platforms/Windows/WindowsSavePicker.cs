using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using WinRT.Interop;

namespace ProxyGuy.Platforms.Windows;

internal static class WindowsSavePicker
{
    private const int CancelledHResult = unchecked((int)0x800704C7);
    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH

    /// <summary>Opens the native Save As dialog for the workspace window.</summary>
    /// <param name="fileName">Suggested file name.</param>
    /// <param name="cancellationToken">Token for dismissing the dialog.</param>
    /// <returns>The selected path, or an empty string when dismissed by the user.</returns>
    internal static Task<string> PickAsync(string fileName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window window)
            throw new InvalidOperationException("No workspace window is available for the Save As dialog.");

        var queue = window.DispatcherQueue;
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Post even on the UI thread, so the command/input event returns before entering the shell's modal loop.
        if (!queue.TryEnqueue(() =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var owner = WindowNative.GetWindowHandle(window);
                if (owner == IntPtr.Zero)
                    throw new InvalidOperationException("The workspace does not have a window handle for Save As.");
                completion.TrySetResult(Pick(owner, queue, fileName, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        }))
            throw new InvalidOperationException("The workspace window is closing.");
        return completion.Task;
    }

    private static string Pick(IntPtr owner, DispatcherQueue queue, string fileName, CancellationToken cancellationToken)
    {
        var dialog = (IFileDialog)new FileSaveDialog();
        try
        {
            dialog.GetOptions(out var options);
            // Selecting a path must not create/truncate it. The export owns the write and overwrite confirmation.
            dialog.SetOptions((options & ~DialogOptions.OverwritePrompt) | DialogOptions.ForceFileSystem |
                DialogOptions.NoChangeDirectory | DialogOptions.NoTestFileCreate | DialogOptions.DontAddToRecent);
            var extension = Path.GetExtension(fileName);
            if (extension.Length != 0)
            {
                dialog.SetFileTypes(2, [new($"{extension[1..].ToUpperInvariant()} files", $"*{extension}"), new("All files", "*.*")]);
                dialog.SetDefaultExtension(extension[1..]);
            }
            dialog.SetFileName(fileName);

            var showing = true;
            using var registration = cancellationToken.Register(() => queue.TryEnqueue(() =>
            {
                // Both calls run on the dialog's owning STA, including in its nested message loop.
                if (showing) dialog.Close(CancelledHResult);
            }));
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = dialog.Show(owner);
                if (result == CancelledHResult)
                    throw new OperationCanceledException(cancellationToken);
                Marshal.ThrowExceptionForHR(result);
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally { showing = false; }

            dialog.GetResult(out var selection);
            try
            {
                selection.GetDisplayName(FileSystemPath, out var path);
                try
                {
                    return Marshal.PtrToStringUni(path) ?? throw new IOException("The file picker did not return a destination.");
                }
                finally { Marshal.FreeCoTaskMem(path); }
            }
            finally { Marshal.ReleaseComObject(selection); }
        }
        finally { Marshal.ReleaseComObject(dialog); }
    }

    [Flags]
    private enum DialogOptions : uint
    {
        OverwritePrompt = 0x2,
        NoChangeDirectory = 0x8,
        ForceFileSystem = 0x40,
        NoTestFileCreate = 0x10000,
        DontAddToRecent = 0x02000000
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private readonly struct FilterSpec(string name, string specification)
    {
        [MarshalAs(UnmanagedType.LPWStr)] private readonly string _name = name;
        [MarshalAs(UnmanagedType.LPWStr)] private readonly string _specification = specification;
    }

    [ComImport, Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B")]
    private class FileSaveDialog { }

    // Slots follow IModalWindow, then IFileDialog in shobjidl_core.h. Only Show/Close preserve HRESULT.
    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] FilterSpec[] types);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(DialogOptions options);
        void GetOptions(out DialogOptions options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName(out IntPtr name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, uint alignment);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
        [PreserveSig] int Close(int hresult);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindingContext, in Guid handler, in Guid interfaceId, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint format, out IntPtr name);
    }
}
