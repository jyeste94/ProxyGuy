using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Models;

using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = budget.Token;
using var key = RSA.Create(2048);
var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
var san = new SubjectAlternativeNameBuilder();
san.AddDnsName("localhost");
request.CertificateExtensions.Add(san.Build());
using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
var pfx = generated.Export(X509ContentType.Pkcs12, password);
using var originCertificate = LoadServerCertificate(pfx, password);

var builder = WebApplication.CreateSlimBuilder([]);
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = 64 * 1024;
    server.Listen(IPAddress.Loopback, 0);
    server.Listen(IPAddress.Loopback, 0, listener =>
    {
        listener.Protocols = HttpProtocols.Http1AndHttp2;
        listener.UseHttps(originCertificate);
    });
});
await using var origin = builder.Build();
var streamsReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var connections = new ConcurrentBag<string>();
var releaseSse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var releaseCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
origin.UseWebSockets();
origin.MapGet("/get", () => "get-ok");
origin.MapPost("/echo", async (HttpRequest input) =>
{
    using var body = new StreamReader(input.Body, leaveOpen: true);
    return await body.ReadToEndAsync(token);
});
origin.MapGet("/large", async (HttpContext context) =>
{
    var block = new byte[16 * 1024];
    for (var i = 0; i < 16; i++)
        await context.Response.Body.WriteAsync(block, token);
});
origin.MapGet("/h2", async (HttpContext context) =>
{
    connections.Add(context.Connection.Id);
    if (connections.Count == 2) streamsReady.TrySetResult();
    await streamsReady.Task.WaitAsync(token);
    return context.Request.Protocol;
});
origin.MapGet("/sse", async (HttpContext context) =>
{
    context.Response.ContentType = "text/event-stream";
    await context.Response.WriteAsync("data: first\n\n", token);
    await context.Response.Body.FlushAsync(token);
    await releaseSse.Task.WaitAsync(token);
    await context.Response.WriteAsync("data: second\n\n", token);
});
origin.MapGet("/cancel", async () =>
{
    cancelEntered.TrySetResult();
    await releaseCancel.Task.WaitAsync(token);
    return "done";
});
origin.MapGet("/ws", async (HttpContext context) =>
{
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var bytes = new byte[64];
    var message = await socket.ReceiveAsync(bytes.AsMemory(), token);
    await socket.SendAsync(bytes.AsMemory(0, message.Count), message.MessageType, message.EndOfMessage, token);
    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
});
await origin.StartAsync(token);
var http = new Uri(origin.Urls.Single(url => url.StartsWith("http:")));
var https = new UriBuilder(origin.Urls.Single(url => url.StartsWith("https:"))) { Host = "localhost" }.Uri;

using var proxy = new ProxyServer("ProxyGuy loopback PoC", "ProxyGuy loopback PoC", false, false, false)
{
    EnableHttp2 = true,
    MaxBufferedBodyBytes = 64 * 1024,
    ForwardToUpstreamGateway = false
};
proxy.CertificateManager.SaveFakeCertificates = false;
proxy.CertificateManager.CreateRootCertificate(persistToFile: false);
using var proxyRoot = X509CertificateLoader.LoadCertificate(proxy.CertificateManager.RootCertificate!.RawData);
var inspect = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: true);
var opaque = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false);
var headerCount = 0;
var frames = new ConcurrentBag<string>();
var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
foreach (var endpoint in new[] { inspect, opaque })
    endpoint.BeforeTunnelConnectRequest += (_, args) =>
    {
        var target = args.HttpClient.Request.RequestUri;
        var fixtureTls = target.Host == https.Host && target.Port == https.Port;
        var fixtureWebSocket = endpoint == inspect && target.Host == http.Host && target.Port == http.Port;
        args.DenyConnect = !fixtureTls && !fixtureWebSocket;
        return Task.CompletedTask;
    };
