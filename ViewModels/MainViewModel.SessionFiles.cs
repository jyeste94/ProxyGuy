using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using ProxyGuy.Helpers;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private static readonly FilePickerFileType SessionFileTypes = TrafficFileTypes(SessionArchive.Extension);
    private static readonly FilePickerFileType HarFileTypes = TrafficFileTypes(".har");
    private CancellationTokenSource? _sessionFileCancellation;
    private Task? _sessionFileWork;

    [RelayCommand(CanExecute = nameof(CanUseSessionFiles))]
    private Task SaveSessionAsync() => RunExportAsync(async cancellationToken =>
    {
        var page = Shell.Current?.CurrentPage ?? throw new InvalidOperationException("No active window for the save dialog.");
        if (!await page.DisplayAlert("Save sensitive traffic?",
                "A local session archive is not encrypted or redacted. It may include credentials, cookies, URLs and request or response bodies. Keep it private.",
                "Save session", "Cancel"))
        {
            Notice = "Session save canceled.";
            return;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var requests = _session.Snapshot();
        if (requests.Length == 0)
        {
            Notice = "No retained requests to save.";
            return;
        }

        var unavailable = 0;
        try
        {
            await SaveStagedExportAsync($"ProxyGuy_{DateTime.Now:yyyyMMdd_HHmmss}{SessionArchive.Extension}", async (stream, token) =>
            {
                Array.Sort(requests, static (left, right) => left.Sequence.CompareTo(right.Sequence));
                unavailable = await SessionArchive.WriteAsync(stream, requests, token).ConfigureAwait(false);
            }, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            Notice = ex.Message;
            return;
        }
        Notice = $"Saved {requests.Length:N0} requests to a local session archive.{UnavailableBodies(unavailable)}";
    });

    [RelayCommand(CanExecute = nameof(CanUseSessionFiles))]
    private Task OpenSessionAsync() => OpenSessionFileAsync(har: false);

    [RelayCommand(CanExecute = nameof(CanUseSessionFiles))]
    private Task ImportHarAsync() => OpenSessionFileAsync(har: true);

    [RelayCommand(CanExecute = nameof(CanCancelOpenSession))]
    private void CancelOpenSession()
    {
        _sessionFileCancellation?.Cancel();
        CancelOpenSessionCommand.NotifyCanExecuteChanged();
    }

    private bool CanUseSessionFiles() => !IsExporting && _sessionFileCancellation == null;
    private bool CanCancelOpenSession() => _sessionFileCancellation is { IsCancellationRequested: false };

    partial void OnIsExportingChanged(bool value) => NotifySessionFileCommands();

    private void NotifySessionFileCommands()
    {
        SaveSessionCommand.NotifyCanExecuteChanged();
        OpenSessionCommand.NotifyCanExecuteChanged();
        ImportHarCommand.NotifyCanExecuteChanged();
        CancelOpenSessionCommand.NotifyCanExecuteChanged();
    }

    private async Task OpenSessionFileAsync(bool har)
    {
        if (!CanUseSessionFiles()) return;
        if (IsListening || IsBusy)
        {
            Notice = "Stop the proxy before opening a session or importing a HAR.";
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _sessionFileCancellation = cancellation;
        NotifySessionFileCommands();
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            var file = await FilePicker.Default.PickAsync(new PickOptions
            {
                PickerTitle = har ? "Import a HAR file" : "Open a ProxyGuy session archive",
                FileTypes = har ? HarFileTypes : SessionFileTypes
            });
            cancellation.Token.ThrowIfCancellationRequested();
            if (file == null)
            {
                Notice = "No traffic file selected.";
                return;
            }
            var page = Shell.Current?.CurrentPage ?? throw new InvalidOperationException("No active window for the open dialog.");
            if (!await page.DisplayAlert(har ? "Import HAR?" : "Open session?",
                    "This replaces the current retained traffic. The proxy stays stopped and no requests are sent.",
                    har ? "Import HAR" : "Open session", "Cancel"))
            {
                Notice = "Opening the traffic file was canceled.";
                return;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            _sessionFileWork = ReadSessionFileAsync(file, har, cancellation.Token);
            await _sessionFileWork;
        }
        catch (OperationCanceledException)
        {
            Notice = "Opening the traffic file was canceled.";
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Traffic file picker", ex);
            Notice = "Couldn't select a traffic file. See diagnostics.";
        }
        finally
        {
            _sessionFileWork = null;
            _sessionFileCancellation = null;
            NotifySessionFileCommands();
        }
    }

    private async Task ReadSessionFileAsync(FileResult file, bool har, CancellationToken cancellationToken)
    {
        using var input = new TrafficFileInput(_bodies, _session.Generation, _session.AllocateSequence);
        int retained;
        try
        {
            await using (var stream = await file.OpenReadAsync())
            {
                await Task.Run(() => har ? HarImport.ReadAsync(stream, input, cancellationToken)
                    : SessionArchive.ReadAsync(stream, input, cancellationToken), cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (IsListening || IsBusy)
            {
                Notice = "The proxy must stay stopped while opening a traffic file. The current session was kept.";
                return;
            }
            retained = await Task.Run(() => _session.Replace(input.Requests, cancellationToken), cancellationToken);
            input.TransferOwnership();
        }
        catch (OperationCanceledException)
        {
            Notice = "Opening the traffic file was canceled.";
            return;
        }
        catch (InvalidDataException ex)
        {
            Notice = $"{ex.Message} The current session was kept.";
            return;
        }
        catch (JsonException)
        {
            Notice = "Invalid traffic file data. The current session was kept.";
            return;
        }
        catch (EndOfStreamException)
        {
            Notice = "The session archive is incomplete. The current session was kept.";
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = "Couldn't read the selected file. The current session was kept.";
            return;
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Traffic file read", ex);
            Notice = "Couldn't open the traffic file. The current session was kept.";
            return;
        }

        SetSelection([]);
        SelectedDomainKey = null;
        SelectedDomain = null;
        NewRequests = 0;
        QueueFilter(immediate: true);
        var notRetained = input.Requests.Count - retained;
        var retentionNotice = notRetained == 0 ? "" : $" {notRetained:N0} requests exceeded current retention limits.";
        Notice = $"{(har ? "Imported" : "Opened")} {retained:N0} requests.{retentionNotice}{UnavailableBodies(input.UnavailableBodies)}";
    }

    private static string UnavailableBodies(int count) => count == 0 ? "" : $" {count:N0} bodies were unavailable or omitted.";

    private static FilePickerFileType TrafficFileTypes(string windowsExtension) => new(new Dictionary<DevicePlatform, IEnumerable<string>>
    {
        [DevicePlatform.WinUI] = [windowsExtension],
        [DevicePlatform.MacCatalyst] = ["public.data"],
        [DevicePlatform.iOS] = ["public.data"],
        [DevicePlatform.Android] = ["*/*"]
    });
}
