using ProxyGuy.Models;

namespace ProxyGuy.Helpers;

// Owns staged body files until an entire input has been validated and replaces the current session.
internal sealed class TrafficFileInput(BodyStorage storage, long generation, Func<long> allocateSequence) : IDisposable
{
    internal const int MaxEntries = 100_000;
    internal const long MaxBodyBytes = 64L * 1024 * 1024;

    private readonly List<RequestInfo> _requests = [];
    private readonly List<CapturedBody> _files = [];
    private long _remainingBodyBytes = MaxBodyBytes;
    private bool _transferred;

    internal long Generation => generation;
    internal long AllocateSequence() => allocateSequence();
    internal IReadOnlyList<RequestInfo> Requests => _requests;
    internal int UnavailableBodies { get; private set; }

    internal void Add(RequestInfo request) => _requests.Add(request);

    internal async ValueTask<CapturedBody> StoreBodyAsync(long sequence, bool response, CapturedBody body,
        byte[]? bytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (bytes != null)
        {
            if (bytes.Length > BodyCaptureOptions.WireSafetyLimit || bytes.Length > _remainingBodyBytes)
            {
                body = body with { State = BodyState.QuotaExceeded };
            }
            else
            {
                body = await storage.SaveAsync(generation, sequence, response, body, bytes, cancellationToken).ConfigureAwait(false);
                if (body.Path != null || body.InlineReserved) _files.Add(body);
                if (body.HasStoredBytes) _remainingBodyBytes -= bytes.Length;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        if (body.HasBody && !body.IsAvailable) UnavailableBodies++;
        return body;
    }

    internal void TransferOwnership() => _transferred = true;

    public void Dispose()
    {
        if (!_transferred)
            foreach (var body in _files) storage.Release(body);
        _files.Clear();
    }
}
