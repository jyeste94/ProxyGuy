using ProxyGuy.Helpers;
using Xunit;

namespace ProxyGuy.Tests;

public sealed class AtomicExportFileTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("ProxyGuy-atomic-export-");
    private static readonly byte[] Replacement = [2, 3];
    private const string Original = "original contents";
    private string Destination => Path.Combine(_directory.FullName, "session.har");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishesCompleteExportOnlyAfterWriting(bool overwrite)
    {
        if (overwrite) await File.WriteAllTextAsync(Destination, Original);
        var confirmed = false;
        await AtomicExportFile.WriteAsync(Destination, async (stream, token) =>
        {
            await stream.WriteAsync(Replacement, token);
            if (overwrite) Assert.Equal(Original, await File.ReadAllTextAsync(Destination, token));
            else Assert.False(File.Exists(Destination));
        }, () => Task.FromResult(confirmed = true), CancellationToken.None);

        Assert.Equal(overwrite, confirmed);
        Assert.Equal(Replacement, await File.ReadAllBytesAsync(Destination));
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task DecliningOverwriteDoesNotWrite()
    {
        await File.WriteAllTextAsync(Destination, Original);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicExportFile.WriteAsync(Destination,
            (_, _) => throw new InvalidOperationException("The writer must not start without consent."),
            () => Task.FromResult(false), CancellationToken.None));
        Assert.Equal(Original, await File.ReadAllTextAsync(Destination));
        AssertNoTemporaryFile();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAfterPartialWriteDoesNotPublish(bool overwrite)
    {
        if (overwrite) await File.WriteAllTextAsync(Destination, Original);
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AtomicExportFile.WriteAsync(Destination,
            async (stream, token) =>
            {
                await stream.WriteAsync(Replacement, token);
                cancellation.Cancel();
            }, () => Task.FromResult(true), cancellation.Token));
        if (overwrite) Assert.Equal(Original, await File.ReadAllTextAsync(Destination));
        else Assert.False(File.Exists(Destination));
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task SimulatedDiskFullPreservesDestinationAndOriginalError()
    {
        await File.WriteAllTextAsync(Destination, Original);
        var failure = new IOException("Simulated disk full", unchecked((int)0x80070070));
        var thrown = await Assert.ThrowsAsync<IOException>(() => AtomicExportFile.WriteAsync(Destination,
            async (stream, token) =>
            {
                await stream.WriteAsync(Replacement, token);
                throw failure;
            }, () => Task.FromResult(true), CancellationToken.None));
        Assert.Same(failure, thrown);
        Assert.Equal(Original, await File.ReadAllTextAsync(Destination));
        AssertNoTemporaryFile();
    }

    [Fact]
    public async Task DoesNotOverwriteAFileCreatedAfterTheDialog()
    {
        await Assert.ThrowsAsync<IOException>(() => AtomicExportFile.WriteAsync(Destination,
            async (stream, token) =>
            {
                await stream.WriteAsync(Replacement, token);
                await File.WriteAllTextAsync(Destination, Original, token);
            }, () => throw new InvalidOperationException("There was no existing file when the export started."),
            CancellationToken.None));
        Assert.Equal(Original, await File.ReadAllTextAsync(Destination));
        AssertNoTemporaryFile();
    }

    private void AssertNoTemporaryFile() => Assert.Empty(_directory.EnumerateFiles(".ProxyGuy-export-*.tmp"));
    public void Dispose() => _directory.Delete(recursive: true);
}
