using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ProxyGuy.Models;

public partial class RequestItem : ObservableObject
{
    internal RequestInfo Snapshot { get; private set; }
    private static readonly PropertyChangedEventArgs DurationChanged = new(nameof(Duration));
    private static readonly PropertyChangedEventArgs TtfbChanged = new(nameof(Ttfb));
    private static readonly PropertyChangedEventArgs SizeChanged = new(nameof(Size));
    private string? _durationText, _ttfbText, _sizeText;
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
    public string Duration => _durationText ??= FormatTime(Snapshot.Duration);
    public string Ttfb => _ttfbText ??= FormatTime(Snapshot.Ttfb);
    public string Size => _sizeText ??= Snapshot.ResponseSizeBytes < 0 ? "—" :
        Snapshot.ResponseSizeBytes.ToString("N0", CultureInfo.CurrentCulture);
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
        // Filter reprojections build all row models, but WinUI reads formatted text only for realized rows.
        if (previous.Duration != snapshot.Duration)
        {
            _durationText = null;
            OnPropertyChanged(DurationChanged);
        }
        if (previous.Ttfb != snapshot.Ttfb)
        {
            _ttfbText = null;
            OnPropertyChanged(TtfbChanged);
        }
        if (previous.ResponseSizeBytes != snapshot.ResponseSizeBytes)
        {
            _sizeText = null;
            OnPropertyChanged(SizeChanged);
        }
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
