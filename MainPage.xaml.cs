using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using ProxyGuy.Services;
using ProxyGuy.ViewModels;
#if WINDOWS
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using GridLength = Microsoft.Maui.GridLength;
using GridUnitType = Microsoft.Maui.GridUnitType;
#endif

namespace ProxyGuy;

public partial class MainPage : ContentPage
{
    internal MainViewModel ViewModel { get; }
    private double _dragStart;
#if WINDOWS
    private FrameworkElement? _root;
#endif

    public MainPage(MainViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        BindingContext = viewModel;
        viewModel.PropertyChanged += OnWorkspaceChanged;
        viewModel.FocusSidebarFilterRequested += SidebarControl.FocusFilter;
        viewModel.FocusTrafficFilterRequested += TableControl.FocusFilter;
        viewModel.JumpRequested += TableControl.Jump;
        viewModel.FollowRequested += TableControl.Follow;
        viewModel.RestoreSelectionRequested += TableControl.RestoreSelection;
        viewModel.ProjectionChanging += TableControl.SaveViewport;
        viewModel.ProjectionChanged += TableControl.RestoreViewport;
        viewModel.RealizedRows = () => TableControl.RealizedRowCount;
#if WINDOWS
        TrackMouseSplitter(SidebarDivider, () => UiPreferences.Current.SidebarWidth, ApplySidebarDrag);
        TrackMouseSplitter(BottomDivider, () => UiPreferences.Current.InspectorRatio, ApplyInspectorDrag);
        TrackMouseSplitter(RightDivider, () => UiPreferences.Current.InspectorRatio, ApplyInspectorDrag);
        TrackMouseSplitter(InspectorRowDivider, () => UiPreferences.Current.InspectorSecondaryRatio, ApplyMessageDrag);
        TrackMouseSplitter(InspectorColumnDivider, () => UiPreferences.Current.InspectorSecondaryRatio, ApplyMessageDrag);
#endif
    }

    /// <summary>Shows the local build identity and runtime without exposing build paths.</summary>
    /// <param name="sender">About button.</param>
    /// <param name="args">Click event data.</param>
    private async void OnAboutClicked(object? sender, EventArgs args)
    {
        var app = typeof(MainPage).Assembly;
        var build = app.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var target = app.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        var engine = typeof(Titanium.Web.Proxy.ProxyServer).Assembly.GetName();
        await DisplayAlertAsync("About ProxyGuy",
            $"Build: {build}\nConfiguration: {app.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration}\n" +
            $"Runtime: {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})\n" +
            $"Framework: {target}\nEngine: {engine.Name} {engine.Version}", "Close");
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await ViewModel.InitializeAsync();
        TableControl.LoadColumnPreferences();
        LayoutWorkspace();
#if WINDOWS
        if (_root == null && Handler?.PlatformView is FrameworkElement root)
        {
            _root = root;
            root.KeyDown += OnWindowsKeyDown;
        }
        if (!_restoredPlacement && Window.Handler?.PlatformView is Microsoft.UI.Xaml.Window native)
        {
            _restoredPlacement = true;
            RestorePlacement(native.AppWindow);
        }
#endif
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
#if WINDOWS
        if (_root == null) return;
        _root.KeyDown -= OnWindowsKeyDown;
        _root = null;
#endif
    }

    private void OnWorkspaceChanged(object? sender, PropertyChangedEventArgs eventArgs)
    {
        if (eventArgs.PropertyName is nameof(MainViewModel.InspectorLayout) or nameof(MainViewModel.InspectorMode) or
            nameof(MainViewModel.IsSidebarCollapsed) or nameof(MainViewModel.FocusedMessage))
            LayoutWorkspace();
    }