proxy.ServerCertificateValidationCallback += (_, args) =>
{
    // Only the ephemeral fixture certificate, and never a hostname mismatch.
    args.IsValid = args.Certificate is not null &&
        (args.SslPolicyErrors & ~SslPolicyErrors.RemoteCertificateChainErrors) == 0 &&
        args.Certificate.GetRawCertData().AsSpan().SequenceEqual(originCertificate.RawData);
    return Task.CompletedTask;
};
proxy.BeforeRequest += (_, args) =>
{
    var target = args.HttpClient.Request.RequestUri;
    if (!((target.Host == http.Host && target.Port == http.Port) ||
          (target.Host == https.Host && target.Port == https.Port)))
    {
        args.GenericResponse("Outside loopback fixture", HttpStatusCode.Forbidden);
        return Task.CompletedTask;
    }
    if (args.HttpClient.Request.Headers.GetFirstHeader("X-ProxyGuy-PoC")?.Value == "fixture")
        Interlocked.Increment(ref headerCount);
    if (args.HttpClient.Request.UpgradeToWebSocket)
        args.BeforeWebSocketFrame += (_, frame) =>
        {
            if (frame.IsFinal && frame.Data.AsSpan().SequenceEqual("message"u8))
                frames.Add(frame.Direction.ToString());
            return Task.CompletedTask;
        };
    return Task.CompletedTask;
};
proxy.OnResponseBodyWrite += (_, args) =>
{
    if (args.BodyBytes.AsSpan().IndexOf("data: first"u8) >= 0)
        firstChunk.TrySetResult();
    return Task.CompletedTask;
};
proxy.AddEndPoint(inspect);
proxy.AddEndPoint(opaque);
proxy.Start();

using var client = CreateClient(inspect.Port, proxyRoot);
using var tunnel = CreateClient(opaque.Port, originCertificate);
using var process = Process.GetCurrentProcess();
var uptime = Stopwatch.StartNew();
var cpu = process.TotalProcessorTime;
var allocated = GC.GetTotalAllocatedBytes(precise: true);
client.DefaultRequestHeaders.Add("X-ProxyGuy-PoC", "fixture");
Check(await client.GetStringAsync(new Uri(http, "/get"), token) == "get-ok", "HTTP/1 GET");
using var post = await client.PostAsync(new Uri(http, "/echo"), new StringContent("fiction"), token);
Check(await post.Content.ReadAsStringAsync(token) == "fiction", "HTTP/1 POST");
Check(await client.GetStringAsync(new Uri(https, "/get"), token) == "get-ok", "authorized HTTPS");
var beforeOpaque = Volatile.Read(ref headerCount);
tunnel.DefaultRequestHeaders.Add("X-ProxyGuy-PoC", "fixture");
Check(await tunnel.GetStringAsync(new Uri(https, "/get"), token) == "get-ok" &&
    Volatile.Read(ref headerCount) == beforeOpaque, "opaque CONNECT without HTTP event");

var h2 = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
{
    using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(https, "/h2"))
    {
        Version = HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionExact
    };
    using var response = await client.SendAsync(message, token);
    return (response.Version, Protocol: await response.Content.ReadAsStringAsync(token));
}));
Check(h2.All(result => result.Version == HttpVersion.Version20 && result.Protocol == "HTTP/2") &&
    connections.Distinct().Count() == 1, "ALPN h2 both legs and two concurrent streams on one origin connection");

