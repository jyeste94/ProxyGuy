using System.Text;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Helpers;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    [RelayCommand] private Task CopyRequestHeaders(RequestItem? row) => CopyPartAsync(row, response: false, headers: true);
    [RelayCommand] private Task CopyResponseHeaders(RequestItem? row) => CopyPartAsync(row, response: true, headers: true);
    [RelayCommand] private Task CopyRequestBody(RequestItem? row) => CopyPartAsync(row, response: false, headers: false);
    [RelayCommand] private Task CopyResponseBody(RequestItem? row) => CopyPartAsync(row, response: true, headers: false);

    [RelayCommand]
    private async Task CopyRawHttp(RequestItem? row)
    {
        if ((row ?? CurrentRequest) is not { } request || !_session.TryGet(request.Id, out var info)) return;
        try
        {
            var req = InspectorFormatting.RawHead(info, false) + await ClipboardTextAsync(info.RequestPayload, _shutdown.Token);
            var res = info.StatusCode == 0 ? "" : InspectorFormatting.RawHead(info, true) +
                await ClipboardTextAsync(info.ResponsePayload, _shutdown.Token);
            await Clipboard.SetTextAsync(res.Length == 0 ? req : req + "\r\n" + res);
        }
        catch (InvalidOperationException ex) { Notice = ex.Message; }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Notice = "The captured body is no longer available.";
            CrashLogger.Log("Raw clipboard", ex);
        }
    }

    private async Task CopyPartAsync(RequestItem? row, bool response, bool headers)
    {
        if ((row ?? CurrentRequest) is not { } request || !_session.TryGet(request.Id, out var info)) return;
        try
        {
            if (headers)
            {
                var source = response ? info.ResponseHeaders : info.RequestHeaders;
                if (source.Length == 0) { Notice = "No headers captured for this message."; return; }
                var text = new StringBuilder();
                foreach (var header in source) text.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
                await Clipboard.SetTextAsync(text.ToString());
                return;
            }
            var body = response ? info.ResponsePayload : info.RequestPayload;
            if (!body.HasBody) { Notice = "No body captured for this message."; return; }
            await Clipboard.SetTextAsync(await ClipboardTextAsync(body, _shutdown.Token));
        }
        catch (InvalidOperationException ex) { Notice = ex.Message; }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested) { return; }
        catch (NotSupportedException ex) { Notice = ex.Message; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Notice = "The captured body is no longer available.";
            CrashLogger.Log("Message clipboard", ex);
        }
    }

    private static Task<string> ClipboardTextAsync(CapturedBody body, CancellationToken token)
    {
        if (!body.HasBody) return Task.FromResult("");
        if (!body.IsAvailable) throw new InvalidOperationException(body.StateText);
        if (!BodyStorage.IsText(body)) throw new InvalidOperationException("This body is binary. Use Save response body for original bytes.");
        return BodyStorage.LoadTextAsync(body, token);
    }
}
