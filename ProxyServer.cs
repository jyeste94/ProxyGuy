using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace ProxyGuy;

public sealed class ProxyServerService
{
    private readonly TrafficSession _session;
    private readonly BodyStorage _bodies;
    private readonly ILogger<ProxyServerService> _log;
    private readonly SemaphoreSlim _bodySlots = new(16);
    private ProxyServer? _engine;
    private Run? _run;
    private bool _closing;

    private sealed class Run
    {
        public CancellationTokenSource Stop { get; } = new();
        public CancellationToken Token { get; }
        public Run() => Token = Stop.Token;
    }

    private sealed class Exchange(RequestInfo info, Run run)
    {
        public RequestInfo Info = info;
        public Run Run = run;
        public long Start = Stopwatch.GetTimestamp();
        public bool Mocked;
    }

    public ProxyServerService(TrafficSession session, BodyStorage bodies, ILogger<ProxyServerService> log)
    {
        _session = session;
        _bodies = bodies;
        _log = log;
    }

    public bool IsRunning => _engine != null;
    public bool IsSystemProxyEnabled { get; private set; }
    public int Port { get; private set; }
    public string? Warning { get; private set; }

    public void RecoverSystemProxy()
    {
        try
        {
#if WINDOWS
            if (WindowsProxyHelper.Recover() == WindowsProxyLeaseResult.Conflict)
                Warning = "System proxy changed outside ProxyGuy; settings left untouched.";
#endif
        }
        catch (Exception ex)
        {
            Warning = "Could not recover the previous system proxy configuration.";
            _log.LogError(ex, "System proxy recovery failed.");
        }
    }

