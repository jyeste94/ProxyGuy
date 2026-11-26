using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

public sealed class BodyStorage : IAsyncDisposable
{
    private const int InlineLimit = 8 * 1024;
    internal const int CaptureLimit = 512 * 1024;
    private readonly string _directory;
    private readonly Action<Exception> _report;
    private readonly Channel<CapturedBody> _cleanup = Channel.CreateUnbounded<CapturedBody>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly FileStream _directoryLease;
    private readonly Task _cleanupTask;
    private readonly object _writeGate = new();
    private TaskCompletionSource? _writesDrained;
    private Task? _disposeTask;
    private int _writes;
    private long _reservedBytes;
    private long _quotaBytes = 256L * 1024 * 1024;

    public BodyStorage(string cacheDirectory, Action<Exception> report)
    {
        _report = report;
        var root = Path.Combine(cacheDirectory, "proxyguy-body-sessions");
        _directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _directoryLease = new FileStream(Path.Combine(_directory, ".lock"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.Read);
        _cleanupTask = Task.Run(async () =>
        {
            SweepAbandoned(root);
            await foreach (var body in _cleanup.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    File.Delete(body.Path!);
                    Interlocked.Add(ref _reservedBytes, -body.StoredBytes!.Value);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _report(ex);
                }
            }
        });
    }

    internal void SetQuota(long bytes) => Interlocked.Exchange(ref _quotaBytes, bytes);
    internal long ReservedBytes => Interlocked.Read(ref _reservedBytes);

    internal async ValueTask<CapturedBody> SaveAsync(long generation, long id, bool response, CapturedBody body, byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes.Length <= InlineLimit)
            return body with { State = BodyState.Available, StoredBytes = bytes.Length, InlineBytes = bytes };

        lock (_writeGate)
        {
            if (_disposeTask != null) return body with { State = BodyState.ReadError };
            _writes++;
        }
        try
        {
            var reserved = Interlocked.Add(ref _reservedBytes, bytes.Length);
            if (reserved > Interlocked.Read(ref _quotaBytes))
            {
                Interlocked.Add(ref _reservedBytes, -bytes.Length);
                return body with { State = BodyState.QuotaExceeded };
            }

            var path = Path.Combine(_directory, $"{generation}-{id}-{(response ? "res" : "req")}.bin");
            var reference = body with { State = BodyState.Available, StoredBytes = bytes.Length, Path = path };
            try
            {
                await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
                return reference;
            }
            catch (OperationCanceledException)
            {
                Release(reference);
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Release(reference);
                _report(ex);
                return body with { State = BodyState.ReadError };
            }
        }
        finally
        {
            lock (_writeGate)
                if (--_writes == 0) _writesDrained?.TrySetResult();
        }
    }

    internal void Release(CapturedBody body)
    {
        if (body.Path != null)
            _cleanup.Writer.TryWrite(body); // Dispose removes the entire directory after all writes drain.
    }

    public static Stream? OpenRead(CapturedBody body)
    {
        if (body.InlineBytes is { } inline) return new MemoryStream(inline, writable: false);
        if (body.Path is not { } path) return null;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    public static bool IsText(CapturedBody body)
    {
        var mime = body.ContentType;
        return string.IsNullOrWhiteSpace(mime) || mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            mime.Contains("json", StringComparison.OrdinalIgnoreCase) || mime.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
            mime.Contains("javascript", StringComparison.OrdinalIgnoreCase) ||
            mime.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string> LoadTextAsync(CapturedBody body, CancellationToken cancellationToken = default)
    {
        if (!body.IsAvailable || !IsText(body)) return "";
        await using var stream = OpenRead(body)!;
        using var reader = new StreamReader(stream, GetEncoding(body.ContentType), detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string Decode(byte[] bytes, string? contentType) => GetEncoding(contentType).GetString(bytes);

    private static Encoding GetEncoding(string? contentType)
    {
        if (MediaTypeHeaderValue.TryParse(contentType, out var media) && media.CharSet is { Length: > 0 } charset)
        {
            try { return Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { return Encoding.UTF8; }
        }
        return Encoding.UTF8;
    }

    private void SweepAbandoned(string root)
    {
        try
        {
            foreach (var stale in Directory.EnumerateDirectories(root))
            {
                if (string.Equals(stale, _directory, StringComparison.Ordinal) ||
                    Directory.GetLastWriteTimeUtc(stale) > DateTime.UtcNow.AddHours(-1)) continue;
                try
                {
                    using var lease = new FileStream(Path.Combine(stale, ".lock"), FileMode.Open,
                        FileAccess.ReadWrite, FileShare.Delete);
                    Directory.Delete(stale, recursive: true);
                }
                catch (IOException ex) { System.Diagnostics.Trace.TraceWarning("Body cache sweep deferred: {0}", ex.GetType().Name); }
                catch (UnauthorizedAccessException ex) { _report(ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _report(ex); }
    }

    public ValueTask DisposeAsync()
    {
        lock (_writeGate)
        {
            if (_disposeTask != null) return new(_disposeTask);
            var writes = _writes == 0 ? Task.CompletedTask :
                (_writesDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return new(_disposeTask = DisposeCoreAsync(writes));
        }
    }

    private async Task DisposeCoreAsync(Task writes)
    {
        await writes.ConfigureAwait(false);
        _cleanup.Writer.TryComplete();
        await _cleanupTask.ConfigureAwait(false);
        await _directoryLease.DisposeAsync().ConfigureAwait(false);
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _report(ex); }
    }
}
