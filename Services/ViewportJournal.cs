using System.Text.Json;
using System.Threading.Channels;

namespace ProxyGuy.Services;

// Geometry and stable numeric IDs only. The dispatcher never opens or writes a file.
internal sealed class ViewportJournal : IAsyncDisposable
{
    internal readonly record struct Sample(long MonotonicTicks, string Reason, long? FirstId, long? LastId,
        int FirstIndex, int LastIndex, double? FirstOffset, double VerticalOffset, double ScrollableHeight,
        double ViewportHeight, long? AnchorId, double? AnchorOffset, long InputId, long ProjectionVersion,
        long Generation, long Evictions, bool FollowLive, long? CurrentRequestId, int SelectedCount);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Channel<Sample> _queue = Channel.CreateBounded<Sample>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
    });
    private readonly Task _writer;

    private ViewportJournal(string path) => _writer = Task.Run(() => WriteAsync(path));

    internal static ViewportJournal? TryCreate()
    {
        if (!AppProfile.IsIsolated) return null;
        var path = Environment.GetEnvironmentVariable("PROXYGUY_VIEWPORT_PATH");
        return path is not null && Path.IsPathFullyQualified(path) ? new(path) : null;
    }

    internal void Record(Sample sample) => _queue.Writer.TryWrite(sample);

    private async Task WriteAsync(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096, useAsync: true);
            await using var writer = new StreamWriter(file);
            while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var sample))
                    await writer.WriteLineAsync(JsonSerializer.Serialize(sample, JsonOptions)).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            CrashLogger.Log("Viewport diagnostics", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
