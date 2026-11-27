#if WINDOWS
using ProxyGuy.Platforms.Windows;
#else
using CommunityToolkit.Maui.Storage;
#endif
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;
using ProxyGuy.Helpers;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private const int DiskFullHResult = unchecked((int)0x80070070);
    private const int HandleDiskFullHResult = unchecked((int)0x80070027);

    private CancellationTokenSource? _exportCancellation;

    [ObservableProperty] private bool exportRedacted = true;
    [NotifyCanExecuteChangedFor(nameof(SaveRequestCommand), nameof(SaveSelectedHarCommand),
        nameof(SaveDomainHarCommand), nameof(SaveFilteredHarCommand), nameof(SaveSessionHarCommand),
        nameof(SaveSessionPostmanCommand), nameof(SaveResponseBodyCommand), nameof(CancelExportCommand),
        nameof(SaveSessionJsonCommand), nameof(SaveSelectedRawCommand))]
    [ObservableProperty] private bool isExporting;

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveRequestAsync(RequestItem? item) =>
        SaveHarAsync("Request", () => (item ?? CurrentRequest) is { } row && _session.TryGet(row.Id, out var info) ? [info] : []);

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveSelectedHarAsync() =>
        SaveHarAsync("Selected", () => _session.SnapshotSelected(SelectedIds));

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveDomainHarAsync(DomainEntry? domain) =>
        SaveHarAsync("Domain", () => (domain?.Name ?? SelectedDomainKey) is { } key
            ? _session.SnapshotAuthority(key) : []);

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveFilteredHarAsync() =>
        SaveHarAsync("Filtered", () => VisibleRequests.Snapshot());

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveSessionHarAsync() => SaveHarAsync("Session", _session.Snapshot);

    /// <summary>Confirms and exports captured requests as a Postman collection.</summary>
    /// <returns>A task that completes after the export or cancellation.</returns>
    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveSessionPostmanAsync() => RunExportAsync(async cancellationToken =>
    {
        var requests = _session.Snapshot();
        if (requests.Length == 0)
        {
            Notice = "No retained requests in the session.";
            return;
        }
        var page = Shell.Current?.CurrentPage ?? Application.Current?.Windows.FirstOrDefault()?.Page
            ?? throw new InvalidOperationException("No window is available to confirm the Postman export.");
        if (!await page.DisplayAlertAsync("Export sensitive request data?",
            "Postman collections can contain credentials, query values, and request bodies. Only share this file with trusted recipients.",
            "Export", "Cancel"))
        {
            Notice = "Export canceled.";
            return;
        }

        await SaveStagedExportAsync($"ProxyGuy_Postman_{DateTime.Now:yyyyMMdd_HHmmss}.postman_collection.json", (stream, token) =>
        {
            SortForExport(requests);
            return PostmanHelper.WriteAsync(stream, requests, token);
        }, cancellationToken);
        Notice = $"Exported {requests.Length:N0} requests to Postman.";
    });

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveResponseBodyAsync(RequestItem? item) => RunExportAsync(async cancellationToken =>
    {
        if ((item ?? CurrentRequest) is not { } row || !_session.TryGet(row.Id, out var info))
        {
            Notice = "Select a retained request to save its original response body.";
            return;
        }
        var body = info.ResponsePayload;
        if (!body.IsAvailable)
        {
            Notice = body.StateText;
            return;
        }
        await using var stream = BodyStorage.OpenRead(body);
        if (stream == null || stream.Length != body.StoredBytes ||
            (body.DeclaredBytes.HasValue && body.DeclaredBytes != stream.Length))
        {
            Notice = "The complete original response body is not available.";
            return;
        }
        await SaveStreamAsync($"{RequestFileStem(info)}_response.bin", stream, cancellationToken);
        Notice = "Original response body saved.";
    });

    [RelayCommand(CanExecute = nameof(CanCancelExport))]
    private void CancelExport() => _exportCancellation?.Cancel();

    private bool CanStartExport() => !IsExporting;
    private bool CanCancelExport() => IsExporting;

    private Task SaveHarAsync(string scope, Func<RequestInfo[]> snapshot) => RunExportAsync(async cancellationToken =>
    {
        var requests = snapshot();
        if (requests.Length == 0)
        {
            Notice = $"No retained requests in the {scope.ToLowerInvariant()} scope.";
            return;
        }
        var redact = ExportRedacted;
        var fileName = scope == "Request" ? $"{RequestFileStem(requests[0])}.har" : $"ProxyGuy_{scope}_{DateTime.Now:yyyyMMdd_HHmmss}.har";
        var preparing = false;
        await SaveStagedExportAsync(fileName, (stream, token) =>
        {
            SortForExport(requests);
            return HarHelper.WriteAsync(stream, requests, redact, written => MainThread.BeginInvokeOnMainThread(() =>
            {
                if (preparing && _exportCancellation?.Token == cancellationToken && !cancellationToken.IsCancellationRequested)
                    Notice = $"Preparing HAR: {written:N0} of {requests.Length:N0} requests…";
            }), token);
        }, cancellationToken, beforePicker: () =>
        {
            preparing = false;
            Notice = "Choose where to save the HAR file.";
        }, beforeWrite: () =>
        {
            preparing = true;
            Notice = $"Preparing HAR for {requests.Length:N0} requests…";
        });
        Notice = $"Exported {requests.Length:N0} requests to {(redact ? "redacted HAR" : "HAR")}.";
    });

    private static void SortForExport(RequestInfo[] requests) => Array.Sort(requests, static (left, right) =>
    {
        var time = left.Time.CompareTo(right.Time);
        return time != 0 ? time : left.Sequence.CompareTo(right.Sequence);
    });

    private async Task RunExportAsync(Func<CancellationToken, Task> export)
    {
        if (_exportCancellation != null)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _exportCancellation = cancellation;
        IsExporting = true;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            await export(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            Notice = "Export canceled.";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Traffic export", ex);
            Notice = ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "A file needed for this export is no longer available.",
                IOException { HResult: DiskFullHResult or HandleDiskFullHResult }
                    => "Couldn't save the export: the disk is full.",
                UnauthorizedAccessException => "Couldn't write the export: access was denied.",
                IOException => "Couldn't write the export. Check the destination and available disk space.",
                InvalidOperationException => ex.Message,
                _ => "Couldn't save the export. See diagnostics."
            };
        }
        finally
        {
            _exportCancellation = null;
            IsExporting = false;
        }
    }

    private static async Task SaveStagedExportAsync(string fileName, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken, Action? beforePicker = null, Action? beforeWrite = null)
    {
#if WINDOWS
        beforePicker?.Invoke();
        await SaveWindowsExportAsync(fileName, write, cancellationToken, beforeWrite);
#else
        beforeWrite?.Invoke();
        var path = Path.Combine(Services.AppProfile.CacheDirectory, $"ProxyGuy-export-{Guid.NewGuid():N}.tmp");
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
        await Task.Run(() => write(stream, cancellationToken), cancellationToken);
        stream.Position = 0;
        cancellationToken.ThrowIfCancellationRequested();
        beforePicker?.Invoke();
        await SaveStreamAsync(fileName, stream, cancellationToken);
#endif
    }

    private static async Task SaveStreamAsync(string fileName, Stream stream, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
#if WINDOWS
        await SaveWindowsExportAsync(fileName, (destination, token) => stream.CopyToAsync(destination, token), cancellationToken);
#else
#pragma warning disable CA1416
        var result = await FileSaver.Default.SaveAsync(fileName, stream, cancellationToken);
#pragma warning restore CA1416
        if (result.IsSuccessful)
            return;

        cancellationToken.ThrowIfCancellationRequested();
        // FileSaver 8.0.1 reports dismissal as a platform-specific FileSaveException, not a canceled Task.
        if (result.Exception is FileSaveException
            {
                Message: "Operation cancelled." or "Operation cancelled or Path doesn't exist." or "Path doesn't exist." or "Path is not selected."
            })
            throw new OperationCanceledException();
        throw result.Exception ?? new IOException("The file picker did not return a destination.");
#endif
    }

