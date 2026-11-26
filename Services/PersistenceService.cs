using System.Text.Json;
using ProxyGuy.Models;

namespace ProxyGuy.Services;

public sealed class AppSettings
{
    public int Version { get; set; }
    public UiPreferences? Workspace { get; set; }
    public List<MapLocalRule> MapLocalRules { get; set; } = [];
    public List<SslRule> SslRules { get; set; } = [];
    public List<BreakpointRule> BreakpointRules { get; set; } = [];
    public string ThrottleProfileName { get; set; } = "No Throttling";
    public List<string> PhpIniPaths { get; set; } = [];
    public bool PhpEnabled { get; set; }
    public string? PhpDefaultCaBundle { get; set; }
    public bool IsDenseRows { get; set; } // migrated from the unversioned file
}

public static class PersistenceService
{
    private const int Version = 1;
    private static readonly SemaphoreSlim SaveGate = new(1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static string SettingsPath => Path.Combine(FileSystem.AppDataDirectory, "settings.json");
    private static bool _canSave;

    public static async Task SaveAsync()
    {
        if (!_canSave) return;
        await SaveGate.WaitAsync();
        string? temp = null;
        try
        {
            var php = PhpIntegrationManager.Instance;
            var settings = new AppSettings
            {
                Version = Version, Workspace = UiPreferences.Current,
                MapLocalRules = RuleManager.Instance.GetSnapshot().ToList(),
                SslRules = SslManager.Instance.Rules.ToList(),
                BreakpointRules = BreakpointManager.Instance.SnapshotRules(),
                ThrottleProfileName = ThrottleManager.Instance.CurrentProfile.Name,
                PhpIniPaths = php.PhpIniPaths.ToList(), PhpEnabled = php.IsEnabled, PhpDefaultCaBundle = php.DefaultCaBundlePath
            };
            var path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception ex) { CrashLogger.Log("Save preferences", ex); }
        finally
        {
            if (temp != null)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashLogger.Log("Clean preferences temp", ex); }
            }
            SaveGate.Release();
        }
    }

    public static async Task<string?> LoadAsync()
    {
        try
        {
            var path = SettingsPath;
            if (!File.Exists(path)) { _canSave = true; return null; }
            await using var stream = File.OpenRead(path);
            var settings = await JsonSerializer.DeserializeAsync<AppSettings>(stream) ?? throw new JsonException("Empty settings.");
            if (settings.Version > Version) return "Settings were created by a newer release and will not be overwritten.";
            var workspace = settings.Workspace ?? new UiPreferences { IsDenseRows = settings.IsDenseRows };
            workspace.Favorites ??= new(StringComparer.Ordinal);
            workspace.SavedFilters ??= new(StringComparer.Ordinal);
            if (workspace.Port is <= 0 or > 65535) workspace.Port = 9090;
            if (workspace.RetentionLimit is not (10_000 or 50_000 or 100_000)) workspace.RetentionLimit = 10_000;
            if (workspace.Theme is not ("System" or "Light" or "Dark")) workspace.Theme = "System";
            if (workspace.InspectorLayout is not ("Bottom" or "Right" or "Expanded" or "Hidden")) workspace.InspectorLayout = "Bottom";
            UiPreferences.Current = workspace;
            RuleManager.Instance.ReplaceRules(settings.MapLocalRules ?? []);
            SslManager.Instance.Rules.Clear();
            foreach (var rule in settings.SslRules ?? []) SslManager.Instance.Rules.Add(rule);
            await BreakpointManager.Instance.ReplaceRulesAsync(settings.BreakpointRules);
            var php = PhpIntegrationManager.Instance;
            php.PhpIniPaths.Clear();
            foreach (var ini in settings.PhpIniPaths ?? []) php.PhpIniPaths.Add(ini);
            php.IsEnabled = settings.PhpEnabled;
            php.DefaultCaBundlePath = settings.PhpDefaultCaBundle;
            var throttle = ThrottleManager.Instance;
            if (throttle.Profiles.FirstOrDefault(profile => profile.Name == settings.ThrottleProfileName) is { } selected)
                throttle.CurrentProfile = selected;
            _canSave = true;
            return null;
        }
        catch (Exception ex)
        {
            CrashLogger.Log("Read preferences", ex);
            return "Preferences could not be read. The original file was not overwritten.";
        }
    }
}
