using System.Diagnostics;
using Microsoft.Maui.Storage;

namespace ProxyGuy;

public static class CrashLogger
{
    private static readonly object Gate = new();

    public static void Log(string context, Exception exception)
    {
        // Exception messages from network/file operations may contain captured URLs or secrets.
        Write($"{context}: {exception.GetType().FullName} ({exception.HResult:X8})\n{exception.StackTrace}");
        for (var inner = exception.InnerException; inner != null; inner = inner.InnerException)
            Write($"Caused by {inner.GetType().FullName} ({inner.HResult:X8})\n{inner.StackTrace}");
    }

    public static void LogInfo(string message) => Write(message);

    private static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var path = Path.Combine(FileSystem.AppDataDirectory, "crash_log.txt");
                File.AppendAllText(path, $"[{DateTime.UtcNow:O}] {message}\n");
            }
        }
        catch (Exception error) { Trace.TraceWarning("ProxyGuy diagnostic log unavailable: {0}", error.GetType().Name); }
    }

    public static void Log(string context, string message)
    {
        LogInfo($"{context}: {message}");
    }
}
