using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Helpers;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveSessionJsonAsync() => RunExportAsync(async token =>
    {
        var requests = _session.Snapshot();
        if (requests.Length == 0) { Notice = "No retained requests."; return; }
        var page = Shell.Current?.CurrentPage;
        if (page == null || !await page.DisplayAlert("Export session metadata?",
            "URLs can contain private paths and query values. This JSON does not include headers or HTTP bodies.", "Export", "Cancel")) return;
        await SaveStagedExportAsync($"ProxyGuy_Metadata_{DateTime.Now:yyyyMMdd_HHmmss}.json", async (stream, stop) =>
        {
            SortForExport(requests);
            var metadata = requests.Select(r => new
            {
                r.Sequence, r.Time, r.Method, r.Url, r.Domain, r.Protocol, r.ConnectionId, r.Status, r.StatusCode,
                r.Ttfb, r.Duration, r.RequestSizeBytes, r.ResponseSizeBytes, r.IsPinned
            });
            await JsonSerializer.SerializeAsync(stream, metadata, cancellationToken: stop).ConfigureAwait(false);
        }, token);
        Notice = $"Exported metadata for {requests.Length:N0} requests.";
    });

    [RelayCommand(CanExecute = nameof(CanStartExport))]
    private Task SaveSelectedRawAsync() => RunExportAsync(async token =>
    {
        var requests = SnapshotRows(SelectedRequests.OfType<Models.RequestItem>());
        if (requests.Length == 0) { Notice = "Select the requests to export as raw HTTP."; return; }
        var page = Shell.Current?.CurrentPage;
        if (page == null || !await page.DisplayAlert("Export reconstructed HTTP?",
            "This file may contain credentials. It is a text reconstruction; binary or unavailable bodies are labeled.", "Export", "Cancel")) return;
        await SaveStagedExportAsync($"ProxyGuy_Raw_{DateTime.Now:yyyyMMdd_HHmmss}.txt", async (stream, stop) =>
        {
            SortForExport(requests);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            foreach (var r in requests)
            {
                stop.ThrowIfCancellationRequested();
                await writer.WriteLineAsync($"--- Request #{r.Sequence} ---".AsMemory(), stop).ConfigureAwait(false);
                await WriteMessage(r, false, writer, stop).ConfigureAwait(false);
                if (r.StatusCode > 0)
                {
                    await writer.WriteLineAsync("\r\n--- Response ---".AsMemory(), stop).ConfigureAwait(false);
                    await WriteMessage(r, true, writer, stop).ConfigureAwait(false);
                }
                await writer.WriteLineAsync().ConfigureAwait(false);
            }
            await writer.FlushAsync(stop).ConfigureAwait(false);
        }, token);
        Notice = $"Exported {requests.Length:N0} reconstructed exchanges.";
    });

    private static async Task WriteMessage(RequestInfo request, bool response, StreamWriter writer, CancellationToken token)
    {
        await writer.WriteAsync(InspectorFormatting.RawHead(request, response).AsMemory(), token).ConfigureAwait(false);
        var payload = response ? request.ResponsePayload : request.RequestPayload;
        if (!payload.HasBody) return;
        string body;
        if (!payload.IsAvailable) body = $"[ProxyGuy: {payload.StateText}]";
        else if (!BodyStorage.IsText(payload)) body = "[ProxyGuy: binary body not included]";
        else if (!BodyStorage.IsIdentity(payload.ContentEncoding)) body = "[ProxyGuy: content-encoded body not included]";
        else
        {
            try
            {
                var preview = await BodyStorage.LoadTextPreviewAsync(payload, token).ConfigureAwait(false);
                body = preview.IsTruncated ? "[ProxyGuy: body exceeds the text export limit]" : preview.Text;
            }
            catch (IOException) { body = "[ProxyGuy: captured body is no longer available]"; }
        }
        await writer.WriteAsync(body.AsMemory(), token).ConfigureAwait(false);
    }
}