using var events = await client.GetAsync(new Uri(http, "/sse"), HttpCompletionOption.ResponseHeadersRead, token);
using var reader = new StreamReader(await events.Content.ReadAsStreamAsync(token));
Check(await reader.ReadLineAsync(token) == "data: first", "SSE flush reaches client before completion");
Check(firstChunk.Task.IsCompletedSuccessfully, "SSE body-write event before completion");
releaseSse.TrySetResult();
Check((await reader.ReadToEndAsync(token)).Contains("data: second", StringComparison.Ordinal), "SSE completes");
using var ws = new ClientWebSocket();
ws.Options.Proxy = new WebProxy(IPAddress.Loopback.ToString(), inspect.Port);
await ws.ConnectAsync(new UriBuilder(http) { Scheme = "ws", Path = "/ws" }.Uri, token);
await ws.SendAsync("message"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
var buffer = new byte[64];
var received = await ws.ReceiveAsync(buffer.AsMemory(), token);
Check(Encoding.UTF8.GetString(buffer, 0, received.Count) == "message", "WebSocket echo");
Check((await ws.ReceiveAsync(buffer.AsMemory(), token)).MessageType == WebSocketMessageType.Close, "WebSocket close");
await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", token);
Check(frames.Distinct().Count() == 2, "WebSocket text frames captured in both directions");
Check(Volatile.Read(ref headerCount) >= 5, "request header capture including HTTP/2");
using var large = await client.GetAsync(new Uri(http, "/large"), HttpCompletionOption.ResponseHeadersRead, token);
await using var stream = await large.Content.ReadAsStreamAsync(token);
var size = 0;
var chunk = new byte[8192];
while (await stream.ReadAsync(chunk, token) is var read && read > 0)
    size += read;
Check(size == 256 * 1024, "streamed response exceeds whole-body buffer limit without truncation");
using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
var pending = client.GetStringAsync(new Uri(http, "/cancel"), cancelled.Token);
await cancelEntered.Task.WaitAsync(token);
await cancelled.CancelAsync();
try
{
    await pending;
    throw new InvalidOperationException("Pending request completed without cancellation.");
}
catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
finally { releaseCancel.TrySetResult(); }
Console.WriteLine("PASS: client cancels a request after it reaches the origin");

var rtt = new double[100];
var elapsed = Stopwatch.StartNew();
for (var i = 0; i < rtt.Length; i++)
{
    var start = Stopwatch.GetTimestamp();
    CheckResponse(await client.GetStringAsync(new Uri(http, "/get"), token));
    rtt[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}
Array.Sort(rtt);
Console.WriteLine($"Sequential HTTP/1: {rtt.Length / elapsed.Elapsed.TotalSeconds:F0} requests/s, " +
    $"RTT p50/p95/p99 {rtt[49]:F2}/{rtt[94]:F2}/{rtt[98]:F2} ms (n={rtt.Length})");
Console.WriteLine($"Whole fixture: {uptime.Elapsed.TotalMilliseconds:F0} ms, CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds:F0} ms, " +
    $"working set {process.WorkingSet64 / 1048576d:F1} MiB, allocated {(GC.GetTotalAllocatedBytes(true) - allocated) / 1048576d:F1} MiB");
proxy.Stop();
await origin.StopAsync(token);

/// <summary>Loads the fixture server key for Schannel and wipes the temporary PKCS#12 bytes.</summary>
/// <param name="pfx">Encoded certificate and key.</param>
/// <param name="password">Ephemeral import password.</param>
/// <returns>A disposable server certificate.</returns>
static X509Certificate2 LoadServerCertificate(byte[] pfx, string password)
{
    try { return X509CertificateLoader.LoadPkcs12(pfx, password, X509KeyStorageFlags.UserKeySet); }
    finally { CryptographicOperations.ZeroMemory(pfx); }
}

/// <summary>Creates a loopback test client that trusts only its designated test certificate.</summary>
/// <param name="port">Port of the explicit proxy listener.</param>
/// <param name="root">Designated trust anchor.</param>
/// <returns>An HTTP client for the fixture.</returns>
static HttpClient CreateClient(int port, X509Certificate2 root)
{
    var chain = new X509ChainPolicy
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck,
        DisableCertificateDownloads = true
    };
    chain.CustomTrustStore.Add(root);
    return new HttpClient(new SocketsHttpHandler
    {
        Proxy = new WebProxy(IPAddress.Loopback.ToString(), port),
        AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = chain }
    });
}

/// <summary>Reports a verified case or fails the experiment.</summary>
/// <param name="passed">Result observed by the test.</param>
/// <param name="name">Case to report.</param>
static void Check(bool passed, string name)
{
    if (!passed) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS: {name}");
}

/// <summary>Checks that a measured HTTP response contains the expected fixture payload.</summary>
/// <param name="response">Body returned by the measured request.</param>
static void CheckResponse(string response)
{
    if (response != "get-ok") throw new InvalidOperationException("Unexpected benchmark response.");
}
