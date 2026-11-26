using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Net.Security;
using Microsoft.Extensions.Logging;
using ProxyGuy.Helpers;
using ProxyGuy.Models;
using ProxyGuy.Services;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.StreamExtended.Network;

namespace ProxyGuy;

public sealed class ProxyServerService
{
    private readonly TrafficSession _session;
    private readonly BodyStorage _bodies;
    private readonly ILogger<ProxyServerService> _log;
    private const int MaxBreakpointBodyBytes = 64 * 1024;
    private BodyCaptureOptions _captureOptions = new();
    private ProxyServer? _engine;
    private Run? _run;
    private bool _closing;
    private bool _starting;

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
        public string? TunnelStatus;
        public bool Mocked;
        public BodyTap? RequestTap;
        public BodyTap? ResponseTap;
        public Task? RequestCompletion;
        public byte[]? MaterializedRequest;
        public BodyCaptureOptions? RequestOptions;
    }

    private sealed class BodyTap : IDisposable
    {
        private readonly SessionEventArgs _args;
        private readonly BodyStorage.Capture _capture;
        private readonly bool _response;

        public BodyTap(SessionEventArgs args, BodyStorage.Capture capture, bool response)
        {
            _args = args;
            _capture = capture;
            _response = response;
            if (response) args.DataReceived += Append;
            else args.DataSent += Append;
        }

        private void Append(object? sender, DataEventArgs e) => _capture.Append(e.Buffer.AsSpan(e.Offset, e.Count));

        public ValueTask<CapturedBody> CompleteAsync(RequestInfo info, bool failed)
        {
            Detach();
            return _capture.CompleteAsync(info.Generation, info.Sequence, _response, failed);
        }

        private void Detach()
        {
            if (_response) _args.DataReceived -= Append;
            else _args.DataSent -= Append;
        }

        public void Dispose()
        {
            Detach();
            _capture.Dispose();
        }
    }

    public ProxyServerService(TrafficSession session, BodyStorage bodies, ILogger<ProxyServerService> log)
    {
        _session = session;
        _bodies = bodies;
        _log = log;
    }

    public BodyCaptureOptions CaptureOptions
    {
        get => Volatile.Read(ref _captureOptions);
        set
        {
            var options = value.Normalize();
            _bodies.SetMemoryQuota(options.MemoryCacheBytes);
            Volatile.Write(ref _captureOptions, options);
        }
    }

    public bool IsRunning => _engine != null;
    public bool IsSystemProxyEnabled { get; private set; }
    public int Port { get; private set; }
    public string? Warning { get; private set; }

    public void RecoverSystemProxy()
    {
        if (AppProfile.IsIsolated || IsRunning) return;
#if WINDOWS
        try
        {
            var status = WindowsProxyHelper.GetStatus();
            var result = WindowsProxyHelper.Recover();
            Warning = result switch
            {
                WindowsProxyLeaseResult.Restored => "Restored the previous Windows proxy configuration.",
                WindowsProxyLeaseResult.Conflict => "System proxy changed outside ProxyGuy; settings left untouched.",
                WindowsProxyLeaseResult.Busy => "Another ProxyGuy instance owns the Windows proxy; settings left untouched.",
                _ when status == WindowsProxyLeaseStatus.Pending => "Previous Windows proxy recovery completed.",
                _ => null
            };
        }
        catch (Exception ex)
        {
            Warning = "Windows proxy recovery is pending. Use Restore previous proxy in Settings or check Windows proxy settings.";
            _log.LogError(ex, "System proxy recovery failed.");
        }
#endif
    }

    // Start/Stop are called by the application lifecycle on the UI thread.
    public async Task StartAsync(int port, bool takeOverSystemProxy)
    {
        if (IsRunning || _starting || _closing) return;
        _starting = true;
        try { await StartCoreAsync(port, takeOverSystemProxy); }
        finally { _starting = false; }
    }

    private async Task StartCoreAsync(int port, bool takeOverSystemProxy)
    {
        Warning = null;
        var engine = new ProxyServer(userTrustRootCertificate: false, machineTrustRootCertificate: false,
            trustRootCertificateAsAdmin: false)
        {
            ReuseSocket = false,
            SupportedSslProtocols = SslProtocols.None,
            NetworkFailureRetryAttempts = 0,
            Enable100ContinueBehaviour = true,
            ExceptionFunc = error =>
            {
                if (AppProfile.IsIsolated) CrashLogger.Log("Titanium event failed", error);
                else _log.LogDebug("Titanium event failed: {Kind}", error.GetBaseException().GetType().Name);
            }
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
            engine.ServerCertificateValidationCallback += (_, e) =>
            {
                var errors = e.SslPolicyErrors;
                e.IsValid = errors == SslPolicyErrors.None ||
                    (errors == SslPolicyErrors.RemoteCertificateChainErrors &&
                    TlsOriginTrust.IsAccepted(errors, e.Certificate, e.Chain,
                        SslManager.Instance.GetOriginRoot(e.Session.HttpClient.Request.RequestUri.IdnHost)));
                if (!e.IsValid)
                    _log.LogWarning("HTTPS origin certificate rejected: {TlsPolicyErrors}", errors);
                return Task.CompletedTask;
            };
            var endpoint = new ExplicitProxyEndPoint(IPAddress.Loopback, port, canDecrypt);
            endpoint.BeforeTunnelConnectRequest += (sender, e) =>
            {
                var host = e.HttpClient.Request.RequestUri.IdnHost;
                var enabled = SslManager.Instance.ShouldDecrypt(host);
                var supported = !host.Contains(':');
                e.DecryptSsl = canDecrypt && supported && enabled;
                if (!run.Token.IsCancellationRequested && _session.BeginCapture() is { } generation)
                {
                    e.UserData = new Exchange(CreateRequest(e, generation), run)
                    {
                        TunnelStatus = e.DecryptSsl ? "CONNECT · TLS inspection enabled" :
                            !enabled ? "Tunnel (encrypted) · no matching SSL rule" :
                            !canDecrypt ? "Tunnel (encrypted) · local CA unavailable" :
                            "Tunnel (encrypted) · IPv6 decryption unsupported"
                    };
                }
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
                        IsActive = false, Status = tunnel.TunnelStatus!, StatusCode = response.StatusCode,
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
        if (takeOverSystemProxy && !AppProfile.IsIsolated)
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
        if (canDecrypt && !AppProfile.IsIsolated) PhpIntegrationManager.Instance.StartIntegration();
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
            if (!AppProfile.IsIsolated && WindowsProxyHelper.Disable() == WindowsProxyLeaseResult.Conflict)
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
            if (!AppProfile.IsIsolated) PhpIntegrationManager.Instance.StopIntegration();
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
            CapturedTimestamp = Stopwatch.GetTimestamp(),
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
            var initial = CreateRequest(args, generation);
            initial = initial with
            {
                RequestPayload = BodyStorage.ApplyPolicy(DescribeBody(initial.RequestHeaders,
                    request.HasBody || request.HttpVersion.Major > 1), CaptureOptions)
            };
            exchange = new Exchange(initial, run);
            if (_session.Publish(initial, run.Token)) args.UserData = exchange;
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
                MarkMocked(exchange);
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
                MarkMocked(exchange);
                return;
            }
        }

        var headers = exchange?.Info.RequestHeaders ?? (intercept ? CopyHeaders(request.Headers) : []);
        var metadata = exchange != null || intercept
            ? DescribeBody(headers, request.HasBody || request.HttpVersion.Major > 1) : default;
        byte[]? materialized = null;
        var options = CaptureOptions;
        // Inspecting a breakpoint before forwarding is the sole materializing path. Never wait
        // for a body whose framing isn't finite and unambiguous or a 100 Continue handshake.
        var breakpointSlot = intercept && request.HttpVersion.Major == 1 && !request.ExpectContinue &&
            !request.UpgradeToWebSocket && !args.EnableWinAuth &&
            metadata.DeclaredBytes is > 0 and <= MaxBreakpointBodyBytes &&
            metadata.ContentEncoding == null && BodyStorage.IsText(metadata) &&
            _bodies.TryReserveCaptureSlot(options.MaxInFlight);
        try
        {
            if (intercept)
            {
                string? editBody = null;
                if (breakpointSlot)
                {
                    try
                    {
                        materialized = await args.GetRequestBody(run.Token).ConfigureAwait(false);
                        if (materialized.LongLength != metadata.DeclaredBytes)
                            throw new IOException("Incomplete breakpoint request body.");
                        editBody = request.Encoding.GetString(materialized);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _log.LogDebug("Could not read the bounded breakpoint request: {Kind}", ex.GetBaseException().GetType().Name);
                        args.TerminateSession();
                        CancelBreakpoint(exchange);
                        return;
                    }
                }

                if (exchange != null)
                {
                    var paused = exchange.Info;
                    Publish(exchange, paused with { Revision = paused.Revision + 1, Status = "Paused" });
                }
                if (!await BreakpointManager.Instance.InterceptRequestAsync(args, run.Token, editBody, MaxBreakpointBodyBytes)
                    .ConfigureAwait(false))
                {
                    CancelBreakpoint(exchange);
                    return;
                }
                if (materialized != null)
                {
                    materialized = request.Body;
                    headers = CopyHeaders(request.Headers);
                    metadata = DescribeBody(headers, request.HasBody) with
                    {
                        State = materialized.Length == 0 ? BodyState.Empty : BodyState.Omitted,
                        DeclaredBytes = materialized.Length
                    };
                }
            }
        }
        finally
        {
            if (breakpointSlot) _bodies.ReleaseCaptureSlot();
        }

        if (exchange == null) return;
        var info = exchange.Info;
        options = CaptureOptions;
        metadata = GetTapMetadata(metadata, options, args, headers, request.HttpVersion, request.IsBodyRead && materialized == null);
        if (metadata.State == BodyState.Loading)
        {
            if (materialized != null)
            {
                exchange.MaterializedRequest = materialized;
                exchange.RequestOptions = options;
            }
            else
            {
                exchange.RequestTap = StartTap(args, exchange, ref metadata, options, response: false);
            }
        }
        if (metadata.State == BodyState.Empty) metadata = metadata with { StoredBytes = 0 };
        if (metadata != info.RequestPayload || intercept)
            Publish(exchange, info with
            {
                RequestHeaders = headers, RequestPayload = metadata, Status = "Pending", Revision = info.Revision + 1
            });
    }

    private void CancelBreakpoint(Exchange? exchange)
    {
        if (exchange == null) return;
        var info = exchange.Info;
        Publish(exchange, info with
        {
            Revision = info.Revision + 1, IsActive = false, Status = "Cancelled", CompletedAt = DateTime.UtcNow,
            RequestPayload = info.RequestPayload.State == BodyState.Loading
                ? info.RequestPayload with { State = BodyState.ReadError } : info.RequestPayload
        });
    }

    private void MarkMocked(Exchange? exchange)
    {
        if (exchange == null) return;
        exchange.Mocked = true;
        var info = exchange.Info;
        if (info.RequestPayload.State == BodyState.Loading)
            Publish(exchange, info with
            {
                RequestPayload = info.RequestPayload with { State = BodyState.Unsupported },
                Revision = info.Revision + 1
            });
    }

    private async Task OnResponse(SessionEventArgs args)
    {
        var responseStarted = DateTime.UtcNow;
        if (args.UserData is not Exchange exchange)
        {
            await ThrottleManager.Instance.DelayResponse().ConfigureAwait(false);
            return;
        }

        var ttfb = Stopwatch.GetElapsedTime(exchange.Start);
        StartRequestCompletion(exchange, args.HttpClient.Request.ExpectationFailed, failed: false);
        await ThrottleManager.Instance.DelayResponse().ConfigureAwait(false);
        if (exchange.Run.Token.IsCancellationRequested) return;

        lock (exchange)
        {
            var info = exchange.Info;
            if (!info.IsActive) return;
            var response = args.HttpClient.Response;
            var headers = CopyHeaders(response.Headers);
            var metadata = DescribeResponse(info, response, headers);
            var options = CaptureOptions;
            metadata = GetTapMetadata(metadata, options, args, headers, response.HttpVersion,
                response.IsBodyRead || !response.HasBody);
            if (metadata.State == BodyState.Loading)
                exchange.ResponseTap = StartTap(args, exchange, ref metadata, options, response: true);
            Publish(exchange, info with
            {
                Revision = info.Revision + 1, ResponseStartedAt = responseStarted, Ttfb = ttfb,
                StatusCode = response.StatusCode, ReasonPhrase = response.StatusDescription, ResponseProtocol = $"HTTP/{response.HttpVersion}",
                ResponseHeaders = headers, ResponsePayload = metadata
            });
        }
    }

    private void StartRequestCompletion(Exchange exchange, bool expectationFailed, bool failed)
    {
        if (exchange.RequestCompletion != null) return;
        var tap = exchange.RequestTap;
        var materialized = exchange.MaterializedRequest;
        exchange.RequestTap = null;
        exchange.MaterializedRequest = null;
        if (tap == null && materialized == null) return;
        exchange.RequestCompletion = CompleteAsync(exchange.Info);

        async Task CompleteAsync(RequestInfo original)
        {
            CapturedBody payload;
            if (expectationFailed || exchange.Run.Token.IsCancellationRequested)
            {
                tap?.Dispose();
                payload = original.RequestPayload with { State = BodyState.Unsupported };
            }
            else if (tap != null)
            {
                using (tap) payload = await tap.CompleteAsync(original, failed).ConfigureAwait(false);
            }
            else if (failed)
            {
                payload = original.RequestPayload with { State = BodyState.ReadError };
            }
            else
            {
                payload = await SaveMaterializedAsync(exchange, original, original.RequestPayload, materialized!,
                    exchange.RequestOptions!, response: false).ConfigureAwait(false);
            }

            lock (exchange)
            {
                var info = exchange.Info;
                if (!Publish(exchange, info with { RequestPayload = payload, Revision = info.Revision + 1 }))
                    _bodies.Release(payload);
            }
        }
    }

    private async Task OnFinished(SessionEventArgs args)
    {
        if (args.UserData is not Exchange exchange) return;
        var completedAt = DateTime.UtcNow;
        var duration = Stopwatch.GetElapsedTime(exchange.Start);
        var error = args.Exception?.GetBaseException();

        StartRequestCompletion(exchange, args.HttpClient.Request.ExpectationFailed, failed: error != null);
        if (exchange.RequestCompletion is { } requestCompletion) await requestCompletion.ConfigureAwait(false);

        var info = exchange.Info;
        var tap = exchange.ResponseTap;
        exchange.ResponseTap = null;
        using var responseTap = tap;
        if (!info.IsActive || exchange.Run.Token.IsCancellationRequested) return;
        var metadata = info.ResponsePayload;
        if (tap != null)
        {
            metadata = await tap.CompleteAsync(info, failed: error != null).ConfigureAwait(false);
        }
        else if (exchange.Mocked)
        {
            // Respond() locks a synthetic response: Titanium bypasses BeforeResponse and the body
            // event. The supplied byte[] is the exact payload only if there is no content coding.
            var response = args.HttpClient.Response;
            var headers = CopyHeaders(response.Headers);
            metadata = BodyStorage.ApplyPolicy(DescribeResponse(info, response, headers), CaptureOptions);
            if (metadata.State == BodyState.Loading)
            {
                if (error != null) metadata = metadata with { State = BodyState.ReadError };
                else if (!BodyStorage.IsIdentity(metadata.ContentEncoding)) metadata = metadata with { State = BodyState.Unsupported };
                else metadata = await SaveMaterializedAsync(exchange, info, metadata, response.Body,
                    CaptureOptions, response: true).ConfigureAwait(false);
            }
            info = info with
            {
                ResponseStartedAt = completedAt, Ttfb = duration, StatusCode = response.StatusCode,
                ReasonPhrase = response.StatusDescription, ResponseProtocol = $"HTTP/{response.HttpVersion}", ResponseHeaders = headers
            };
        }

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
        if (!Publish(exchange, info with
        {
            Revision = info.Revision + 1, IsActive = false, Status = status, Duration = duration, CompletedAt = completedAt,
            RequestPayload = info.RequestPayload.State == BodyState.Loading
                ? info.RequestPayload with { State = BodyState.ReadError } : info.RequestPayload,
            ResponsePayload = metadata
        }))
            _bodies.Release(metadata);
    }

    private async ValueTask<CapturedBody> SaveMaterializedAsync(Exchange exchange, RequestInfo info, CapturedBody metadata,
        byte[] bytes, BodyCaptureOptions options, bool response)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(exchange.Run.Token,
            _session.CaptureLifetime(info.Generation, info.Sequence));
        try
        {
            return await _bodies.SaveMaterializedAsync(info.Generation, info.Sequence, response, metadata, bytes,
                options, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return metadata with { State = BodyState.ReadError };
        }
    }

    private BodyTap? StartTap(SessionEventArgs args, Exchange exchange, ref CapturedBody metadata,
        BodyCaptureOptions options, bool response)
    {
        var info = exchange.Info;
        var capture = _bodies.StartCapture(ref metadata, options, exchange.Run.Token,
            _session.CaptureLifetime(info.Generation, info.Sequence));
        return capture == null ? null : new BodyTap(args, capture, response);
    }

    private static CapturedBody DescribeResponse(RequestInfo info, Response response,
        ImmutableArray<KeyValuePair<string, string>> headers)
    {
        if (info.Method == "HEAD" || response.StatusCode is < 200 or 204 or 205 or 304)
            return DescribeBody(headers, hasBody: false, explicitEmpty: false);
        return DescribeBody(headers, response.HasBody || response.ContentLength < 0);
    }

    private static CapturedBody GetTapMetadata(CapturedBody body, BodyCaptureOptions options, SessionEventArgs args,
        ImmutableArray<KeyValuePair<string, string>> headers, Version version, bool bodyNotExposed)
    {
        body = BodyStorage.ApplyPolicy(body, options);
        if (body.State != BodyState.Loading) return body;
        // The event is also raised by body decoders, NullWriter drains and raw WebSocket pipes.
        // Only the normal, untouched HTTP/1 path supplies an unambiguous forwarded payload.
        if (version.Major != 1 || bodyNotExposed || args.HttpClient.Request.UpgradeToWebSocket || args.EnableWinAuth)
            return body with { State = BodyState.Unsupported };
        var transferSeen = false;
        foreach (var header in headers)
        {
            if (!header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (transferSeen || !header.Value.AsSpan().Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase))
                return body with { State = BodyState.Unsupported };
            transferSeen = true;
        }
        return body;
    }

    private bool Publish(Exchange exchange, RequestInfo info)
    {
        exchange.Info = info;
        return _session.Publish(info, exchange.Run.Token);
    }

    private static CapturedBody DescribeBody(ImmutableArray<KeyValuePair<string, string>> headers, bool hasBody,
        bool explicitEmpty = true)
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
                if (long.TryParse(header.Value.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
                    declared = length;
            }
            else if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) type ??= header.Value;
            else if (header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                encoding = encoding == null ? header.Value : $"{encoding},{header.Value}";
            else if (header.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) transferEncoded = true;
        }
        if (lengthHeaders != 1 || transferEncoded) declared = null;
        var empty = explicitEmpty && declared == 0;
        return new CapturedBody
        {
            State = empty ? BodyState.Empty : hasBody ? BodyState.Omitted : BodyState.None,
            DeclaredBytes = hasBody ? declared : 0, StoredBytes = empty ? 0 : null,
            ContentType = type, ContentEncoding = encoding
        };
    }


    private static ImmutableArray<KeyValuePair<string, string>> CopyHeaders(IEnumerable<HttpHeader> headers)
    {
        var builder = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>();
        foreach (var header in headers) builder.Add(new(header.Name, header.Value));
        return builder.ToImmutable();
    }
}
