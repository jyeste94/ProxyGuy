using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ProxyGuy.Models;

public partial class RequestItem : ObservableObject
{
    internal RequestInfo Snapshot { get; private set; }
    public long Id => Snapshot.Sequence;
    public string Url => Snapshot.Url;
    public string Method => Snapshot.Method;
    public string Host => Snapshot.Domain;
    public string Path => Snapshot.Authority.Path;
    public string Protocol => Snapshot.Protocol;
    public string RequestSize => Snapshot.RequestSizeBytes < 0 ? "—" : Snapshot.RequestSizeBytes.ToString("N0", CultureInfo.CurrentCulture);
    public string Tool => Snapshot.Status is "Mocked" or "Paused" ? Snapshot.Status : "";
    public DateTime Time => Snapshot.Time.ToLocalTime();
    public string RequestLabel => Snapshot.IsPinned ? "★" : Snapshot.IsActive ? "●" :
        Snapshot.IsError && Snapshot.StatusCode == 0 ? "!" : "";

    [ObservableProperty] private string status = "";
    [ObservableProperty] private int? code;
    [ObservableProperty] private string duration = "";
    [ObservableProperty] private string ttfb = "";
    [ObservableProperty] private string size = "";
    [ObservableProperty] private string contentType = "";
    [ObservableProperty] private bool isActive;
    [ObservableProperty] private bool isError;
    [ObservableProperty] private bool isPinned;

    internal RequestItem(RequestInfo snapshot)
    {
        Snapshot = snapshot;
        Apply(snapshot);
    }

    internal void Apply(RequestInfo snapshot)
    {
        var label = RequestLabel;
        var previous = Snapshot;
        Snapshot = snapshot;
        Status = snapshot.Status;
        Code = snapshot.StatusCode > 0 ? snapshot.StatusCode : null;
        Duration = FormatTime(snapshot.Duration);
        Ttfb = FormatTime(snapshot.Ttfb);
        Size = snapshot.ResponseSizeBytes < 0 ? "—" :
            snapshot.ResponseSizeBytes.ToString("N0", CultureInfo.CurrentCulture);
        ContentType = snapshot.ResponsePayload.ContentType ?? "";
        IsActive = snapshot.IsActive;
        IsError = snapshot.IsError;
        IsPinned = snapshot.IsPinned;
        if (label != RequestLabel) OnPropertyChanged(nameof(RequestLabel));
        if (previous.RequestSizeBytes != snapshot.RequestSizeBytes) OnPropertyChanged(nameof(RequestSize));
        if (!string.Equals(previous.Status, snapshot.Status, StringComparison.Ordinal)) OnPropertyChanged(nameof(Tool));
    }

    private static string FormatTime(TimeSpan? time) => time is { } measured ? $"{measured.TotalMilliseconds:F0} ms" : "—";
}
