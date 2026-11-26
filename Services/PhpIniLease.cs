using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace ProxyGuy.Services;

// The journal is private app data. Adjacent files permit same-volume atomic replacement;
// the backup is the actual displaced ini, not a stale copy of what we expected to replace.
internal sealed class PhpIniLease(string stateDirectory)
{
    private const string Marker = "; --- ProxyGuy managed CA lease ---";
    private const string LegacyMarker = "; --- ProxyGuy Auto-Configuration ---";
    private const string LegacyBackup = ".proxyguy.bak";
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private sealed record Journal(string Ini, string Original, string Patched);
    private sealed record IniSettings(string? Curl, string? OpenSsl, int Offset, string NewLine);

    internal FileStream Acquire()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(stateDirectory);
        else Directory.CreateDirectory(stateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return File.Open(Path.Combine(stateDirectory, ".lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
    }

    internal IReadOnlySet<string>? Recover(List<string> diagnostics)
    {
        var blocked = new HashSet<string>(PathComparer);
        var unknown = false;
        foreach (var directory in Directory.GetDirectories(stateDirectory))
        {
            var id = Path.GetFileName(directory);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            Journal? journal;
            try
            {
                var path = Path.Combine(directory, "lease.json");
                if (!File.Exists(path))
                {
                    // Nothing outside this directory is written before the journal is published.
                    File.Delete(path + ".new");
                    Directory.Delete(directory);
                    continue;
                }
                journal = JsonSerializer.Deserialize<Journal>(ReadSmallFile(path));
                if (journal is null || !IsLocalPath(journal.Ini) || !IsDigest(journal.Original) || !IsDigest(journal.Patched))
                    throw new JsonException();
            }
            catch (Exception ex) when (IsFileFailure(ex) || ex is JsonException)
            {
                diagnostics.Add("A PHP recovery journal could not be read. PHP integration was not applied.");
                unknown = true;
                continue;
            }

            try
            {
                if (Restore(directory, id, journal) is { } message) diagnostics.Add($"{journal.Ini}: {message}");
            }
            catch (Exception ex) when (IsFileFailure(ex))
            {
                blocked.Add(journal.Ini);
                diagnostics.Add($"{journal.Ini}: {SafeMessage(ex)} Review any adjacent .proxyguy-{id} recovery files; they were left in place.");
            }
        }
        return unknown ? null : blocked;
    }

    private static string? Restore(string directory, string id, Journal journal)
    {
        var prefix = ArtifactPrefix(journal.Ini, id);
        using var currentFile = OpenIni(journal.Ini);
        var current = Fingerprint(currentFile);
        var hasBackup = HasExpectedArtifact(prefix + ".bak", journal.Original);
        var hasDisplaced = HasExpectedArtifact(prefix + ".displaced", journal.Patched);
        if (current == journal.Original)
        {
            Cleanup(directory, prefix);
            return hasBackup || hasDisplaced ? "the ini already matched the original; recovery files were removed." : null;
        }
        if (current != journal.Patched || !hasBackup)
            throw new LeaseException("The ini no longer matches ProxyGuy's changes, or its backup is missing. Left the ini untouched.");

        var original = ReadSmallFile(prefix + ".bak");
        if (Digest(original) != journal.Original)
            throw new LeaseException("The backup was changed. Left the ini untouched.");
        File.Delete(prefix + ".restore");
        WriteNew(prefix + ".restore", original, journal.Ini);
        CheckCurrent(journal.Ini, journal.Patched);
        // On Unix an interrupted replacement can leave the expected backup link before rename.
        if (hasDisplaced) File.Delete(prefix + ".displaced");
        File.Replace(prefix + ".restore", journal.Ini, prefix + ".displaced");
        CheckDisplaced(journal.Ini, prefix + ".displaced", journal.Patched, journal.Original, prefix);
        Cleanup(directory, prefix);
        return "restored original settings. Restart PHP.";
    }

    internal void Apply(string ini, string publishedRoot, string? defaultBundle)
    {
        using var currentFile = OpenIni(ini);
        var original = ReadSmallFile(currentFile);
        var settings = ReadSettings(original);
        var curlSource = settings.Curl ?? RequireDefaultBundle(defaultBundle);
        var sslSource = settings.OpenSsl ?? RequireDefaultBundle(defaultBundle);
        var curlBase = ReadBaseBundle(curlSource);
        var shared = PathComparer.Equals(curlSource, sslSource);
        var sslBase = shared ? curlBase : ReadBaseBundle(sslSource);
        if ((settings.Curl is null && curlBase == publishedRoot) || (settings.OpenSsl is null && sslBase == publishedRoot))
            throw new LeaseException("The baseline must contain PHP's existing trust roots, not only the ProxyGuy certificate.");

        var id = Guid.NewGuid().ToString("N");
        var directory = Path.Combine(stateDirectory, id);
        var prefix = ArtifactPrefix(ini, id);
        var curlBundle = prefix + ".curl.pem";
        var sslBundle = shared ? curlBundle : prefix + ".openssl.pem";
        var patched = InsertBlock(original, settings, curlBundle, sslBundle);
        var journal = new Journal(ini, Digest(original), Digest(patched));
        Directory.CreateDirectory(directory);
        WriteNew(Path.Combine(directory, "lease.json.new"), JsonSerializer.SerializeToUtf8Bytes(journal));
        File.Move(Path.Combine(directory, "lease.json.new"), Path.Combine(directory, "lease.json"));

        WriteNew(curlBundle, Utf8.GetBytes(string.Concat(curlBase, publishedRoot)));
        if (!shared) WriteNew(sslBundle, Utf8.GetBytes(string.Concat(sslBase, publishedRoot)));
        WriteNew(prefix + ".apply", patched, ini);
        try { CheckCurrent(ini, journal.Original); }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            Cleanup(directory, prefix);
            throw;
        }
        File.Replace(prefix + ".apply", ini, prefix + ".bak");
        CheckDisplaced(ini, prefix + ".bak", journal.Original, journal.Patched, prefix);
    }

    private static string ArtifactPrefix(string ini, string id) => ini + ".proxyguy-" + id;

    private static void Cleanup(string directory, string prefix)
    {
        File.Delete(prefix + ".apply");
        File.Delete(prefix + ".restore");
        File.Delete(prefix + ".curl.pem");
        File.Delete(prefix + ".openssl.pem");
        File.Delete(prefix + ".displaced");
        File.Delete(prefix + ".bak");
        File.Delete(Path.Combine(directory, "lease.json"));
        Directory.Delete(directory);
    }

    private static bool HasExpectedArtifact(string path, string expected)
    {
        try
        {
            using var file = OpenIni(path);
            if (Fingerprint(file) != expected)
                throw new LeaseException("A recovery file differs from the recorded version. Left the ini untouched.");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static void CheckDisplaced(string ini, string displaced, string expected, string installed, string prefix)
    {
        if (HasExpectedFingerprint(displaced, expected)) return;

        // A writer can replace the directory entry even while the previous file is pinned.
        // Keep both displaced versions, and put back the concurrent edit only if still safe.
        using var currentFile = OpenIni(ini);
        if (Fingerprint(currentFile) == installed)
        {
            WriteNew(prefix + ".undo", ReadSmallFile(displaced), displaced);
            CheckCurrent(ini, installed);
            File.Replace(prefix + ".undo", ini, prefix + ".raced");
        }
        throw new LeaseException("The ini changed during replacement. Check the adjacent ProxyGuy recovery files before retrying.");
    }

    private static void CheckCurrent(string path, string expected)
    {
        if (!HasExpectedFingerprint(path, expected))
            throw new LeaseException("The ini changed while ProxyGuy was preparing the update. Left the ini untouched.");
    }

    private static bool HasExpectedFingerprint(string path, string expected)
    {
        using var file = OpenIni(path);
        return Fingerprint(file) == expected;
    }

    private static string Fingerprint(FileStream file)
    {
        var length = file.Length;
        if (length > MaxFileBytes) throw new LeaseException("The file exceeds the PHP integration size limit.");
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(file, digest);
        if (file.Position != length) throw new LeaseException("A file changed while ProxyGuy was reading it.");
        return Convert.ToHexString(digest);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static FileStream OpenIni(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new LeaseException("Expected a regular ini or recovery file. Left the ini untouched.");
        return File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    }

    private static byte[] ReadSmallFile(string path)
    {
        using var file = File.OpenRead(path);
        return ReadSmallFile(file);
    }

    private static byte[] ReadSmallFile(FileStream file)
    {
        if (file.Length > MaxFileBytes) throw new LeaseException("The file exceeds the PHP integration size limit.");
        var bytes = GC.AllocateUninitializedArray<byte>((int)file.Length);
        file.ReadExactly(bytes);
        if (file.ReadByte() != -1) throw new LeaseException("A file changed while ProxyGuy was reading it.");
        return bytes;
    }

    private static void WriteNew(string path, byte[] bytes, string? permissionsFrom = null)
    {
        if (OperatingSystem.IsWindows() && permissionsFrom is not null)
        {
            using var protectedFile = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, new FileInfo(permissionsFrom).GetAccessControl(AccessControlSections.Access));
            protectedFile.Write(bytes);
            protectedFile.Flush(flushToDisk: true);
            return;
        }

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        UnixFileMode? originalMode = null;
        if (!OperatingSystem.IsWindows() && permissionsFrom is not null)
        {
            originalMode = File.GetUnixFileMode(permissionsFrom);
            options.UnixCreateMode = originalMode;
        }
        using var file = new FileStream(path, options);
        file.Write(bytes);
        if (!OperatingSystem.IsWindows() && originalMode is { } mode) File.SetUnixFileMode(file.SafeFileHandle, mode);
        file.Flush(flushToDisk: true);
    }

    internal static bool IsLocalPath(string? path) => path is not null && Path.IsPathFullyQualified(path)
        && (!OperatingSystem.IsWindows() || (path.Length > 2 && path[1] == ':' && !path.AsSpan(2).Contains(':')));

    internal static string ResolveIniPath(string path)
    {
        if (!IsLocalPath(path) || !Path.GetExtension(path).Equals(".ini", StringComparison.OrdinalIgnoreCase))
            throw new LeaseException("Select a local PHP .ini file.");
        var selected = new FileInfo(Path.GetFullPath(path));
        var canonical = new FileInfo(Path.Combine(ResolveDirectory(selected.Directory!), selected.Name));
        if (canonical.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
            canonical = new FileInfo(Path.Combine(ResolveDirectory(target.Directory!), target.Name));
        if (!IsLocalPath(canonical.FullName) || !canonical.Exists)
            throw new LeaseException("The selected php.ini or its local link target does not exist.");
        if (File.Exists(path + LegacyBackup) || File.Exists(canonical.FullName + LegacyBackup))
            throw new LeaseException("An old .proxyguy.bak has no ownership record. Compare it with the ini manually; neither was modified.");
        return canonical.FullName;
    }

    private static string ResolveDirectory(DirectoryInfo directory)
    {
        if (directory.Parent is not { } parent) return directory.FullName;
        var current = new DirectoryInfo(Path.Combine(ResolveDirectory(parent), directory.Name));
        return current.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current.FullName;
    }

    private static string RequireDefaultBundle(string? path) => IsLocalPath(path) ? path!
        : throw new LeaseException("A CA setting is unset. Select the existing CA bundle used by your PHP runtime, or leave integration off.");

    private static string ReadBaseBundle(string path)
    {
        try { return ReadPublicPem(path, requireSingle: false); }
        catch (Exception ex) when (IsFileFailure(ex))
        {
            throw new LeaseException("An existing CA bundle could not be read as public certificate PEM. Left the ini untouched.");
        }
    }

    internal static string ReadPublicPem(string path, bool requireSingle)
    {
        var remaining = Utf8.GetString(ReadSmallFile(path)).AsSpan();
        var result = new StringBuilder();
        var count = 0;
        while (PemEncoding.TryFind(remaining, out var fields))
        {
            var (start, length) = fields.Location.GetOffsetAndLength(remaining.Length);
            if (remaining[..start].Contains("-----BEGIN", StringComparison.Ordinal) ||
                !remaining[fields.Label].SequenceEqual("CERTIFICATE"))
                throw new LeaseException("Expected only public CERTIFICATE blocks in a CA bundle.");
            var pem = remaining.Slice(start, length);
            using var certificate = X509Certificate2.CreateFromPem(pem);
            result.Append(pem).Append('\n');
            remaining = remaining[(start + length)..];
            count++;
        }
        if (count == 0 || (requireSingle && count != 1) || remaining.Contains("-----BEGIN", StringComparison.Ordinal))
            throw new LeaseException("Expected public certificate PEM data.");
        return result.ToString();
    }

    private static IniSettings ReadSettings(byte[] original)
    {
        var text = Utf8.GetString(original);
        if (text.Contains('\0')) throw new LeaseException("Expected a UTF-8 or ASCII php.ini.");
        if (text.Contains(LegacyMarker, StringComparison.Ordinal) || text.Contains(Marker, StringComparison.Ordinal))
            throw new LeaseException("Found an existing ProxyGuy block without a usable ownership record. Left the ini untouched.");
        string? curl = null, ssl = null, eol = null;
        var offset = text.Length;
        var position = text.StartsWith('\uFEFF') ? 1 : 0;
        while (position < text.Length)
        {
            var start = position;
            var rest = text.AsSpan(start);
            var end = rest.IndexOfAny('\r', '\n');
            var raw = end < 0 ? rest : rest[..end];
            position += raw.Length;
            if (end >= 0)
            {
                var width = rest[end] == '\r' && end + 1 < rest.Length && rest[end + 1] == '\n' ? 2 : 1;
                eol ??= rest.Slice(end, width).ToString();
                position += width;
            }
            var line = WithoutComment(raw);
            if (line.IsEmpty) continue;
            if (line[0] == '[')
            {
                if (line[^1] != ']' || line.Contains("${", StringComparison.Ordinal))
                    throw new LeaseException("The ini has an ambiguous section heading. Left the ini untouched.");
                var rawName = TrimIni(line[1..^1]);
                var name = rawName.TrimStart("\"'".AsSpan());
                // In PHP the first special section ends the global portion of the main ini.
                if (name.StartsWith("PATH", StringComparison.OrdinalIgnoreCase) || name.StartsWith("HOST", StringComparison.OrdinalIgnoreCase))
                {
                    offset = start;
                    break;
                }
                if (rawName.IndexOfAny('"', '\'') >= 0)
                    throw new LeaseException("The ini has an ambiguous quoted section heading. Left the ini untouched.");
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals < 0) continue;
            var key = TrimIni(line[..equals]);
            var value = line[(equals + 1)..];
            if (key.SequenceEqual("curl.cainfo")) curl = ReadCaValue(value);
            else if (key.SequenceEqual("openssl.cafile")) ssl = ReadCaValue(value);
            else if (IsArraySetting(key, "curl.cainfo") || IsArraySetting(key, "openssl.cafile"))
                throw new LeaseException("A CA setting uses an unsupported array value. Left the ini untouched.");
        }
        return new(curl, ssl, Utf8.GetByteCount(text.AsSpan(0, offset)), eol ?? Environment.NewLine);
    }

    private static bool IsArraySetting(ReadOnlySpan<char> key, ReadOnlySpan<char> directive) =>
        key.StartsWith(directive, StringComparison.Ordinal) && TrimIni(key[directive.Length..]).StartsWith("[", StringComparison.Ordinal);

    private static ReadOnlySpan<char> TrimIni(ReadOnlySpan<char> text) => text.Trim(" \t".AsSpan());

    private static ReadOnlySpan<char> WithoutComment(ReadOnlySpan<char> line)
    {
        char quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote == '\0')
            {
                if (c == ';') return TrimIni(line[..i]);
                if (c is '\'' or '"') quote = c;
            }
            else if (c == quote) quote = '\0';
            else if (quote == '"' && c == '\\' && i + 1 < line.Length &&
                     (line[i + 1] is '\\' or '$' || (line[i + 1] == '"' && i + 2 < line.Length))) i++;
        }
        if (quote != '\0') throw new LeaseException("The ini uses a multiline or ambiguous quoted value. Left the ini untouched.");
        return TrimIni(line);
    }

    private static string? ReadCaValue(ReadOnlySpan<char> raw)
    {
        var value = TrimIni(raw);
        if (value.IsEmpty || value.SequenceEqual("none") || value.SequenceEqual("off") ||
            value.SequenceEqual("no") || value.SequenceEqual("false") || value.SequenceEqual("null")) return null;
        var quoted = value[0] is '\'' or '"';
        var doubleQuoted = value[0] == '"';
        if (quoted && value.Length >= 2 && value[^1] == value[0]) value = value[1..^1];
        if (value.IsEmpty) return null;
        if (value.IndexOfAny("$\"'".AsSpan()) >= 0 || (!quoted && value.IndexOfAny("= \t&|^~()!".AsSpan()) >= 0))
            throw new LeaseException("An existing CA setting is not a simple literal path. Left the ini untouched.");
        var path = value.ToString();
        if (doubleQuoted) path = path.Replace("\\\\", "\\", StringComparison.Ordinal);
        if (!IsLocalPath(path)) throw new LeaseException("An existing CA setting is not an absolute local path. Left the ini untouched.");
        return Path.GetFullPath(path);
    }

    private static byte[] InsertBlock(byte[] original, IniSettings settings, string curl, string ssl)
    {
        var eol = settings.NewLine;
        var block = Utf8.GetBytes($"{eol}{Marker}{eol}curl.cainfo=\"{QuotePath(curl)}\"{eol}openssl.cafile=\"{QuotePath(ssl)}\"{eol}; --- End ProxyGuy managed CA lease ---{eol}");
        if (original.Length + block.Length > MaxFileBytes)
            throw new LeaseException("The managed ini would exceed the PHP integration size limit.");
        var patched = GC.AllocateUninitializedArray<byte>(original.Length + block.Length);
        original.AsSpan(0, settings.Offset).CopyTo(patched);
        block.CopyTo(patched, settings.Offset);
        original.AsSpan(settings.Offset).CopyTo(patched.AsSpan(settings.Offset + block.Length));
        return patched;
    }

    private static string QuotePath(string path)
    {
        if (path.Any(char.IsControl)) throw new LeaseException("The ini location cannot be represented as a PHP CA path.");
        path = OperatingSystem.IsWindows() ? path.Replace('\\', '/') : path.Replace("\\", "\\\\", StringComparison.Ordinal);
        return path.Replace("\"", "\\\"", StringComparison.Ordinal).Replace("$", "\\$", StringComparison.Ordinal);
    }

    internal static bool IsFileFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or CryptographicException or LeaseException;

    internal static string SafeMessage(Exception ex) => ex switch
    {
        LeaseException => ex.Message,
        DecoderFallbackException => "Expected a UTF-8 or ASCII text file. Left the ini untouched.",
        FileNotFoundException or DirectoryNotFoundException => "A required file is missing.",
        UnauthorizedAccessException => "Permission denied. No unchecked write was attempted.",
        _ => "Could not complete the PHP file operation. Check file access and recovery files."
    };

    private sealed class LeaseException(string message) : Exception(message);
}
