using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using mDiscover.Core.Interfaces;
using mDiscover.Core.Models;

namespace mDiscover.ViewModels.Services;

/// <summary>
/// Manages the live dictionary of discovered DNS-SD services, listens to engine events,
/// handles debounced UI synchronization, and maintains observable presentation collections.
/// </summary>
public partial class DiscoveredServiceRegistry : ObservableObject, IDisposable
{
    /// <summary>
    /// Interval at which discovery events are coalesced into a single UI-thread synchronization pass.
    /// </summary>
    public static readonly TimeSpan UiBatchInterval = TimeSpan.FromMilliseconds(200);

    private readonly IServiceDiscoveryEngine _engine;
    private readonly IDispatcherService _dispatcher;
    private readonly IClipboardService _clipboardService;
    private readonly IUriLauncherService _launcherService;
    private readonly IExportService _exportService;
    private readonly ILogger<DiscoveredServiceRegistry> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _uiUpdateTimer;

    private readonly ConcurrentDictionary<string, DiscoveredServiceViewModel> _servicesMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DiscoveredServiceViewModel> _pendingModelUpdates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DiscoveredServiceViewModel> _pendingLostUpdates = new(StringComparer.OrdinalIgnoreCase);
    private int _isUiUpdateScheduled;

    // Last filter state cached for automatic background re-filtering on discovery events
    private string? _currentSearchText;
    private ServiceCategory? _currentCategory;
    private GroupingMode _currentGrouping = GroupingMode.ByHost;
    private ServiceSortMode _currentSortMode = ServiceSortMode.Name;
    private bool _currentIsSortDescending;
    private bool _isDiscovering;

    public ObservableCollection<DiscoveredServiceViewModel> FilteredServices { get; } = [];
    public ObservableCollection<ServiceGroupViewModel> GroupedServices { get; } = [];
    public ObservableCollection<ServiceCategory> Categories { get; } = [];

    [ObservableProperty]
    public partial DiscoveryStats Stats { get; private set; } = new();

    [ObservableProperty]
    public partial bool HasDiscoveredItems { get; private set; }

    [ObservableProperty]
    public partial bool HasAnyDiscoveredServices { get; private set; }

    [ObservableProperty]
    public partial bool IsInitialDiscoveryLoading { get; private set; }

    [ObservableProperty]
    public partial bool IsNoSearchResults { get; private set; }

    public ICollection<DiscoveredServiceViewModel> AllServices => _servicesMap.Values;

