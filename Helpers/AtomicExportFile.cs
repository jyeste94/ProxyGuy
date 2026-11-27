namespace ProxyGuy.Helpers;

internal static class AtomicExportFile
{
    internal static async Task WriteAsync(string path, Func<Stream, CancellationToken, Task> write,
        Func<Task<bool>> confirmOverwrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var overwrite = File.Exists(path);
        if (overwrite && !await confirmOverwrite().ConfigureAwait(false))
            throw new OperationCanceledException(cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        // Publishing by rename requires a sibling, not a file in the app cache (possibly on another volume).
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $".ProxyGuy-export-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await write(stream, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            // A different process creating a previously vacant path hasn't granted consent to overwrite it.
            File.Move(temporary, path, overwrite);
        }
        catch (Exception exportError) when (created)
        {
            try { File.Delete(temporary); }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                // Keep the original error (including disk-full/cancellation) intact.
                exportError.Data["Export cleanup error"] = cleanupError;
            }
            throw;
        }
    }
}