#if WINDOWS
    /// <summary>Uses the native picker and atomically writes an export after any replacement consent.</summary>
    /// <param name="fileName">Suggested name for the export.</param>
    /// <param name="write">Callback that writes the export contents.</param>
    /// <param name="cancellationToken">Token for cancelling selection or writing.</param>
    /// <returns>A task that completes after the export or cancellation.</returns>
    private static async Task SaveWindowsExportAsync(string fileName, Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken, Action? beforeWrite = null)
    {
        var path = await WindowsSavePicker.PickAsync(fileName, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        beforeWrite?.Invoke();
        await Task.Run(() => AtomicExportFile.WriteAsync(path, write, () => MainThread.InvokeOnMainThreadAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = Shell.Current?.CurrentPage ?? Application.Current?.Windows.FirstOrDefault()?.Page
                ?? throw new InvalidOperationException("No workspace window is available to confirm replacing the file.");
            return page.DisplayAlertAsync("Replace existing file?",
                $"'{Path.GetFileName(path)}' already exists. Replacing it will discard its current contents.",
                "Replace file", "Keep existing file");
        }), cancellationToken), cancellationToken);
    }
#endif

    private static string RequestFileStem(RequestInfo info) =>
        $"ProxyGuy_{SanitizeFileName(info.Method)}_{SanitizeFileName(info.Domain)}_{info.Time:yyyyMMdd_HHmmss}_{info.Sequence}";

    private static string SanitizeFileName(string value)
    {
        Span<char> safe = stackalloc char[Math.Min(value.Length, 80)];
        for (var i = 0; i < safe.Length; i++)
        {
            var c = value[i];
            safe[i] = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_';
        }
        return safe.IsEmpty ? "request" : new string(safe);
    }
}
