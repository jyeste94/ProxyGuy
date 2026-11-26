using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public partial class MainViewModel
{
    private const int Mebibyte = 1024 * 1024;
    private const string TestPath = "/proxyguy-local-test";
    private static ReadOnlyMemory<byte> TestReply => "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray();
    public string[] CaptureModes { get; } = ["Metadata only", "Text bodies", "All supported bodies"];
    [ObservableProperty] private string captureMode = "Text bodies";
    [ObservableProperty] private string maxWireMb = "10";
    [ObservableProperty] private string maxDecodedMb = "1";
    [ObservableProperty] private string captureMemoryMb = "64";
    [ObservableProperty] private string excludedMediaTypes = "";

    private void LoadBodyCapture()
    {
        var options = (Workspace.BodyCapture ?? new()).Normalize();
        _proxyService.CaptureOptions = options;
        CaptureMode = CaptureModes[(int)options.Mode];
        MaxWireMb = (options.MaxWireBytes / (double)Mebibyte).ToString(CultureInfo.InvariantCulture);
        MaxDecodedMb = (options.MaxDecodedBytes / (double)Mebibyte).ToString(CultureInfo.InvariantCulture);
        CaptureMemoryMb = (options.MemoryCacheBytes / Mebibyte).ToString(CultureInfo.InvariantCulture);
        ExcludedMediaTypes = string.Join(", ", options.ExcludedMediaTypes);
    }

    [RelayCommand]
    private void ApplyBodyCapture()
    {
        if (!TryMebibytes(MaxWireMb, .0625, 32, out var wire) || !TryMebibytes(MaxDecodedMb, .0625, 8, out var decoded) ||
            !int.TryParse(CaptureMemoryMb, NumberStyles.None, CultureInfo.InvariantCulture, out var memory) || memory is < 0 or > 256)
        {
            Notice = "Capture limits: wire 0.0625–32 MiB; decoded preview 0.0625–8 MiB; inline cache 0–256 MiB (use a decimal point).";
            return;
        }
        var excluded = ExcludedMediaTypes.Split(new[] { ',', ';' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (excluded.Length > 64 || excluded.Any(type => type.Length > 128 || !IsMediaType(type)))
        {
            Notice = "Enter up to 64 MIME types or prefixes such as image/*, separated by commas.";
            return;
        }
        Workspace.BodyCapture = _proxyService.CaptureOptions with
        {
            Mode = (BodyCaptureMode)Math.Max(0, Array.IndexOf(CaptureModes, CaptureMode)),
            MaxWireBytes = wire, MaxDecodedBytes = decoded, MemoryCacheBytes = (long)memory * Mebibyte,
            ExcludedMediaTypes = excluded.Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray()
        };
        _proxyService.CaptureOptions = Workspace.BodyCapture;
        Notice = "Capture policy applied to new messages. Existing captures were not rewritten.";
    }

    private static bool TryMebibytes(string value, double min, double max, out int bytes)
    {
        bytes = 0;
        if (!double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var size) || !(size >= min && size <= max)) return false;
        bytes = (int)(size * Mebibyte);
        return true;
    }

    private static bool IsMediaType(string value)
    {
        var slash = value.IndexOf('/');
        return slash > 0 && slash < value.Length - 1 &&
            value.AsSpan(0, slash).IndexOf('*') < 0 &&
            (value.EndsWith("/*", StringComparison.Ordinal) || !value.Contains('*')) &&
            value.Where((_, i) => i != slash).All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.' or '_' or '*');
    }

    [RelayCommand]
    private void RestorePreviousProxy()
    {
        if (!SupportsSystemProxy || IsBusy || IsListening) return;
        _proxyService.RecoverSystemProxy();
        Notice = _proxyService.Warning ?? "No pending Windows proxy recovery.";
    }

    [RelayCommand]
    private async Task ShowConnectionHelpAsync()
    {
        if (Shell.Current?.CurrentPage is not { } page) return;
        var guide = $"1. Start proxy. Configure your authorized client to use http://127.0.0.1:{PortText}.\n\n" +
            "2. Windows system proxy takeover in Settings is optional. Leave it off for a single client.\n\n" +
            "3. To inspect HTTPS, approve the public root certificate in Tools and enable only the authorized hostname in SSL proxying.";
        if (!_proxyService.IsRunning) await page.DisplayAlert("Connect a local client", guide, "Close");
        else if (await page.DisplayAlert("Connect a local client", guide, "Test locally", "Close"))
            RunLocalProxyTestCommand.Execute(null);
    }

    [RelayCommand]
    private async Task RunLocalProxyTestAsync()
    {
        if (!_proxyService.IsRunning)
        {
            Notice = "Start ProxyGuy first. The local test never changes your system proxy.";
            return;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(6));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            var serve = ServeTestAsync(listener, stop.Token);
            using var client = new HttpClient(new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{_proxyService.Port}"), AllowAutoRedirect = false
            });
            var body = await client.GetStringAsync($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}{TestPath}", stop.Token);
            await serve;
            Notice = body == "OK" ?
                (IsRecording ? $"Loopback proxy passed. Look for {TestPath} in All Traffic." : "Loopback proxy passed; recording is paused.") :
                "Local proxy test returned unexpected content. Check active tools and rules.";
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or SocketException)
        {
            Notice = "Local proxy test failed. Check the listener, active breakpoints and Map Local rules.";
        }
        finally { stop.Cancel(); listener.Stop(); }
    }

    private static async Task ServeTestAsync(TcpListener listener, CancellationToken token)
    {
        try
        {
            using var connection = await listener.AcceptTcpClientAsync(token);
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var line = await reader.ReadLineAsync(token);
            if (line is null || !line.StartsWith($"GET {TestPath} ", StringComparison.Ordinal)) return;
            while ((line = await reader.ReadLineAsync(token)) is { Length: > 0 }) { }
            await stream.WriteAsync(TestReply, token);
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException) { }
    }

    private void MeasureInspector(long started) => _metrics?.Elapsed(Services.WorkspaceMeasure.Inspector, started);
}
