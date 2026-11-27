using System.Net;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

if (args is ["origin", var manifest]) await RunOrigin(manifest);
else if (args is ["manual-origin", var manualManifest]) await RunOrigin(manualManifest, manual: true);
else if (args is [var mode, var input, var publicProxyRoot, var port] && mode is "captured" or "opaque")
    await RunClient(mode, input, publicProxyRoot, int.Parse(port));
else throw new ArgumentException("Use origin|manual-origin <manifest> or captured|opaque <manifest> <ProxyGuy PEM> <proxy port>.");

static async Task RunOrigin(string manifest, bool manual = false)
{
    var now = DateTimeOffset.UtcNow;
    using var rootKey = RSA.Create(2048);
    var rootRequest = new CertificateRequest("CN=ProxyGuy TLS Smoke Origin Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
    using var root = rootRequest.CreateSelfSigned(now.AddDays(-7), now.AddDays(7));
    using var valid = CreateLeaf(root, "localhost", now.AddDays(-1), now.AddDays(1), includeLoopbackIp: true);
    using var expired = CreateLeaf(root, "localhost", now.AddDays(-5), now.AddDays(-4));
    using var wrongName = CreateLeaf(root, "unrelated.invalid", now.AddDays(-1), now.AddDays(1));
    var builder = WebApplication.CreateSlimBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        foreach (var leaf in new[] { valid, expired, wrongName })
            kestrel.Listen(IPAddress.Loopback, 0, listener =>
            {
                listener.Protocols = HttpProtocols.Http1;
                listener.UseHttps(leaf);
            });
        if (manual) kestrel.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http1);
    });
    await using var app = builder.Build();
    var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    var large = manual ? JsonSerializer.SerializeToUtf8Bytes(new { preview = "proxyguy-large-json", data = new string('a', 2 * 1024 * 1024) }, json) : [];
    app.Run(async context =>
    {
        var path = context.Request.Path.Value;
        if (manual)
        {
            switch (path)
            {
                case "/acceptance/large":
                    context.Response.ContentType = "application/json";
                    context.Response.ContentLength = large.Length;
                    await context.Response.Body.WriteAsync(large, context.RequestAborted);
                    return;
                case "/acceptance/error":
                    context.Response.StatusCode = 503;
                    break;
                case "/acceptance/empty":
                    context.Response.StatusCode = 204;
                    return;
                case "/acceptance/pending":
                    await Task.Delay(1200, context.RequestAborted);
                    break;
            }
        }
        using var read = new StreamReader(context.Request.Body);
        var text = await read.ReadToEndAsync(context.RequestAborted);
        context.Response.Headers.Append("X-TLS-Origin", "first");
        context.Response.Headers.Append("X-TLS-Origin", "second");
        var body = JsonSerializer.SerializeToUtf8Bytes(new OriginReply(context.Request.Method,
            context.Request.Headers["X-TLS-Client"].ToString(), text, context.Connection.Id), json);
        context.Response.ContentType = "application/json";
        if (manual && path == "/acceptance/gzip")
        {
            context.Response.Headers.ContentEncoding = "gzip";
            await using var gzip = new GZipStream(context.Response.Body, CompressionLevel.Fastest, leaveOpen: true);
            await gzip.WriteAsync(body, context.RequestAborted);
            return;
        }
        context.Response.ContentLength = body.Length;
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    });
    await app.StartAsync();
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
    var urls = addresses.Select(static address => new Uri(address)).ToArray();
    var ports = urls.Where(static address => address.Scheme == "https").Select(static address => address.Port).ToArray();
    var output = new OriginManifest(root.RawData, ports[0], ports[1], ports[2],
        urls.FirstOrDefault(static address => address.Scheme == "http")?.Port);
    if (manual)
    {
        await File.WriteAllBytesAsync(manifest + ".origin.cer", root.RawData);
        Console.WriteLine($"HTTP 127.0.0.1:{output.Http}; HTTPS localhost:{output.Valid}; origin public CA: {manifest}.origin.cer");
    }
    await File.WriteAllTextAsync(manifest + ".tmp", JsonSerializer.Serialize(output));
    File.Move(manifest + ".tmp", manifest);
    await app.WaitForShutdownAsync();
}

/// <summary>Creates a TLS server certificate signed by the fixture root.</summary>
/// <param name="issuer">Fixture root with its private key.</param>
/// <param name="name">DNS name to put in the certificate.</param>
/// <param name="start">Start of certificate validity.</param>
/// <param name="end">End of certificate validity.</param>
/// <param name="includeLoopbackIp">Whether to include the IPv4 loopback address.</param>
/// <returns>The server certificate with its private key.</returns>
static X509Certificate2 CreateLeaf(X509Certificate2 issuer, string name, DateTimeOffset start, DateTimeOffset end, bool includeLoopbackIp = false)
{
    using var key = RSA.Create(2048);
    var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var names = new SubjectAlternativeNameBuilder();
    names.AddDnsName(name);
    if (includeLoopbackIp) names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
    var serial = RandomNumberGenerator.GetBytes(16);
    serial[0] &= 0x7F;
    using var leaf = request.Create(issuer, start, end, serial);
    using var signed = leaf.CopyWithPrivateKey(key);
    if (!OperatingSystem.IsWindows()) return new X509Certificate2(signed);
    var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    var pkcs12 = signed.Export(X509ContentType.Pkcs12, password);
    try { return X509CertificateLoader.LoadPkcs12(pkcs12, password, X509KeyStorageFlags.UserKeySet); }
    finally { CryptographicOperations.ZeroMemory(pkcs12); }
}