    private void LayoutWorkspace()
    {
        var preferences = UiPreferences.Current;
        SidebarColumn.Width = ViewModel.IsSidebarCollapsed ? new GridLength(40) : new GridLength(Math.Clamp(preferences.SidebarWidth, 176, 440));
        SidebarDivider.IsVisible = !ViewModel.IsSidebarCollapsed;
        var focus = ViewModel.FocusedMessage;
        var layout = focus is null ? ViewModel.InspectorLayout : "Expanded";
        var bottom = layout == "Bottom";
        var right = layout == "Right";
        var ratio = Math.Clamp(preferences.InspectorRatio, .22, .72);
        PaneTop.Height = bottom ? new GridLength(1 - ratio, GridUnitType.Star) : GridLength.Star;
        PaneBottom.Height = bottom ? new GridLength(ratio, GridUnitType.Star) : new GridLength(0);
        PaneLeft.Width = right ? new GridLength(1 - ratio, GridUnitType.Star) : GridLength.Star;
        PaneRight.Width = right ? new GridLength(ratio, GridUnitType.Star) : new GridLength(0);
        PaneHorizontalGap.Height = new GridLength(bottom ? 6 : 0);
        PaneVerticalGap.Width = new GridLength(right ? 6 : 0);
        TableControl.IsVisible = layout != "Expanded";
        InspectorControl.IsVisible = layout != "Hidden";
        BottomDivider.IsVisible = bottom;
        RightDivider.IsVisible = right;
        Microsoft.Maui.Controls.Grid.SetRow(InspectorControl, bottom ? 2 : 0);
        Microsoft.Maui.Controls.Grid.SetColumn(InspectorControl, right ? 2 : 0);
        var stacked = focus is null && ViewModel.InspectorMode == "Stacked";
        var beside = focus is null && ViewModel.InspectorMode == "Side by side";
        var focusSecondary = focus == "Response" && ViewModel.InspectorMode != "Single";
        var inner = Math.Clamp(preferences.InspectorSecondaryRatio, .22, .78);
        InspectorTop.Height = stacked ? new GridLength(1 - inner, GridUnitType.Star) : GridLength.Star;
        InspectorBottom.Height = stacked ? new GridLength(inner, GridUnitType.Star) : new GridLength(0);
        InspectorLeft.Width = beside ? new GridLength(1 - inner, GridUnitType.Star) : GridLength.Star;
        InspectorRight.Width = beside ? new GridLength(inner, GridUnitType.Star) : new GridLength(0);
        InspectorRowGap.Height = new GridLength(stacked ? 6 : 0);
        InspectorColumnGap.Width = new GridLength(beside ? 6 : 0);
        InspectorRowDivider.IsVisible = stacked;
        InspectorColumnDivider.IsVisible = beside;
        PrimaryInspectorControl.IsVisible = !focusSecondary;
        SecondaryInspectorControl.IsVisible = focusSecondary || stacked || beside;
        Microsoft.Maui.Controls.Grid.SetRow(SecondaryInspectorControl, stacked ? 2 : 0);
        Microsoft.Maui.Controls.Grid.SetColumn(SecondaryInspectorControl, beside ? 2 : 0);
    }

    private void OnSidebarPan(object? sender, PanUpdatedEventArgs e)
    {
        if (e.StatusType == GestureStatus.Started) _dragStart = UiPreferences.Current.SidebarWidth;
        if (e.StatusType == GestureStatus.Running) ApplySidebarDrag(_dragStart, e.TotalX, e.TotalY);
    }

    private void ApplySidebarDrag(double initial, double x, double y)
    {
        UiPreferences.Current.SidebarWidth = Math.Clamp(initial + x, 176, 440);
        LayoutWorkspace();
    }

    private void OnInspectorPan(object? sender, PanUpdatedEventArgs e)
    {
        if (e.StatusType == GestureStatus.Started) _dragStart = UiPreferences.Current.InspectorRatio;
        if (e.StatusType == GestureStatus.Running) ApplyInspectorDrag(_dragStart, e.TotalX, e.TotalY);
    }

    private void ApplyInspectorDrag(double initial, double x, double y)
    {
        var bottom = ViewModel.InspectorLayout == "Bottom";
        var size = bottom ? Panes.Height : Panes.Width;
        if (size <= 0) return;
        UiPreferences.Current.InspectorRatio = Math.Clamp(initial - (bottom ? y : x) / size, .22, .72);
        LayoutWorkspace();
    }

    private void OnMessagePan(object? sender, PanUpdatedEventArgs e)
    {
        if (e.StatusType == GestureStatus.Started) _dragStart = UiPreferences.Current.InspectorSecondaryRatio;
        if (e.StatusType == GestureStatus.Running) ApplyMessageDrag(_dragStart, e.TotalX, e.TotalY);
    }

