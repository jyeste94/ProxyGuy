using System.Buffers;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyGuy.Helpers;
using ProxyGuy.Models;

namespace ProxyGuy.ViewModels;

public partial class RequestComposerViewModel : ObservableObject
{
    private const int PreviewLimit = 64 * 1024;
    private const int HistoryLimit = 20;
    private const int CurlLimit = 1024 * 1024;
    private const int CurlHeaderLimit = 200;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly string[] DefaultMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];
    private static readonly HashSet<string> ManagedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Length", "Connection", "Proxy-Connection", "Keep-Alive", "Transfer-Encoding",
        "TE", "Trailer", "Upgrade", "HTTP2-Settings", "Proxy-Authenticate", "Proxy-Authorization",
        "Accept-Encoding"
    };
    private static readonly HashSet<string> OriginalBodyHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Encoding", "Content-MD5", "Content-Digest", "Digest", "Repr-Digest"
    };
    private static readonly HashSet<string> ContentHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Allow", "Content-Disposition", "Content-Language", "Content-Location", "Content-Range",
        "Content-Type", "Expires", "Last-Modified", "Content-Encoding", "Content-MD5", "Content-Digest"
    };
    private static readonly ObservableCollection<string> RecentSends = new();
    private static readonly ReadOnlyObservableCollection<string> ReadOnlyRecentSends = new(RecentSends);
    private readonly int? _proxyPort;
    private CancellationTokenSource? _sendCancellation;
    private RequestInfo? _originalRequest;

    public RequestComposerViewModel(int? proxyPort = null)
    {
        if (proxyPort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(proxyPort));
        _proxyPort = proxyPort;
    }

    public ObservableCollection<HeaderEntry> Headers { get; } = new();
    public ObservableCollection<string> MethodOptions { get; } = new(DefaultMethods);
    public ReadOnlyObservableCollection<string> History => ReadOnlyRecentSends;
    public string ConnectionDescription => _proxyPort is int port
        ? $"Proxy local: 127.0.0.1:{port}. Se usa la validación TLS del sistema."
        : "Conexión directa, sin proxy. Se usa la validación TLS del sistema.";
    public bool CanSend => IsAuthorized && !IsSending;
    public bool CanEdit => !IsSending;

    [ObservableProperty]
    private string url = "";

    [ObservableProperty]
    private string method = "GET";

    [ObservableProperty]
    private string body = "";

    [ObservableProperty]
    private bool includeBody;

    [ObservableProperty]
    private string bodyWarning = "";

    [ObservableProperty]
    private string responsePreview = "";

    [ObservableProperty]
    private string previewNote = "";

    [ObservableProperty]
    private string statusMessage = "";

    [ObservableProperty]
    private string curlText = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    private bool isAuthorized;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool isSending;

    partial void OnUrlChanged(string value) => IsAuthorized = false;
    partial void OnMethodChanged(string value) => IsAuthorized = false;

    partial void OnBodyChanged(string value)
    {
        if (_originalRequest != null)
        {
            _originalRequest = null;
            for (var i = Headers.Count - 1; i >= 0; i--)
                if (OriginalBodyHeaders.Contains(CleanHeaderName(Headers[i]))) Headers.RemoveAt(i);
            BodyWarning = "Se enviará el cuerpo de texto editado, no los bytes originales.";
        }
        if (!string.IsNullOrEmpty(value))
            IncludeBody = true;
    }

    public async Task LoadFromRequestAsync(RequestInfo info, CancellationToken cancellationToken = default)
    {
        var payload = info.RequestPayload;
        var text = "";
        var warning = "";
        var includeBody = false;
        RequestInfo? originalRequest = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = RequestReplay.OpenCompleteBody(info);
            if (source != null)
            {
                includeBody = true;
                originalRequest = info;
                if (BodyStorage.IsText(payload))
                {
                    try
                    {
                        var preview = await BodyStorage.LoadTextPreviewAsync(payload, cancellationToken);
                        if (!preview.IsTruncated && !preview.Text.Contains('\uFFFD') && !HasBinaryControls(preview.Text))
                            text = preview.Text;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
                    {
                        // The editor can be unavailable while its retained original is still replayable.
                    }
                }
                if (text.Length == 0 && payload.StoredBytes > 0)
                    warning = "La vista de texto no está disponible. Se reutilizarán los bytes originales sin cambios.";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            warning = "No se puede reutilizar el cuerpo original. Revise el borrador antes de enviarlo.";
        }

        cancellationToken.ThrowIfCancellationRequested();
        var headers = new List<HeaderEntry>(info.RequestHeaders.Length);
        foreach (var header in info.RequestHeaders)
            headers.Add(new HeaderEntry { Key = header.Key, Value = header.Value });

        if (includeBody && !string.IsNullOrWhiteSpace(payload.ContentType) && !HasHeader(headers, "Content-Type"))
            headers.Add(new HeaderEntry { Key = "Content-Type", Value = payload.ContentType });

        if (includeBody && payload.ContentEncoding is { Length: > 0 } encoding && !HasHeader(headers, "Content-Encoding"))
            headers.Add(new HeaderEntry { Key = "Content-Encoding", Value = encoding });
        var removed = RemoveManagedHeaders(headers, keepOriginalBody: includeBody);
        if (payload.HasBody && !includeBody)
            removed += headers.RemoveAll(header => ContentHeaders.Contains(header.Key));

        LoadDraft(info.Url, info.Method, text, includeBody, headers, warning, removed);
        _originalRequest = originalRequest;
    }

    [RelayCommand]
    private void AddHeader() => Headers.Add(new HeaderEntry());

    [RelayCommand]
    private void RemoveHeader(HeaderEntry? entry)
    {
        if (entry is not null)
            Headers.Remove(entry);
    }

    [RelayCommand]
    internal void CancelSend() => _sendCancellation?.Cancel();

    [RelayCommand]
    private void ClearHistory() => RecentSends.Clear();

    [RelayCommand]
    private void ImportCurl()
    {
        try
        {
            var (target, verb, text, hasBody, headers) = ParseCurl(CurlText);
            var removed = RemoveManagedHeaders(headers);
            LoadDraft(target, verb, text, hasBody, headers, "", removed);
            CurlText = "";
            StatusMessage = $"cURL importado. No se envió ninguna solicitud. {StatusMessage}".TrimEnd();
        }
        catch (DraftException ex)
        {
            StatusMessage = ex.Message;
        }
    }

    private void LoadDraft(string target, string verb, string text, bool hasBody, List<HeaderEntry> headers,
        string warning, int removed)
    {
        _originalRequest = null;
        Url = target;
        if (!MethodOptions.Contains(verb))
            MethodOptions.Add(verb);
        Method = verb;
        Body = text;
        IncludeBody = hasBody;
        BodyWarning = warning;
        Headers.Clear();
        foreach (var header in headers)
            Headers.Add(header);
        IsAuthorized = false;
        ResponsePreview = "";
        PreviewNote = "";
        StatusMessage = removed > 0 ? $"Se omitieron {removed} cabeceras de transporte o del cuerpo original." : "";
    }

    internal async Task SendAsync(Func<string, Task<bool>> confirmAsync)
    {
        if (!CanSend)
            return;

        using var cancellation = new CancellationTokenSource();
        _sendCancellation = cancellation;
        IsSending = true;
        var origin = "";
        var verb = "";
        var startedAt = 0L;
        var started = false;
        TimeSpan? headersElapsed = null;
        var result = "";

        try
        {
            var target = ParseTarget(Url);
            verb = Method ?? "";
            if (!IsToken(verb))
                throw new DraftException("El método HTTP no es válido.");

            using var request = new HttpRequestMessage(new HttpMethod(verb), target);
            var omitted = ApplyDraft(request);
            origin = target.GetLeftPart(UriPartial.Authority);

            var warning = BodyWarning;
            if (verb is not ("GET" or "HEAD" or "OPTIONS") || IncludeBody || warning.Length > 0)
            {
                var confirmation = $"¿Enviar {verb} a {origin}? La solicitud puede cambiar el estado del servidor.";
                if (warning.Length > 0)
                    confirmation += $"\n\n{warning}";
                if (!await confirmAsync(confirmation))
                {
                    StatusMessage = "Envío no confirmado.";
                    return;
                }
            }
            cancellation.Token.ThrowIfCancellationRequested();

            ResponsePreview = "";
            PreviewNote = "";
            StatusMessage = "Enviando…";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
            deadline.CancelAfter(RequestTimeout);
            using var handler = new HttpClientHandler
            {
                UseProxy = _proxyPort.HasValue,
                Proxy = _proxyPort is int port ? new WebProxy("127.0.0.1", port) : null,
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

            startedAt = Stopwatch.GetTimestamp();
            started = true;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            headersElapsed = Stopwatch.GetElapsedTime(startedAt);
            result = $"HTTP {(int)response.StatusCode}";
            (ResponsePreview, PreviewNote) = await ReadPreviewAsync(response.Content, deadline.Token);
            StatusMessage = $"{result} · {FormatTimings(headersElapsed, Stopwatch.GetElapsedTime(startedAt))}";
            if ((int)response.StatusCode is 300 or 301 or 302 or 303 or 307 or 308)
                StatusMessage += " · redirección no seguida";
            if (omitted > 0)
                StatusMessage += $" · {omitted} cabeceras gestionadas por el cliente no reenviadas";
        }
        catch (OperationCanceledException)
        {
            var failure = cancellation.IsCancellationRequested ? "Envío cancelado" : "Tiempo de espera agotado";
            result = headersElapsed.HasValue ? $"{result} · {failure} durante la vista previa" : failure;
            StatusMessage = started ? $"{result} · {FormatTimings(headersElapsed, Stopwatch.GetElapsedTime(startedAt))}" : result;
        }
        catch (DraftException ex)
        {
            StatusMessage = ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            result = ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                ? "Error TLS. Comprueba que el certificado y la cadena sean de confianza para el sistema."
                : headersElapsed.HasValue ? $"{result} · Error al leer la vista previa" : "No se pudo conectar con el destino";
            StatusMessage = started ? $"{result} · {FormatTimings(headersElapsed, Stopwatch.GetElapsedTime(startedAt))}" : result;
        }
        finally
        {
            if (started)
            {
                RecentSends.Insert(0, $"{DateTime.Now:t} · {verb} {origin} · {result} · {FormatTimings(headersElapsed, Stopwatch.GetElapsedTime(startedAt))}");
                if (RecentSends.Count > HistoryLimit)
                    RecentSends.RemoveAt(HistoryLimit);
            }
            _sendCancellation = null;
            IsSending = false;
        }
    }

    private int ApplyDraft(HttpRequestMessage request)
    {
        var connectionHeaders = GetConnectionHeaders(Headers);
        var original = IncludeBody ? _originalRequest : null;
        if (original != null)
        {
            try
            {
                request.Content = new StreamContent(RequestReplay.OpenCompleteBody(original)!);
            }
            catch (InvalidOperationException ex) { throw new DraftException(ex.Message); }
        }
        else if (IncludeBody)
        {
            string? charset = null;
            if (connectionHeaders?.Contains("Content-Type") != true)
            {
                foreach (var header in Headers)
                {
                    if (!CleanHeaderName(header).Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!MediaTypeHeaderValue.TryParse(header.Value, out var media))
                        throw new DraftException("La cabecera Content-Type no es válida.");
                    charset = media.CharSet;
                    break;
                }
            }

            try
            {
                request.Content = new ByteArrayContent(GetEncoding(charset).GetBytes(Body ?? ""));
            }
            catch (ArgumentException)
            {
                throw new DraftException("El charset de Content-Type no está disponible o no puede representar el cuerpo.");
            }
        }

        var removed = 0;
        foreach (var header in Headers)
        {
            var name = CleanHeaderName(header);
            if (IsManagedHeader(name, connectionHeaders, keepOriginalBody: original != null))
            {
                removed++;
                continue;
            }

            var value = header.Value ?? "";
            if (name.Length == 0 && value.Length == 0)
                continue;
            if (!IsToken(name))
                throw new DraftException("Hay una cabecera con un nombre HTTP no válido.");
            if (HasBinaryControls(value, allowLineBreaks: false))
                throw new DraftException($"Valor no válido para la cabecera {name}.");

            try
            {
                if (ContentHeaders.Contains(name))
                {
                    request.Content ??= new ByteArrayContent(Array.Empty<byte>());
                    request.Content.Headers.Add(name, value);
                }
                else
                    request.Headers.Add(name, value);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                throw new DraftException($"Valor no válido para la cabecera {name}.");
            }
        }

        if (original is not null)
        {
            var encoding = original.RequestPayload.ContentEncoding ?? "";
            var expected = encoding.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (!request.Content!.Headers.ContentEncoding.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase))
                throw new DraftException("La cabecera Content-Encoding ya no coincide con los bytes originales. Edite el cuerpo antes de enviarlos.");
        }

        if (IncludeBody && original == null && request.Content!.Headers.ContentType is null)
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(LooksLikeJson(Body ?? "") ? "application/json" : "text/plain") { CharSet = "utf-8" };

        return removed;
    }

    private static async Task<(string Text, string Note)> ReadPreviewAsync(HttpContent content, CancellationToken token)
    {
        var length = content.Headers.ContentLength;
        if (length == 0)
            return ("", "La respuesta no contiene un cuerpo.");

        var type = content.Headers.ContentType;
        if (!BodyStorage.IsText(new CapturedBody { ContentType = type?.MediaType }) ||
            content.Headers.ContentEncoding.Any(value => !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            return ("", "La vista previa solo muestra texto; el cuerpo binario o codificado no se descargó completo.");

        var encoding = GetPreviewEncoding(type?.CharSet);
        if (encoding is null)
            return ("", "No se pudo mostrar el cuerpo: charset no compatible.");

        var capacity = length is > 0 and <= PreviewLimit ? (int)length.Value : PreviewLimit + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            await using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var read = await stream.ReadAtLeastAsync(buffer.AsMemory(0, capacity), capacity, false, token).ConfigureAwait(false);
            if (read == 0)
                return ("", "La respuesta no contiene un cuerpo.");

            var truncated = read > PreviewLimit;
            try
            {
                var text = DecodePreview(buffer, Math.Min(read, PreviewLimit), encoding, truncated);
                return HasBinaryControls(text)
                    ? ("", "El cuerpo no se pudo interpretar como texto.")
                    : (text, truncated ? "Vista previa limitada a los primeros 64 KiB." : "");
            }
            catch (DecoderFallbackException)
            {
                return ("", "El cuerpo no se pudo interpretar como texto.");
            }
        }
        finally
        {
            buffer.AsSpan(0, capacity).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Encoding? GetPreviewEncoding(string? charset)
    {
        try { return GetEncoding(charset); }
        catch (ArgumentException) { return null; }
    }

    private static Encoding GetEncoding(string? charset) => string.IsNullOrWhiteSpace(charset)
        ? Utf8
        : Encoding.GetEncoding(charset.Trim('"'), EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private static string DecodePreview(byte[] bytes, int count, Encoding encoding, bool truncated)
    {
        var source = bytes.AsSpan(0, count);
        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        ReadOnlySpan<byte> utf16LittleBom = [0xFF, 0xFE];
        ReadOnlySpan<byte> utf16BigBom = [0xFE, 0xFF];
        ReadOnlySpan<byte> utf32LittleBom = [0xFF, 0xFE, 0x00, 0x00];
        ReadOnlySpan<byte> utf32BigBom = [0x00, 0x00, 0xFE, 0xFF];
        if (source.StartsWith(utf8Bom))
        {
            encoding = Utf8;
            source = source[3..];
        }
        else if (source.StartsWith(utf32LittleBom) || source.StartsWith(utf32BigBom))
        {
            encoding = new UTF32Encoding(bigEndian: source[0] == 0, byteOrderMark: false, throwOnInvalidCharacters: true);
            source = source[4..];
        }
        else if (source.StartsWith(utf16LittleBom) || source.StartsWith(utf16BigBom))
        {
            encoding = new UnicodeEncoding(bigEndian: source[0] == 0xFE, byteOrderMark: false, throwOnInvalidBytes: true);
            source = source[2..];
        }

        if (!truncated)
            return encoding.GetString(source);

        // A truncated preview can end in the middle of a multibyte character.
        var decoder = encoding.GetDecoder();
        var length = decoder.GetCharCount(source, flush: false);
        return string.Create(length, (decoder, bytes, count: source.Length, offset: count - source.Length),
            static (chars, state) => state.decoder.GetChars(state.bytes.AsSpan(state.offset, state.count), chars, flush: false));
    }

    private static int RemoveManagedHeaders(List<HeaderEntry> headers, bool keepOriginalBody = false)
    {
        var connectionHeaders = GetConnectionHeaders(headers);
        return headers.RemoveAll(header => IsManagedHeader(CleanHeaderName(header), connectionHeaders, keepOriginalBody));
    }

    private static HashSet<string>? GetConnectionHeaders(IEnumerable<HeaderEntry> headers)
    {
        HashSet<string>? names = null;
        foreach (var header in headers)
        {
            var name = CleanHeaderName(header);
            if ((!name.Equals("Connection", StringComparison.OrdinalIgnoreCase) &&
                 !name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase)) || header.Value is null)
                continue;

            names ??= new(StringComparer.OrdinalIgnoreCase);
            foreach (var token in header.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                names.Add(token);
        }

        return names;
    }

    private static bool IsManagedHeader(string name, HashSet<string>? connectionHeaders, bool keepOriginalBody) =>
        ManagedHeaders.Contains(name) || connectionHeaders?.Contains(name) == true ||
        (!keepOriginalBody && OriginalBodyHeaders.Contains(name));

    private static string CleanHeaderName(HeaderEntry header) =>
        (header.Key ?? "").Trim(' ', '\t');

    private static bool HasHeader(List<HeaderEntry> headers, string name) =>
        headers.Exists(header => CleanHeaderName(header).Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool HasBinaryControls(string text, bool allowLineBreaks = true)
    {
        foreach (var c in text)
            if (char.IsControl(c) && c != '\t' && !(allowLineBreaks && c is ('\r' or '\n')))
                return true;
        return false;
    }

    private static bool IsToken(string value)
    {
        if (value.Length == 0)
            return false;
        foreach (var c in value)
            if (!char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                return false;
        return true;
    }

    private static Uri ParseTarget(string? value)
    {
        if (value is null ||
            (!value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
             !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
            value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var target) || target.Host.Length == 0)
            throw new DraftException("Introduce una URL HTTP(S) absoluta.");
        if (target.UserInfo.Length > 0)
            throw new DraftException("No incluyas credenciales en la URL. Usa una cabecera Authorization.");
        return target;
    }

    private static bool LooksLikeJson(string value)
    {
        var text = value.AsSpan().TrimStart();
        return !text.IsEmpty && text[0] is '{' or '[';
    }

    private static string FormatTimings(TimeSpan? headers, TimeSpan elapsed) => headers is { } value
        ? $"cabeceras: {value.TotalMilliseconds:0} ms · hasta vista previa: {elapsed.TotalMilliseconds:0} ms"
        : $"transcurrido: {elapsed.TotalMilliseconds:0} ms";

    private static (string Url, string Method, string Body, bool IncludeBody, List<HeaderEntry> Headers) ParseCurl(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > CurlLimit)
            throw new DraftException("Pega un comando cURL de hasta 1 MiB.");

        var tokens = TokenizeCurl(input.Trim());
        if (tokens.Count == 0 || tokens[0] is not ("curl" or "curl.exe"))
            throw new DraftException("El texto debe empezar por curl o curl.exe.");

        string? target = null;
        string? verb = null;
        string? data = null;
        var head = false;
        var json = false;
        var headers = new List<HeaderEntry>();
        for (var i = 1; i < tokens.Count; i++)
        {
            var option = tokens[i];
            string? inline = null;
            if (option.StartsWith("--", StringComparison.Ordinal) && option.IndexOf('=') is > 2 and var equals)
            {
                inline = option[(equals + 1)..];
                option = option[..equals];
            }

            string Value()
            {
                if (inline is not null)
                    return inline;
                if (++i == tokens.Count)
                    throw new DraftException("Falta un valor en el comando cURL.");
                return tokens[i];
            }

            switch (option)
            {
                case "-X":
                case "--request":
                    if (verb is not null)
                        throw new DraftException("Indica un solo método HTTP.");
                    verb = Value();
                    if (!IsToken(verb))
                        throw new DraftException("El método HTTP de cURL no es válido.");
                    break;
                case "-I":
                case "--head" when inline is null:
                    head = true;
                    break;
                case "-H":
                case "--header":
                    if (headers.Count == CurlHeaderLimit)
                        throw new DraftException($"Se admiten hasta {CurlHeaderLimit} cabeceras por importación.");
                    var header = Value();
                    var colon = header.IndexOf(':');
                    if (colon <= 0 || header[0] == '@')
                        throw new DraftException("Usa cabeceras cURL en formato «Nombre: valor», no archivos.");
                    var name = header[..colon].Trim(' ', '\t');
                    var value = header[(colon + 1)..].Trim(' ', '\t');
                    if (value.Length == 0)
                        throw new DraftException("La importación no admite supresión de cabeceras con «Nombre:».");
                    if (!IsToken(name) || HasBinaryControls(value, allowLineBreaks: false))
                        throw new DraftException("El comando cURL contiene una cabecera no válida.");
                    headers.Add(new HeaderEntry { Key = name, Value = value });
                    break;
                case "-d":
                case "--data":
                case "--data-raw":
                case "--data-binary":
                case "--json":
                    if (data is not null)
                        throw new DraftException("Se admite un solo argumento de datos. Combina el texto antes de importar.");
                    data = Value();
                    if (option != "--data-raw" && data.StartsWith('@'))
                        throw new DraftException("La importación cURL no lee archivos ni stdin. Pega el contenido como texto.");
                    json = option == "--json";
                    break;
                case "--url":
                    if (target is not null)
                        throw new DraftException("Se admite una sola URL por importación.");
                    target = Value();
                    break;
                default:
                    if (option.StartsWith('-'))
                        throw new DraftException("Opción cURL no admitida. Usa URL, -X, -H, -d, --data-raw, --data-binary, --json o -I.");
                    if (target is not null)
                        throw new DraftException("Se admite una sola URL por importación.");
                    target = option;
                    break;
            }
        }

        ParseTarget(target);
        if (head && (data is not null || (verb is not null && verb != "HEAD")))
            throw new DraftException("La opción HEAD no se puede combinar con datos u otro método.");
        if (data is not null && !HasHeader(headers, "Content-Type"))
            headers.Add(new HeaderEntry { Key = "Content-Type", Value = json ? "application/json" : "application/x-www-form-urlencoded" });
        if (json && !HasHeader(headers, "Accept"))
            headers.Add(new HeaderEntry { Key = "Accept", Value = "application/json" });
        return (target!, verb ?? (head ? "HEAD" : data is null ? "GET" : "POST"), data ?? "", data is not null, headers);
    }

    private static List<string> TokenizeCurl(string input)
    {
        if (input.Contains('\0'))
            throw new DraftException("El comando cURL contiene un carácter nulo.");

        var tokens = new List<string>();
        var token = new StringBuilder();
        var quote = '\0';
        var inToken = false;
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (c == quote)
            {
                quote = '\0';
                continue;
            }
            if (quote == '\0' && char.IsWhiteSpace(c))
            {
                if (c is '\r' or '\n')
                    throw new DraftException("Pega un único comando cURL. Usa «\\» para continuar en otra línea.");
                if (inToken)
                {
                    tokens.Add(token.ToString());
                    token.Clear();
                    inToken = false;
                }
                continue;
            }
            if (quote == '\0' && c is ('\'' or '"'))
            {
                quote = c;
                inToken = true;
                continue;
            }
            if (quote != '\'' && c == '\\')
            {
                if (i + 1 == input.Length)
                    throw new DraftException("El comando cURL termina con un escape incompleto.");
                var next = input[i + 1];
                if (next == '\n' || (next == '\r' && i + 2 < input.Length && input[i + 2] == '\n'))
                {
                    i += next == '\r' ? 2 : 1;
                    continue;
                }
                if (quote == '\0' || next is ('$' or '`' or '"' or '\\'))
                {
                    token.Append(next);
                    inToken = true;
                    i++;
                    continue;
                }
            }
            if ((quote != '\'' && c is ('$' or '`')) ||
                (quote == '\0' && c is ('|' or '&' or ';' or '<' or '>' or '(' or ')' or '#')))
                throw new DraftException("No se admiten operadores de shell ni variables. Usa argumentos literales entre comillas.");
            token.Append(c);
            inToken = true;
        }
        if (quote != '\0')
            throw new DraftException("Hay comillas sin cerrar en el comando cURL.");
        if (inToken)
            tokens.Add(token.ToString());
        return tokens;
    }

    private sealed class DraftException(string message) : Exception(message) { }
}
