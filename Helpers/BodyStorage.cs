using System.Buffers;
using System.IO.Compression;
using System.Numerics;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

public readonly record struct BodyTextPreview(string Text, bool IsTruncated);

public sealed class BodyStorage : IAsyncDisposable
{
    private const int InlineLimit = 64 * 1024;
    private const int SegmentSize = 16 * 1024;
    private const long StageLimit = 64L * 1024 * 1024;
    private const int DiskFileLimit = 100_000;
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
    private long _memoryBytes;
    private long _memoryQuotaBytes = BodyCaptureOptions.DefaultMemoryCacheBytes;
    private long _stagedBytes;
    private long _inFlight;
    private long _reservedFiles;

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
                    Interlocked.Decrement(ref _reservedFiles);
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
    internal long RetainedMemoryBytes => Interlocked.Read(ref _memoryBytes);
    internal long StagedBytes => Interlocked.Read(ref _stagedBytes);
    internal void SetMemoryQuota(long bytes) => Interlocked.Exchange(ref _memoryQuotaBytes, bytes);

    private static bool TryReserve(ref long counter, long bytes, long limit)
    {
        var current = Interlocked.Read(ref counter);
        while (bytes <= limit - current)
        {
            var prior = Interlocked.CompareExchange(ref counter, current + bytes, current);
            if (prior == current) return true;
            current = prior;
        }
        return false;
    }

    internal bool TryReserveCaptureSlot(int maxInFlight) => TryReserve(ref _inFlight, 1, maxInFlight);
    internal void ReleaseCaptureSlot() => Interlocked.Decrement(ref _inFlight);

    internal static CapturedBody ApplyPolicy(CapturedBody body, BodyCaptureOptions options)
    {
        if (body.State is BodyState.None or BodyState.Empty) return body;
        if (options.Mode == BodyCaptureMode.MetadataOnly ||
            (options.Mode == BodyCaptureMode.Text && (MediaType(body.ContentType).IsEmpty || !IsText(body))))
            return body with { State = BodyState.Omitted };
        var media = MediaType(body.ContentType);
        foreach (var pattern in options.ExcludedMediaTypes)
        {
            var match = pattern.AsSpan().Trim();
            if (match.IsEmpty) continue;
            if (match.Equals("*/*", StringComparison.Ordinal) || media.Equals(match, StringComparison.OrdinalIgnoreCase) ||
                (match.EndsWith("/*", StringComparison.Ordinal) && media.StartsWith(match[..^1], StringComparison.OrdinalIgnoreCase)))
                return body with { State = BodyState.Omitted };
        }
        return body with { State = BodyState.Loading, DecodedLimit = options.MaxDecodedBytes };
    }

    internal Capture? StartCapture(ref CapturedBody body, BodyCaptureOptions options, CancellationToken stop,
        CancellationToken generation)
    {
        if (body.State != BodyState.Loading) body = ApplyPolicy(body, options);
        if (body.State != BodyState.Loading) return null;
        if (stop.IsCancellationRequested || generation.IsCancellationRequested)
        {
            body = body with { State = BodyState.ReadError };
            return null;
        }
        if (!TryReserveCaptureSlot(options.MaxInFlight))
        {
            body = body with { State = BodyState.Busy };
            return null;
        }
        return new Capture(this, body, options.MaxWireBytes, stop, generation);
    }

    internal ValueTask<CapturedBody> SaveAsync(long generation, long id, bool response, CapturedBody body, byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = bytes.Length == 0 ? BodyState.Empty :
            body.State == BodyState.Truncated ? BodyState.Truncated : BodyState.Available;
        if (bytes.Length == 0) return ValueTask.FromResult(body with { State = state, StoredBytes = 0 });
        if (TryReserveInline(bytes.Length))
            return ValueTask.FromResult(body with
            {
                State = state, StoredBytes = bytes.Length, InlineBytes = bytes, InlineReserved = true
            });

        return new(StoreFileAsync(generation, id, response, body, state, bytes.Length,
            (destination, token) => destination.WriteAsync(bytes, token), cancellationToken));
    }