/// <summary>Verifies loopback HTTPS using only per-client trust.</summary>
/// <param name="mode">Opaque tunnel or captured HTTPS scenario.</param>
/// <param name="manifest">Fixture manifest path.</param>
/// <param name="rootFile">Public ProxyGuy CA in PEM format.</param>
/// <param name="proxyPort">Loopback proxy port.</param>
/// <returns>A task that completes when all checks pass.</returns>
static async Task RunClient(string mode, string manifest, string rootFile, int proxyPort)
{
    var origin = JsonSerializer.Deserialize<OriginManifest>(await File.ReadAllTextAsync(manifest))!;
    using var originRoot = X509CertificateLoader.LoadCertificate(origin.Root);
    using var proxyRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(rootFile));
    Check(!proxyRoot.HasPrivateKey, "exported ProxyGuy certificate must not contain the private key");
    using var scoped = CreateClient(proxyPort, proxyRoot);
    using var passthrough = CreateClient(proxyPort, originRoot);
    if (mode == "opaque")
    {
        _ = await Exchange(passthrough, "localhost", origin.Valid, HttpMethod.Get, "/tls-disabled", "");
        Console.WriteLine("PASS: disabled rule forwards an encrypted CONNECT; origin trust used only by this client");
        return;
    }

    await ExpectRejected(passthrough, origin.Valid, "/tls-untrusted-client", requireTlsFailure: true);
    var post = await Exchange(scoped, "localhost", origin.Valid, HttpMethod.Post, "/tls-post", "{\"payload\":\"request-body\"}");
    var put = await Exchange(scoped, "localhost", origin.Valid, HttpMethod.Put, "/tls-put", "{\"payload\":\"put-body\"}");
    Check(post.Connection == put.Connection, "sequential POST and PUT should reuse upstream connection");
    await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Exchange(scoped, "localhost", origin.Valid, HttpMethod.Get, $"/tls-parallel-{i}", "")));
    _ = await Exchange(passthrough, "127.0.0.1", origin.Valid, HttpMethod.Get, "/tls-opaque-ip", "");
    await ExpectRejected(scoped, origin.Expired, "/tls-expired", requireTlsFailure: false);
    await ExpectRejected(scoped, origin.WrongName, "/tls-wrong-name", requireTlsFailure: false);
    Console.WriteLine($"PASS: selective capture path, client trust rejection, POST/PUT and reuse ({post.Connection}), eight concurrent requests, opaque IP, expired and hostname-mismatched origins");
}

static HttpClient CreateClient(int port, X509Certificate2 root)
{
    var policy = new X509ChainPolicy
    {
        TrustMode = X509ChainTrustMode.CustomRootTrust,
        RevocationMode = X509RevocationMode.NoCheck,
        DisableCertificateDownloads = true
    };
    policy.CustomTrustStore.Add(root);
    var handler = new SocketsHttpHandler
    {
        Proxy = new WebProxy(new Uri($"http://127.0.0.1:{port}")),
        AllowAutoRedirect = false,
        SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = policy }
    };
    return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
}

static async Task<OriginReply> Exchange(HttpClient client, string host, int port, HttpMethod method, string path, string text)
{
    using var request = new HttpRequestMessage(method, $"https://{host}:{port}{path}");
    request.Headers.Add("X-TLS-Client", "request-header");
    if (text.Length != 0) request.Content = new StringContent(text, Encoding.UTF8, "application/json");
    using var response = await client.SendAsync(request);
    response.EnsureSuccessStatusCode();
    Check(response.Headers.TryGetValues("X-TLS-Origin", out var values) && values.SequenceEqual(new[] { "first", "second" }), $"duplicate response headers for {path}");
    var reply = await response.Content.ReadFromJsonAsync<OriginReply>() ?? throw new InvalidDataException(path);
    Check(reply.Method == method.Method && reply.Header == "request-header" && reply.Text == text, $"method, header and payload forwarded for {path}");
    return reply;
}

static async Task ExpectRejected(HttpClient client, int port, string path, bool requireTlsFailure)
{
    try
    {
        using var response = await client.GetAsync($"https://localhost:{port}{path}");
        Check(!requireTlsFailure && (int)response.StatusCode >= 500, $"TLS attempt rejected for {path} (status {response.StatusCode})");
    }
    catch (HttpRequestException exception) when (!requireTlsFailure || exception.HttpRequestError == HttpRequestError.SecureConnectionError) { }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}

sealed record OriginManifest(byte[] Root, int Valid, int Expired, int WrongName, int? Http);
sealed record OriginReply(string Method, string Header, string Text, string Connection);
