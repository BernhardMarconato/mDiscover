using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using mDiscover.ViewModels;

namespace mDiscover.Views;

public sealed partial class MainPage : Page
{
    public MainViewModel ViewModel { get; }

    public MainPage() : this(App.Current.Services.GetRequiredService<MainViewModel>())
    {
    }

    public MainPage(MainViewModel viewModel)
    {
        NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();

        // Auto-start discovery scan only on initial startup if idle
        if (ViewModel.DiscoveryState == Core.Models.DiscoveryState.Idle)
        {
            _ = ViewModel.StartDiscoveryAsync();
        }
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double minLeftWidth = 260.0;
        const double minRightWidth = 320.0;
        const double sizerWidth = 8.0;

        var availableWidth = e.NewSize.Width;
        if (availableWidth <= 0)
        {
            return;
        }

        var maxAllowedLeft = Math.Max(minLeftWidth, availableWidth - minRightWidth - sizerWidth);
        LeftPaneGrid.MaxWidth = Math.Min(600.0, maxAllowedLeft);

        if (LeftPaneGrid.Width > LeftPaneGrid.MaxWidth)
        {
            ViewModel.Settings.SidebarWidth = LeftPaneGrid.MaxWidth;
        }
    }

    private void OnServiceItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: Grid grid } &&
            grid.Children.OfType<Controls.ServiceCardControl>().FirstOrDefault()?.ViewModel is { } item)
        {
            ViewModel.SelectedService = item;
        }
    }
}