    private void ApplyMessageDrag(double initial, double x, double y)
    {
        var stacked = ViewModel.InspectorMode == "Stacked";
        var size = stacked ? InspectorControl.Height : InspectorControl.Width;
        if (size <= 0) return;
        UiPreferences.Current.InspectorSecondaryRatio = Math.Clamp(initial - (stacked ? y : x) / size, .22, .78);
        LayoutWorkspace();
    }

    private void OnThemeClicked(object? sender, EventArgs e)
    {
        if (sender is Button { Text: "System" or "Light" or "Dark" } button) ViewModel.Theme = button.Text;
    }

#if WINDOWS
    private bool _restoredPlacement;

    private void TrackMouseSplitter(BoxView divider, Func<double> getInitial, Action<double, double, double> apply)
    {
        divider.HandlerChanged += (_, _) =>
        {
            if (divider.Handler?.PlatformView is not UIElement element) return;
            uint? pointer = null;
            double startX = 0, startY = 0, original = 0;
            element.PointerPressed += (_, args) =>
            {
                if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
                var point = args.GetCurrentPoint(_root);
                if (!point.Properties.IsLeftButtonPressed || !element.CapturePointer(args.Pointer)) return;
                pointer = args.Pointer.PointerId;
                startX = point.Position.X; startY = point.Position.Y; original = getInitial();
                args.Handled = true;
            };
            element.PointerMoved += (_, args) =>
            {
                if (pointer != args.Pointer.PointerId) return;
                var position = args.GetCurrentPoint(_root).Position;
                apply(original, position.X - startX, position.Y - startY);
                args.Handled = true;
            };
            element.PointerReleased += (_, args) =>
            {
                if (pointer != args.Pointer.PointerId) return;
                pointer = null;
                element.ReleasePointerCapture(args.Pointer);
                args.Handled = true;
            };
            element.PointerCaptureLost += (_, _) => pointer = null;
        };
    }

    private static void RestorePlacement(Microsoft.UI.Windowing.AppWindow window)
    {
        var prefs = UiPreferences.Current;
        if (prefs.WindowWidth >= 700 && prefs.WindowHeight >= 500)
        {
            var location = new Windows.Graphics.PointInt32(prefs.WindowX, prefs.WindowY);
            var display = Microsoft.UI.Windowing.DisplayArea.GetFromPoint(location, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest);
            var area = display.WorkArea;
            var width = Math.Min(prefs.WindowWidth, area.Width);
            var height = Math.Min(prefs.WindowHeight, area.Height);
            window.MoveAndResize(new Windows.Graphics.RectInt32(
                Math.Clamp(location.X, area.X, area.X + area.Width - width),
                Math.Clamp(location.Y, area.Y, area.Y + area.Height - height), width, height));
        }
        if (prefs.WindowMaximized && window.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.Maximize();
    }

    private static bool KeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void OnWindowsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var control = KeyDown(VirtualKey.Control);
        var shift = KeyDown(VirtualKey.Shift);
        if (e.OriginalSource is Microsoft.UI.Xaml.Controls.TextBox or Microsoft.UI.Xaml.Controls.PasswordBox &&
            !(control && e.Key == VirtualKey.F)) return;

        System.Windows.Input.ICommand? command = e.Key switch
        {
            VirtualKey.F when control && shift => ViewModel.FocusSidebarFilterCommand,
            VirtualKey.F when control => ViewModel.FocusTrafficFilterCommand,
            VirtualKey.N when control => ViewModel.ComposeRequestCommand,
            VirtualKey.R when control => ViewModel.OpenComposerCommand,
            VirtualKey.C when control && shift => ViewModel.CopyCurlCommand,
            VirtualKey.L when control => ViewModel.ClearCommand,
            VirtualKey.B when control => ViewModel.ToggleSidebarCommand,
            VirtualKey.S when control => ViewModel.SaveSessionHarCommand,
            VirtualKey.D when control && shift => ViewModel.ToggleRowDensityCommand,
            VirtualKey.Delete => ViewModel.DeleteSelectedCommand,
            VirtualKey.Home => ViewModel.JumpToFirstCommand,
            VirtualKey.End => ViewModel.JumpToLatestCommand,
            _ => null
        };
        if (command?.CanExecute(null) != true) return;
        e.Handled = true;
        command.Execute(null);
    }
#endif
}
