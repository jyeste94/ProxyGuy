namespace ProxyGuy.Services;

// A lab build cannot write the Windows proxy or touch a user's certificate/PHP settings.
// Release builds ignore lab environment variables.
internal static class AppProfile
{
#if PROXYGUY_VALIDATION
    private static readonly string ProfileDirectory = GetLabDirectory();
    internal static bool IsIsolated => true;
    internal static string DataDirectory => ProfileDirectory;
    internal static string CacheDirectory => Path.Combine(ProfileDirectory, "cache");

    private static string GetLabDirectory()
    {
        var path = Environment.GetEnvironmentVariable("PROXYGUY_VALIDATION_DIR");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Set PROXYGUY_VALIDATION_DIR to an isolated absolute directory before running this build.");
        return Path.GetFullPath(path);
    }
#else
    internal static bool IsIsolated => false;
    internal static string DataDirectory => FileSystem.AppDataDirectory;
    internal static string CacheDirectory => FileSystem.CacheDirectory;
#endif
}