    public DiscoveredServiceRegistry(
        IServiceDiscoveryEngine engine,
        IDispatcherService dispatcher,
        IClipboardService clipboardService,
        IUriLauncherService launcherService,
        IExportService exportService,
        ILogger<DiscoveredServiceRegistry> logger,
        TimeProvider timeProvider)
    {
        _engine = engine;
        _dispatcher = dispatcher;
        _clipboardService = clipboardService;
        _launcherService = launcherService;
        _exportService = exportService;
        _logger = logger;
        _timeProvider = timeProvider;

        _uiUpdateTimer = _timeProvider.CreateTimer(
            _ =>
            {
                Interlocked.Exchange(ref _isUiUpdateScheduled, 0);
                _dispatcher.Enqueue(FlushPendingUiUpdates);
            },
            null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        _engine.ServiceDiscovered += OnServiceDiscovered;
        _engine.ServiceUpdated += OnServiceUpdated;
        _engine.ServiceLost += OnServiceLost;
    }

    /// <summary>
    /// Applies the specified filter, sort, and grouping parameters to the active services collection.
    /// </summary>
    public void ApplyFilters(
        string? searchText,
        ServiceCategory? category,
        GroupingMode grouping,
        ServiceSortMode sortMode,
        bool isSortDescending,
        bool isDiscovering)
    {
        _currentSearchText = searchText;
        _currentCategory = category;
        _currentGrouping = grouping;
        _currentSortMode = sortMode;
        _currentIsSortDescending = isSortDescending;
        _isDiscovering = isDiscovering;

        ApplyFiltersAndSync();
    }

    /// <summary>
    /// Updates the discovery state for loading/empty state calculations.
    /// </summary>
    public void SetDiscoveringState(bool isDiscovering)
    {
        _isDiscovering = isDiscovering;
        UpdateEmptyAndLoadingStates();
    }

    /// <summary>
    /// Clears all discovered services and resets presentation collections.
    /// </summary>
    public void Clear()
    {
        _uiUpdateTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Interlocked.Exchange(ref _isUiUpdateScheduled, 0);
        _pendingModelUpdates.Clear();
        _pendingLostUpdates.Clear();
        _servicesMap.Clear();
        FilteredServices.Clear();
        GroupedServices.Clear();
        Categories.Clear();
        UpdateStats();
        UpdateEmptyAndLoadingStates();
    }

    private void OnServiceDiscovered(IDnsSdDiscoveryProvider? sender, ServiceDiscoveredEventArgs e)
    {
        _logger.LogDebug("Service discovered: {Id} ({Type})", e.Service.Id, e.Service.ServiceType);
        var vm = new DiscoveredServiceViewModel(e.Service, _clipboardService, _launcherService, _engine, _exportService);
        _servicesMap[e.Service.Id] = vm;
        ScheduleUiUpdate();
    }

    private void OnServiceUpdated(IDnsSdDiscoveryProvider? sender, ServiceUpdatedEventArgs e)
    {
        _logger.LogDebug("Service updated: {Id} ({Type})", e.Service.Id, e.Service.ServiceType);
        if (_servicesMap.TryGetValue(e.Service.Id, out var existing))
        {
            _pendingModelUpdates[e.Service.Id] = existing;
        }
        else
        {
            var vm = new DiscoveredServiceViewModel(e.Service, _clipboardService, _launcherService, _engine, _exportService);
            _servicesMap[e.Service.Id] = vm;
        }
        ScheduleUiUpdate();
    }

    private void OnServiceLost(IDnsSdDiscoveryProvider? sender, ServiceLostEventArgs e)
    {
        _logger.LogInformation("Service lost: {Id}", e.ServiceId);
        if (_servicesMap.TryGetValue(e.ServiceId, out var vm))
        {
            _pendingLostUpdates[e.ServiceId] = vm;
            ScheduleUiUpdate();
        }
    }

    private void ScheduleUiUpdate()
    {
        if (Interlocked.CompareExchange(ref _isUiUpdateScheduled, 1, 0) == 0)
        {
            _uiUpdateTimer.Change(UiBatchInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void FlushPendingUiUpdates()
    {
        foreach (var key in _pendingModelUpdates.Keys)
        {
            if (_pendingModelUpdates.TryRemove(key, out var vm))
            {
                vm.UpdateFromModel();
            }
        }

        foreach (var key in _pendingLostUpdates.Keys)
        {
            if (_pendingLostUpdates.TryRemove(key, out var vm))
            {
                vm.IsOnline = false;
            }
        }

        ApplyFiltersAndSync();
        UpdateStats();
    }

    private void ApplyFiltersAndSync()
    {
        var filtered = ServiceGroupingPipeline.Filter(_servicesMap.Values, _currentSearchText, _currentCategory).ToList();

        ServiceGroupingPipeline.SyncCollections(
            GroupedServices,
            FilteredServices,
            filtered,
            _currentGrouping,
            _currentSortMode,
            _currentIsSortDescending);

        UpdateEmptyAndLoadingStates();
    }

    private void UpdateEmptyAndLoadingStates()
    {
        HasAnyDiscoveredServices = !_servicesMap.IsEmpty;
        HasDiscoveredItems = FilteredServices.Count > 0;
        IsInitialDiscoveryLoading = FilteredServices.Count == 0 && _servicesMap.IsEmpty && _isDiscovering;
        IsNoSearchResults = FilteredServices.Count == 0 && !IsInitialDiscoveryLoading;
    }

    private void UpdateStats()
    {
        var servicesCount = 0;
        var distinctTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinctHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var distinctCategories = new HashSet<ServiceCategory>();

        foreach (var s in _servicesMap.Values)
        {
            distinctCategories.Add(s.Category);

            if (s.IsOnline)
            {
                servicesCount++;
                distinctTypes.Add(s.ServiceType);
                distinctHosts.Add(s.PrimaryIp);
            }
        }

        Stats = new DiscoveryStats(servicesCount, distinctTypes.Count, distinctHosts.Count);

        var cats = distinctCategories
            .OrderBy(c => c.ToString())
            .ToList();

        if (!cats.SequenceEqual(Categories))
        {
            Categories.Clear();
            foreach (var c in cats)
                Categories.Add(c);
        }

        UpdateEmptyAndLoadingStates();
    }

    public void Dispose()
    {
        _engine.ServiceDiscovered -= OnServiceDiscovered;
        _engine.ServiceUpdated -= OnServiceUpdated;
        _engine.ServiceLost -= OnServiceLost;
        _uiUpdateTimer.Dispose();
        GC.SuppressFinalize(this);
    }
}
