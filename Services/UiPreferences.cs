namespace ProxyGuy.Services;

public sealed class UiPreferences
{
    internal static UiPreferences Current { get; set; } = new();
    public bool IsDenseRows { get; set; }
    public bool SidebarCollapsed { get; set; }
    public double SidebarWidth { get; set; } = 244;
    public double InspectorRatio { get; set; } = .42;
    public string InspectorLayout { get; set; } = "Bottom";
    public string InspectorMode { get; set; } = "Single";
    public double InspectorSecondaryRatio { get; set; } = .5;
    public string Theme { get; set; } = "System";
    public int Port { get; set; } = 9090;
    // Local clients are not routed through ProxyGuy until the user opts in.
    public bool TakeOverSystemProxy { get; set; }
    public int RetentionLimit { get; set; } = TrafficSession.DefaultCapacity;
    public int RetentionAgeMinutes { get; set; }
    public int MemoryBudgetMb { get; set; } = 128;
    public int BodyQuotaMb { get; set; } = 256;
    public ProxyGuy.Models.BodyCaptureOptions? BodyCapture { get; set; }
    public HashSet<string> Favorites { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> SavedFilters { get; set; } = new(StringComparer.Ordinal);
    public List<TrafficColumnPreference> TrafficColumns { get; set; } = [];
    public int WindowX { get; set; }
    public int WindowY { get; set; }
    public int WindowWidth { get; set; }
    public int WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }
}

public sealed record TrafficColumnPreference(string Key, double Width, bool Visible);

