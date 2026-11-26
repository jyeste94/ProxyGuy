using CommunityToolkit.Mvvm.ComponentModel;

namespace ProxyGuy.Models;

public partial class DomainEntry : ObservableObject
{
    public required string Name { get; init; }
    [ObservableProperty] private int count;
    [ObservableProperty] private int active;
    [ObservableProperty] private int errors;
    [ObservableProperty] private DateTime lastActivity;
    [ObservableProperty] private bool isFavorite;
}