    // Start/Stop are called by the application lifecycle on the UI thread.
    public async Task StartAsync(int port, bool takeOverSystemProxy)
    {
        if (IsRunning || _closing) return;
        Warning = null;
        var engine = new ProxyServer(userTrustRootCertificate: false, machineTrustRootCertificate: false,
            trustRootCertificateAsAdmin: false)
        {
            ReuseSocket = false,
            SupportedSslProtocols = SslProtocols.None,
            NetworkFailureRetryAttempts = 0,
            Enable100ContinueBehaviour = true,
            ExceptionFunc = error => _log.LogDebug("Titanium event failed: {Kind}", error.GetBaseException().GetType().Name)
        };

        var run = new Run();
        var canDecrypt = true;
        try
        {
            try { await CertificateHelper.LoadOrCreateAsync(engine.CertificateManager); }
            catch (Exception ex)
            {
                canDecrypt = false;
                Warning = "Root certificate unavailable. HTTPS tunnels remain encrypted.";
                _log.LogError(ex, "Root certificate initialization failed.");
            }

            if (_closing)
            {
                run.Stop.Dispose();
                engine.Dispose();
                return;
            }
            engine.BeforeRequest += (sender, e) => OnRequest(e, run);
            engine.BeforeResponse += (sender, e) => OnResponse(e);
            engine.AfterResponse += (sender, e) => OnFinished(e);
            var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, port, canDecrypt);
            endpoint.BeforeTunnelConnectRequest += (sender, e) =>
            {
                e.DecryptSsl = false;
                var host = e.HttpClient.Request.RequestUri.IdnHost;
                e.DecryptSsl = canDecrypt && !host.Contains(':') && SslManager.Instance.ShouldDecrypt(host);
                if (!e.DecryptSsl && !run.Token.IsCancellationRequested && _session.BeginCapture() is { } generation)
                    e.UserData = new Exchange(CreateRequest(e, generation), run);
                return Task.CompletedTask;
            };
            endpoint.BeforeTunnelConnectResponse += (sender, e) =>
            {
                if (e.UserData is Exchange tunnel && !run.Token.IsCancellationRequested)
                {
                    // CONNECT acknowledgement is not proof of an upstream connection or TLS success.
                    var response = e.HttpClient.Response;
                    _session.Publish(tunnel.Info with
                    {
                        IsActive = false, Status = "Tunnel (encrypted)", StatusCode = response.StatusCode,
                        ReasonPhrase = response.StatusDescription, ResponseProtocol = $"HTTP/{response.HttpVersion}",
                        ResponseHeaders = CopyHeaders(response.Headers), Ttfb = Stopwatch.GetElapsedTime(tunnel.Start)
                    }, run.Token);
                    e.UserData = null;
                }
                return Task.CompletedTask;
            };

            // Titanium 3.1.1397 Start() removes OS proxy entries matching already-added local
            // endpoints. Hot-add the endpoint after Start() to leave the registry to the lease.
            engine.Start();
            engine.AddEndPoint(endpoint);
            _run = run;
            _engine = engine;
            Port = endpoint.Port;
        }
        catch (Exception ex)
        {
            run.Stop.Cancel();
            run.Stop.Dispose();
            engine.Dispose();
            Warning = ex.GetBaseException() is SocketException
                ? $"Cannot listen on 127.0.0.1:{port}. Try a different port."
                : "Could not start the proxy. See diagnostics.";
            _log.LogError(ex, "Proxy startup failed on port {Port}.", port);
            return;
        }

#if WINDOWS
        if (takeOverSystemProxy)
        {
            try
            {
                IsSystemProxyEnabled = WindowsProxyHelper.Enable(Port) == WindowsProxyLeaseResult.Acquired;
                if (!IsSystemProxyEnabled) Warning = "System proxy not acquired. Configure clients manually.";
            }
            catch (Exception ex)
            {
                Warning = "System proxy setup failed. Configure clients manually.";
                _log.LogError(ex, "System proxy setup failed.");
            }
        }
#endif
        if (canDecrypt) PhpIntegrationManager.Instance.StartIntegration();
    }

    public void Close()
    {
        _closing = true;
        Stop();
    }

    public void Stop()
    {
        var engine = _engine;
        var run = _run;
        _engine = null;
        _run = null;
        try
        {
#if WINDOWS
            if (WindowsProxyHelper.Disable() == WindowsProxyLeaseResult.Conflict)
                Warning = "System proxy changed outside ProxyGuy; settings left untouched.";
#endif
        }
        catch (Exception ex)
        {
            Warning = "Could not restore the system proxy. Restart ProxyGuy for recovery.";
            _log.LogError(ex, "System proxy restoration failed.");
        }
        finally { IsSystemProxyEnabled = false; }

        if (engine == null || run == null) return;
        try
        {
            run.Stop.Cancel();
            engine.Dispose();
        }
        finally
        {
            run.Stop.Dispose();
            _session.CancelActive();
            PhpIntegrationManager.Instance.StopIntegration();
        }
    }

    private RequestInfo CreateRequest(SessionEventArgsBase args, long generation)
    {
        var request = args.HttpClient.Request;
        var url = request.Url;
        return new RequestInfo
        {
            Sequence = _session.AllocateSequence(), Generation = generation, Time = DateTime.UtcNow,
            Method = request.Method, Url = url, Authority = TrafficAuthority.Parse(url),
            Protocol = $"HTTP/{request.HttpVersion}", ConnectionId = args.ClientConnectionId,
            RequestHeaders = CopyHeaders(request.Headers)
        };
    }

    private async Task OnRequest(SessionEventArgs args, Run run)
    {
        var request = args.HttpClient.Request;
        var url = request.Url;
        var intercept = BreakpointManager.Instance.ShouldIntercept(url);
        Exchange? exchange = null;
        if (!run.Token.IsCancellationRequested && _session.BeginCapture() is { } generation)
        {
            var info = CreateRequest(args, generation);
            exchange = new Exchange(info, run);
            if (_session.Publish(info, run.Token)) args.UserData = exchange;
            else exchange = null;
        }

        await ThrottleManager.Instance.DelayRequest().ConfigureAwait(false);
        if (run.Token.IsCancellationRequested)
        {
            args.TerminateSession();
            return;
        }

        var rule = RuleManager.Instance.GetMatch(url, request.Method);
        if (rule != null)
        {
            try
            {
                var bytes = await RuleManager.ReadLocalFileAsync(rule.LocalFilePath, run.Token).ConfigureAwait(false);
                var noBody = request.Method == "HEAD" || rule.StatusCode is 204 or 205 or 304;
                var mock = new Response(noBody ? [] : bytes)
                {
                    StatusCode = rule.StatusCode, StatusDescription = ((HttpStatusCode)rule.StatusCode).ToString(),
                    HttpVersion = request.HttpVersion, ContentType = rule.ContentType,
                    ContentLength = noBody && request.Method != "HEAD" ? 0 : bytes.Length
                };
                mock.Headers.AddHeaders(rule.ResponseHeaders);
                args.Respond(mock);
                if (exchange != null) exchange.Mocked = true;
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _log.LogWarning("Map Local could not serve a rule: {Kind}", ex.GetType().Name);
                byte[] message = request.Method == "HEAD" ? [] : "Map Local file is unavailable."u8.ToArray();
                args.Respond(new Response(message)
                {
                    StatusCode = 502, StatusDescription = "Bad Gateway", HttpVersion = request.HttpVersion,
                    ContentType = "text/plain; charset=utf-8", ContentLength = message.Length
                });
                if (exchange != null) exchange.Mocked = true;
                return;
            }
        }

        string? editBody = null;
        if (exchange != null || intercept)
        {
            var headers = exchange?.Info.RequestHeaders ?? CopyHeaders(request.Headers);
            var metadata = DescribeBody(headers, request.HasBody);
            var body = request.ExpectContinue ? null :
                await ReadBody(args, metadata, false, run.Token).ConfigureAwait(false);
            if (exchange != null)
            {
                var info = exchange.Info;
                var payload = body == null ? metadata :
                    await _bodies.SaveAsync(info.Generation, info.Sequence, false, metadata, body, run.Token);
                var next = info with { RequestPayload = payload, Revision = info.Revision + 1, Status = intercept ? "Paused" : "Pending" };
                if (payload != default || intercept)
                {
                    if (!Publish(exchange, next)) _bodies.Release(payload);
                }
            }
            if (intercept && body != null && body.LongLength == metadata.DeclaredBytes && BodyStorage.IsText(metadata))
                editBody = BodyStorage.Decode(body, metadata.ContentType);
        }

        if (intercept)
        {
            var continued = await BreakpointManager.Instance.InterceptRequestAsync(args, run.Token, editBody).ConfigureAwait(false);
            if (exchange == null) return;
            var info = exchange.Info;
            Publish(exchange, info with { Revision = info.Revision + 1, IsActive = continued,
                Status = continued ? "Pending" : "Cancelled", CompletedAt = continued ? null : DateTime.UtcNow });
        }
    }

    private async Task OnResponse(SessionEventArgs args)
    {
        var responseStarted = DateTime.UtcNow;
        var exchange = args.UserData as Exchange;
        var ttfb = exchange == null ? (TimeSpan?)null : Stopwatch.GetElapsedTime(exchange.Start);
        await ThrottleManager.Instance.DelayResponse().ConfigureAwait(false);
        if (exchange == null || exchange.Run.Token.IsCancellationRequested || !exchange.Info.IsActive) return;

        var info = exchange.Info;
        var response = args.HttpClient.Response;
        var headers = CopyHeaders(response.Headers);
        var hasBody = response.HasBody && info.Method != "HEAD" &&
            (response.StatusCode is >= 200 and not (204 or 205 or 304));
        var payload = DescribeBody(headers, hasBody);
        var bytes = await ReadBody(args, payload, true, exchange.Run.Token).ConfigureAwait(false);
        if (bytes != null)
            payload = await _bodies.SaveAsync(info.Generation, info.Sequence, true, payload, bytes, exchange.Run.Token);

        var next = info with
        {
            Revision = info.Revision + 1, ResponseStartedAt = responseStarted, Ttfb = ttfb,
            StatusCode = response.StatusCode, ReasonPhrase = response.StatusDescription, ResponseProtocol = $"HTTP/{response.HttpVersion}",
            ResponseHeaders = headers, ResponsePayload = payload
        };
        if (!Publish(exchange, next)) _bodies.Release(payload);
    }

    private Task OnFinished(SessionEventArgs args)
    {
        if (args.UserData is not Exchange exchange || !exchange.Info.IsActive || exchange.Run.Token.IsCancellationRequested)
            return Task.CompletedTask;
        var info = exchange.Info;
        var error = args.Exception?.GetBaseException();
        var status = error switch
        {
            OperationCanceledException => "Cancelled",
            TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } => "Timeout",
            AuthenticationException => "TLS error",
            not null => "Failed",
            _ when exchange.Mocked => "Mocked",
            _ when info.StatusCode > 0 => "Completed",
            _ => "Failed"
        };
        Publish(exchange, info with
        {
            Revision = info.Revision + 1, IsActive = false, Status = status,
            Duration = Stopwatch.GetElapsedTime(exchange.Start), CompletedAt = DateTime.UtcNow
        });
        return Task.CompletedTask;
    }

    private bool Publish(Exchange exchange, RequestInfo info)
    {
        exchange.Info = info;
        return _session.Publish(info, exchange.Run.Token);
    }

    private static CapturedBody DescribeBody(ImmutableArray<KeyValuePair<string, string>> headers, bool hasBody)
    {
        long? declared = null;
        var lengthHeaders = 0;
        string? type = null, encoding = null;
        var transferEncoded = false;
        foreach (var header in headers)
        {
            if (header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                lengthHeaders++;
                if (long.TryParse(header.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                    declared = length;
            }
            else if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) type ??= header.Value;
            else if (header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                encoding = encoding == null ? header.Value : $"{encoding},{header.Value}";
            else if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) transferEncoded = true;
        }
        if (lengthHeaders != 1 || transferEncoded) declared = null;
        return new CapturedBody
        {
            State = hasBody ? BodyState.Omitted : BodyState.None, DeclaredBytes = hasBody ? declared : 0,
            ContentType = type, ContentEncoding = encoding
        };
    }

    private async Task<byte[]?> ReadBody(SessionEventArgs args, CapturedBody metadata, bool response, CancellationToken stop)
    {
        if (!metadata.HasBody || metadata.DeclaredBytes is not (> 0 and <= BodyStorage.CaptureLimit) ||
            (metadata.ContentEncoding != null && !metadata.ContentEncoding.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
            !_bodySlots.Wait(0))
            return null;
        try
        {
            // These Titanium methods materialize and decompress entire messages. Only use them
            // for a finite, identity-encoded HTTP/1 message, never to inspect a streaming body.
            return response ? await args.GetResponseBody(stop).ConfigureAwait(false) :
                await args.GetRequestBody(stop).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug("Could not capture {Part} body: {Kind}", response ? "response" : "request", ex.GetBaseException().GetType().Name);
            return null;
        }
        finally { _bodySlots.Release(); }
    }

    private static ImmutableArray<KeyValuePair<string, string>> CopyHeaders(IEnumerable<HttpHeader> headers)
    {
        var builder = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        foreach (var header in headers) builder.Add(new(header.Name, header.Value));
        return builder.ToImmutable();
    }
}