    // For locally materialized bodies (Map Local and bounded identity breakpoint requests).
    internal ValueTask<CapturedBody> SaveMaterializedAsync(long generation, long id, bool response, CapturedBody body,
        byte[] bytes, BodyCaptureOptions options, CancellationToken cancellationToken)
    {
        body = ApplyPolicy(body, options);
        if (body.State != BodyState.Loading) return ValueTask.FromResult(body);
        if (!TryReserveCaptureSlot(options.MaxInFlight))
            return ValueTask.FromResult(body with { State = BodyState.Busy });
        return SaveBoundedAsync();

        async ValueTask<CapturedBody> SaveBoundedAsync()
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = Math.Min(bytes.Length, options.MaxWireBytes);
                var state = length == bytes.Length ? BodyState.Available : BodyState.Truncated;
                body = body with { ObservedBytes = bytes.Length };
                if (length == 0) return body with { State = BodyState.Empty, StoredBytes = 0 };
                if (TryReserveInline(length))
                    return body with
                    {
                        State = state, StoredBytes = length, InlineReserved = true,
                        InlineBytes = length == bytes.Length ? bytes : bytes.AsSpan(0, length).ToArray()
                    };
                return await StoreFileAsync(generation, id, response, body, state, length,
                    (destination, token) => destination.WriteAsync(bytes.AsMemory(0, length), token), cancellationToken)
                    .ConfigureAwait(false);
            }
            finally { ReleaseCaptureSlot(); }
        }
    }

    private bool TryReserveInline(int length) => length <= InlineLimit &&
        TryReserve(ref _memoryBytes, length, Interlocked.Read(ref _memoryQuotaBytes));

    private Task<CapturedBody> StoreFileAsync(long generation, long id, bool response, CapturedBody body,
        BodyState state, int length, Func<FileStream, CancellationToken, ValueTask> write, CancellationToken cancellationToken)
    {
        lock (_writeGate)
        {
            if (_disposeTask != null) return Task.FromResult(body with { State = BodyState.ReadError });
            if (!TryReserve(ref _reservedFiles, 1, DiskFileLimit))
                return Task.FromResult(body with { State = BodyState.QuotaExceeded });
            if (!TryReserve(ref _reservedBytes, length, Interlocked.Read(ref _quotaBytes)))
            {
                Interlocked.Decrement(ref _reservedFiles);
                return Task.FromResult(body with { State = BodyState.QuotaExceeded });
            }
            _writes++;
        }

        // Opening a FileStream is synchronous even if writes use async handles. Do it off forwarding callbacks.
        return Task.Run(async () =>
        {
            var path = Path.Combine(_directory, $"{generation}-{id}-{(response ? "res" : "req")}.bin");
            var stored = body with { State = state, StoredBytes = length, Path = path };
            var created = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                created = true;
                await write(file, cancellationToken).ConfigureAwait(false);
                return stored;
            }
            catch (OperationCanceledException)
            {
                Discard();
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Discard();
                _report(ex);
                return body with { State = BodyState.ReadError };
            }
            finally
            {
                lock (_writeGate)
                    if (--_writes == 0) _writesDrained?.TrySetResult();
            }

            void Discard()
            {
                if (created) Release(stored);
                else
                {
                    Interlocked.Add(ref _reservedBytes, -length);
                    Interlocked.Decrement(ref _reservedFiles);
                }
            }
        });
    }

    internal void Release(CapturedBody body)
    {
        if (body.InlineReserved && body.InlineBytes is { } inline) Interlocked.Add(ref _memoryBytes, -inline.Length);
        if (body.Path != null)
            _cleanup.Writer.TryWrite(body); // Dispose removes the entire directory after all writes drain.
    }

    public static Stream? OpenRead(CapturedBody body)
    {
        if (body.InlineBytes is { } inline) return new MemoryStream(inline, writable: false);
        if (body.State == BodyState.Empty) return new MemoryStream(Array.Empty<byte>(), writable: false);
        if (body.Path is not { } path) return null;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static ReadOnlySpan<char> MediaType(string? value)
    {
        var span = value.AsSpan();
        var end = span.IndexOf(';');
        return (end < 0 ? span : span[..end]).Trim();
    }

    public static bool IsText(CapturedBody body)
    {
        var media = MediaType(body.ContentType);
        return media.IsEmpty || media.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+json", StringComparison.OrdinalIgnoreCase) ||
            media.EndsWith("+xml", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/xml", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/javascript", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/x-javascript", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/graphql", StringComparison.OrdinalIgnoreCase) ||
            media.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsIdentity(string? encoding) => string.IsNullOrWhiteSpace(encoding) ||
        encoding.AsSpan().Trim().Equals("identity", StringComparison.OrdinalIgnoreCase);

    public static async Task<string> LoadTextAsync(CapturedBody body, CancellationToken cancellationToken = default)
    {
        var preview = await LoadTextPreviewAsync(body, cancellationToken).ConfigureAwait(false);
        if (preview.IsTruncated) throw new IOException("The body exceeds the decoded text limit.");
        return preview.Text;
    }

    public static async Task<BodyTextPreview> LoadTextPreviewAsync(CapturedBody body, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!body.HasStoredBytes || !IsText(body)) return default;
        if (body.State == BodyState.Empty) return new("", false);
        await using var source = OpenRead(body) ?? throw new IOException("Captured body has no storage.");
        var encoding = body.ContentEncoding?.Trim();
        // A single content coding is supported. Reject chains rather than expanding intermediate
        // results of untrusted nested decoders that would escape the decoded-output budget.
        await using var decoded = IsIdentity(encoding) ? null : encoding!.ToLowerInvariant() switch
        {
            "gzip" or "x-gzip" => (Stream)new GZipStream(source, CompressionMode.Decompress, leaveOpen: true),
            "deflate" => await CreateDeflateDecoderAsync(source, cancellationToken).ConfigureAwait(false),
            "br" => new BrotliStream(source, CompressionMode.Decompress, leaveOpen: true),
            _ => throw new NotSupportedException("Unsupported Content-Encoding; original bytes are still available.")
        };
        var limit = body.DecodedLimit ?? BodyCaptureOptions.DefaultMaxDecodedBytes;
        var capacity = decoded == null ? (int)Math.Min((long)limit + 1, source.Length) : limit + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(decoded == null ? capacity : Math.Min(capacity, 4096));
        try
        {
            var bytes = 0;
            var input = decoded ?? source;
            while (bytes < capacity)
            {
                var count = await input.ReadAsync(buffer.AsMemory(bytes, Math.Min(capacity, buffer.Length) - bytes),
                    cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                bytes += count;
                if (bytes == buffer.Length && bytes < capacity)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(capacity, buffer.Length * 2));
                    buffer.AsSpan(0, bytes).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = larger;
                }
            }
            var truncated = bytes > limit || body.IsTruncated;
            return new(DecodePreview(buffer.AsSpan(0, Math.Min(bytes, limit)), GetEncoding(body.ContentType), truncated), truncated);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static async ValueTask<Stream> CreateDeflateDecoderAsync(Stream source, CancellationToken cancellationToken)
    {
        // RFC 9110 requires a zlib wrapper; some servers (including Titanium's buffered path)
        // send bare RFC 1951 data. A zlib header has a valid CMF/FLG checksum.
        var header = new byte[2];
        var read = await source.ReadAtLeastAsync(header, header.Length, false, cancellationToken)
            .ConfigureAwait(false);
        source.Position = 0;
        var zlib = read == 2 && (header[0] & 0x0F) == 8 && (header[0] >> 4) <= 7 &&
            ((header[0] << 8) | header[1]) % 31 == 0;
        return zlib ? new ZLibStream(source, CompressionMode.Decompress, leaveOpen: true)
            : new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
    }

    private static string DecodePreview(ReadOnlySpan<byte> bytes, Encoding encoding, bool truncated)
    {
        if (bytes is [0, 0, 0xFE, 0xFF, ..])
        {
            encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
            bytes = bytes[4..];
        }
        else if (bytes.StartsWith(Encoding.UTF32.Preamble)) { encoding = Encoding.UTF32; bytes = bytes[4..]; }
        else if (bytes.StartsWith(Encoding.UTF8.Preamble)) { encoding = Encoding.UTF8; bytes = bytes[3..]; }
        else if (bytes.StartsWith(Encoding.Unicode.Preamble)) { encoding = Encoding.Unicode; bytes = bytes[2..]; }
        else if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) { encoding = Encoding.BigEndianUnicode; bytes = bytes[2..]; }
        if (!truncated) return encoding.GetString(bytes);
        var chars = ArrayPool<char>.Shared.Rent(encoding.GetMaxCharCount(bytes.Length));
        try
        {
            var count = encoding.GetDecoder().GetChars(bytes, chars, flush: false);
            return new string(chars, 0, count);
        }
        finally { ArrayPool<char>.Shared.Return(chars, clearArray: true); }
    }

    private static Encoding GetEncoding(string? contentType)
    {
        if (MediaTypeHeaderValue.TryParse(contentType, out var media) && media.CharSet is { Length: > 0 } charset)
        {
            try { return Encoding.GetEncoding(charset.Trim('"')); }
            catch (ArgumentException) { return Encoding.UTF8; }
        }
        return Encoding.UTF8;
    }

    // Titanium's event buffer is borrowed. Only this bounded copy happens on the forwarding path.
    // Staging and retained memory have separate budgets; disk work happens only after sealing.
    internal sealed class Capture : IDisposable
    {
        private readonly BodyStorage _storage;
        private readonly CapturedBody _body;
        private readonly int _limit;
        private readonly int _segmentSize;
        private readonly CancellationToken _stop;
        private readonly CancellationToken _generation;
        private readonly CancellationTokenRegistration _stopRegistration;
        private readonly CancellationTokenRegistration _generationRegistration;
        private readonly object _gate = new();
        private List<byte[]>? _segments;
        private int _length;
        private long _observed;
        private bool _sealed;
        private bool _stagingLimitReached;

        internal Capture(BodyStorage storage, CapturedBody body, int limit, CancellationToken stop, CancellationToken generation)
        {
            _storage = storage;
            _body = body;
            _limit = limit;
            _segmentSize = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(
                Math.Min(limit, body.DeclaredBytes ?? SegmentSize), 16, SegmentSize));
            _stop = stop;
            _generation = generation;
            _stopRegistration = stop.UnsafeRegister(static capture => ((Capture)capture!).Cancel(), this);
            _generationRegistration = generation.UnsafeRegister(static capture => ((Capture)capture!).Cancel(), this);
        }

        internal void Append(ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (_sealed || _stop.IsCancellationRequested || _generation.IsCancellationRequested) return;
                _observed += bytes.Length;
                if (_stagingLimitReached) return;
                bytes = bytes[..Math.Min(bytes.Length, _limit - _length)];
                while (!bytes.IsEmpty)
                {
                    var offset = _length % _segmentSize;
                    if (offset == 0)
                    {
                        if (!TryReserve(ref _storage._stagedBytes, _segmentSize, StageLimit))
                        {
                            _stagingLimitReached = true;
                            return;
                        }
                        (_segments ??= []).Add(ArrayPool<byte>.Shared.Rent(_segmentSize));
                    }
                    var count = Math.Min(bytes.Length, _segmentSize - offset);
                    bytes[..count].CopyTo(_segments![^1].AsSpan(offset));
                    _length += count;
                    bytes = bytes[count..];
                }
            }
        }

        internal async ValueTask<CapturedBody> CompleteAsync(long generation, long id, bool response, bool failed = false)
        {
            List<byte[]>? segments;
            lock (_gate)
            {
                if (_sealed) return _body with { State = BodyState.ReadError };
                _sealed = true;
                segments = _segments;
                _segments = null;
            }

            try
            {
                if (_stop.IsCancellationRequested || _generation.IsCancellationRequested)
                    return _body with { State = BodyState.ReadError };

                var partial = _body.DeclaredBytes is { } declared ? declared != _observed : failed;
                var result = _body with { ObservedBytes = partial ? null : _observed };
                if (_length == 0)
                    return result with
                    {
                        State = partial ? BodyState.ReadError : _observed == 0 ? BodyState.Empty : BodyState.Busy,
                        StoredBytes = !partial && _observed == 0 ? 0 : null
                    };

                var state = partial || _length != _observed ? BodyState.Truncated : BodyState.Available;
                if (_storage.TryReserveInline(_length))
                {
                    var bytes = GC.AllocateUninitializedArray<byte>(_length);
                    var offset = 0;
                    foreach (var segment in segments!)
                    {
                        var count = Math.Min(_segmentSize, _length - offset);
                        segment.AsSpan(0, count).CopyTo(bytes.AsSpan(offset));
                        offset += count;
                    }
                    return result with { State = state, StoredBytes = _length, InlineBytes = bytes, InlineReserved = true };
                }

                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop, _generation);
                return await _storage.StoreFileAsync(generation, id, response, result, state, _length,
                    async (file, token) =>
                    {
                        var remaining = _length;
                        foreach (var segment in segments!)
                        {
                            var count = Math.Min(_segmentSize, remaining);
                            await file.WriteAsync(segment.AsMemory(0, count), token).ConfigureAwait(false);
                            remaining -= count;
                        }
                    }, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return _body with { State = BodyState.ReadError };
            }
            finally
            {
                Recycle(segments);
                _storage.ReleaseCaptureSlot();
                _stopRegistration.Dispose();
                _generationRegistration.Dispose();
            }
        }

        private void Recycle(List<byte[]>? segments)
        {
            if (segments == null) return;
            foreach (var segment in segments) ArrayPool<byte>.Shared.Return(segment, clearArray: true);
            Interlocked.Add(ref _storage._stagedBytes, -(long)_segmentSize * segments.Count);
        }

        private void Cancel()
        {
            List<byte[]>? segments;
            lock (_gate)
            {
                if (_sealed) return;
                _sealed = true;
                segments = _segments;
                _segments = null;
            }
            Recycle(segments);
            _storage.ReleaseCaptureSlot();
        }

        public void Dispose()
        {
            Cancel();
            _stopRegistration.Dispose();
            _generationRegistration.Dispose();
        }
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
