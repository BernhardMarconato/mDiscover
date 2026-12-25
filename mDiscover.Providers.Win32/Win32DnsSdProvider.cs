using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using mDiscover.Core.Common;
using mDiscover.Core.Extensions;
using mDiscover.Core.Helpers;
using mDiscover.Core.Interfaces;
using mDiscover.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.NetworkManagement.Dns;

namespace mDiscover.Providers.Win32;

/// <summary>
/// Native Windows DNS-SD discovery provider using the Win32 DNS API (<c>DnsServiceBrowse</c>, <c>DnsServiceResolve</c>).
/// Supports high-performance asynchronous wildcard meta-queries and native mDNS response caching.
/// </summary>
public class Win32DnsSdProvider : IDnsSdDiscoveryProvider
{
    public bool SupportsWildcardDiscovery => true;

    private const int MaxConcurrentResolves = 16;
    private static readonly TimeSpan _resolveTimeout = TimeSpan.FromSeconds(8);
    private readonly TimeProvider _timeProvider;
    private static ILogger<Win32DnsSdProvider> _logger = NullLogger<Win32DnsSdProvider>.Instance;
    private static Win32DnsSdProvider? _currentInstance;

    private DiscoveryState _state = DiscoveryState.Idle;

    public DiscoveryState State
    {
        get => _state;
        private set => SetState(value);
    }

    private void SetState(DiscoveryState newState, string? statusMessage = null, DiscoveryErrorInfo? errorInfo = null)
    {
        if (_state != newState || statusMessage != null || errorInfo != null)
        {
            _state = newState;
            StateChanged?.Invoke(this, new DiscoveryStateChangedEventArgs(newState, statusMessage, errorInfo));
        }
    }

    public event EventHandler<IDnsSdDiscoveryProvider, ServiceDiscoveredEventArgs>? ServiceDiscovered;
    public event EventHandler<IDnsSdDiscoveryProvider, ServiceUpdatedEventArgs>? ServiceUpdated;
    public event EventHandler<IDnsSdDiscoveryProvider, ServiceLostEventArgs>? ServiceLost;
    public event EventHandler<IDnsSdDiscoveryProvider, DiscoveryStateChangedEventArgs>? StateChanged;

    private readonly ConcurrentDictionary<string, DiscoveredService> _discoveredServices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, nint> _activeBrowseRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, nint> _activeBrowseCancels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, nint> _activeResolveRequests = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, nint> _activeResolveCancels = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _resolveTimeouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _discoveredTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<string> _pendingResolves = new();
    private readonly ConcurrentDictionary<string, byte> _queuedOrActiveResolves = new(StringComparer.OrdinalIgnoreCase);

    private readonly Lock _lock = new();
    private readonly Lock _resolveQueueLock = new();
    private CancellationTokenSource? _sessionCts;

    private CancellationToken GetSessionToken()
    {
        var cts = Volatile.Read(ref _sessionCts);
        if (cts == null)
        {
            return new CancellationToken(canceled: true);
        }

        try
        {
            return cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true);
        }
    }

    public Win32DnsSdProvider(TimeProvider? timeProvider = null, ILogger<Win32DnsSdProvider>? logger = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<Win32DnsSdProvider>.Instance;
        _currentInstance = this;
    }

    public Task StartDiscoveryAsync(DiscoveryOptions options, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            StopInternal();

            lock (_lock)
            {
                _currentInstance = this;
                _discoveredServices.Clear();
                _discoveredTypes.Clear();
                Volatile.Write(ref _sessionCts, new CancellationTokenSource());
                State = DiscoveryState.Discovering;

                if (options.TargetServiceTypes != null && options.TargetServiceTypes.Count > 0)
                {
                    _logger.LogInformation("Starting Win32 DNS-SD discovery with {Count} targeted service types (InterfaceIndex=0)", options.TargetServiceTypes.Count);
                    foreach (var serviceType in options.TargetServiceTypes)
                    {
                        BrowseServiceType(serviceType, isPrimaryBrowse: true);
                    }
                }
                else if (options.Mode == DiscoveryMode.Hybrid)
                {
                    _logger.LogInformation("Starting Win32 DNS-SD Hybrid discovery (Meta + Common scan types, InterfaceIndex=0)");
                    BrowseMetaServices();

                    foreach (var commonType in WellKnownServiceCatalog.CommonScanTypes)
                    {
                        if (DnsSdNameValidator.TryNormalizeServiceType(commonType, out var normalizedType) &&
                            _discoveredTypes.TryAdd(normalizedType, 0))
                        {
                            BrowseServiceType(normalizedType, isPrimaryBrowse: false);
                        }
                    }
                }
                else
                {
                    _logger.LogInformation("Starting Win32 DNS-SD Recursive Wildcard meta-discovery (InterfaceIndex=0)");
                    BrowseMetaServices();
                }
            }
        }, ct);
    }

    private unsafe void BrowseMetaServices()
    {
        const string key = "_services._dns-sd._udp.local";
        if (_activeBrowseCancels.ContainsKey(key))
            return;

        try
        {
            var pQueryName = Marshal.StringToHGlobalUni(key);
            var pReq = (DNS_SERVICE_BROWSE_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_BROWSE_REQUEST));
            var pCancel = (DNS_SERVICE_CANCEL*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_CANCEL));

            pReq->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            pReq->InterfaceIndex = 0; // Canonical 0 = all interfaces
            pReq->QueryName = new PCWSTR((char*)pQueryName);
            pReq->Anonymous.pBrowseCallback = &StaticMetaBrowseCallback;
            pReq->pQueryContext = null;

            _activeBrowseRequests[key] = (nint)pReq;
            _activeBrowseCancels[key] = (nint)pCancel;

            var dnsStatus = PInvoke.DnsServiceBrowse(in *pReq, ref *pCancel);
            if (dnsStatus is not (int)WIN32_ERROR.NO_ERROR and not PInvoke.DNS_REQUEST_PENDING)
            {
                var hr = PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)dnsStatus);
                hr.ThrowOnFailure();
            }
            else
            {
                _logger.LogDebug("DnsServiceResolve for meta-services scheduled");
            }
        }
        catch (Exception ex)
        {
            CleanupBrowseRequest(key, cancelInFlight: false);
            _logger.LogError(ex, "Failed to start meta-services browse");
            var (detailedMessage, errorInfo) = CreateBrowseError(ex);
            SetState(DiscoveryState.Error, detailedMessage, errorInfo);
            throw new InvalidOperationException(detailedMessage, ex);
        }
    }

    private unsafe void BrowseServiceType(string serviceType, bool isPrimaryBrowse = false)
    {
        if (!DnsSdNameValidator.TryNormalizeServiceType(serviceType, out var cleanType))
        {
            _logger.LogDebug("Ignoring invalid DNS-SD service type PTR: '{ServiceType}'", serviceType);
            return;
        }

        if (GetSessionToken().IsCancellationRequested)
            return;

        if (_activeBrowseCancels.ContainsKey(cleanType))
            return;

        try
        {
            var pQueryName = Marshal.StringToHGlobalUni(cleanType);
            var pReq = (DNS_SERVICE_BROWSE_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_BROWSE_REQUEST));
            var pCancel = (DNS_SERVICE_CANCEL*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_CANCEL));

            pReq->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            pReq->InterfaceIndex = 0; // Canonical 0 = all interfaces
            pReq->QueryName = new PCWSTR((char*)pQueryName);
            pReq->Anonymous.pBrowseCallback = &StaticTypeBrowseCallback;
            pReq->pQueryContext = null;

            _activeBrowseRequests[cleanType] = (nint)pReq;
            _activeBrowseCancels[cleanType] = (nint)pCancel;

            var dnsStatus = PInvoke.DnsServiceBrowse(in *pReq, ref *pCancel);
            if (dnsStatus is not (int)WIN32_ERROR.NO_ERROR and not PInvoke.DNS_REQUEST_PENDING)
            {
                var hr = PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)dnsStatus);
                hr.ThrowOnFailure();
            }
            else
            {
                _logger.LogDebug("DnsServiceBrowse for '{ServiceType}' scheduled", cleanType);
            }
        }
        catch (Exception ex)
        {
            CleanupBrowseRequest(cleanType, cancelInFlight: false);

            if (isPrimaryBrowse || DnsCacheRegistryHelper.IsMdnsDisabledInRegistry())
            {
                _logger.LogError(ex, "Failed to browse service type '{ServiceType}'", cleanType);
                var (detailedMessage, errorInfo) = CreateBrowseError(ex, cleanType);
                SetState(DiscoveryState.Error, detailedMessage, errorInfo);
                throw new InvalidOperationException(detailedMessage, ex);
            }

            _logger.LogWarning(ex, "Skipping failed secondary browse for service type '{ServiceType}' (HRESULT: 0x{Hr:X8})", cleanType, ex.HResult);
        }
    }

    private unsafe void CleanupBrowseRequest(string key, bool cancelInFlight)
    {
        if (_activeBrowseCancels.TryRemove(key, out var pCancelInt))
        {
            var pCancel = (DNS_SERVICE_CANCEL*)pCancelInt;
            try
            {
                if (cancelInFlight && pCancel != null)
                {
                    var dnsStatus = PInvoke.DnsServiceBrowseCancel(in *pCancel);
                    var hr = PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)dnsStatus);
                    hr.ThrowOnFailure();
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Exception cancelling browse for '{Key}'", key);
            }
            finally
            {
                if (pCancel != null)
                {
                    NativeMemory.Free(pCancel);
                }
            }
        }

        if (_activeBrowseRequests.TryRemove(key, out var pReqInt))
        {
            var pReq = (DNS_SERVICE_BROWSE_REQUEST*)pReqInt;
            if (pReq != null)
            {
                if (pReq->QueryName.Value != null)
                {
                    Marshal.FreeHGlobal((nint)pReq->QueryName.Value);
                }
                NativeMemory.Free(pReq);
            }
        }
    }

    private static (string Message, DiscoveryErrorInfo ErrorInfo) CreateBrowseError(Exception ex, string? serviceType = null)
    {
        var hr = ex.HResult;
        var prefix = string.IsNullOrWhiteSpace(serviceType)
            ? "Win32 DnsServiceBrowse"
            : $"Win32 DnsServiceBrowse ('{serviceType}')";

        if (DnsCacheRegistryHelper.IsMdnsDisabledInRegistry())
        {
            var errorInfo = new DiscoveryErrorInfo(
                DiscoveryFailureReason.MdnsDisabledInRegistry,
                ProviderId: "win32",
                ServiceType: serviceType,
                HResult: hr);
            var hrSuffix = hr != 0 ? $" (HRESULT: 0x{hr:X8})" : string.Empty;
            return ($"{prefix}: Windows mDNS is disabled in system registry{hrSuffix}.", errorInfo);
        }

        var generalInfo = new DiscoveryErrorInfo(
            DiscoveryFailureReason.QueryFailed,
            ProviderId: "win32",
            ServiceType: serviceType,
            HResult: hr,
            Details: ex.Message);
        return ($"{prefix} failed: {ex.Message} (HRESULT: 0x{hr:X8})", generalInfo);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void StaticMetaBrowseCallback(uint status, void* pQueryContext, DNS_RECORDW* pDnsRecord) => _currentInstance?.HandleMetaBrowseRecord(status, pQueryContext, pDnsRecord);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void StaticTypeBrowseCallback(uint status, void* pQueryContext, DNS_RECORDW* pDnsRecord) => _currentInstance?.HandleTypeBrowseRecord(status, pQueryContext, pDnsRecord);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe void StaticResolveCallback(uint status, void* pQueryContext, DNS_SERVICE_INSTANCE* pInstance) => _currentInstance?.HandleResolvedInstance(status, pQueryContext, pInstance);

    private unsafe void HandleMetaBrowseRecord(uint status, void* pQueryContext, DNS_RECORDW* pDnsRecord)
    {
        if (pDnsRecord == null)
            return;

        try
        {
            var sessionToken = GetSessionToken();
            if (sessionToken.IsCancellationRequested)
                return;

            var curr = pDnsRecord;
            while (curr != null)
            {
                if (sessionToken.IsCancellationRequested)
                    break;

                if (curr->wType == (ushort)PInvoke.DNS_TYPE_PTR)
                {
                    var pNameHost = curr->Data.PTR.pNameHost;
                    if (pNameHost.Value != null)
                    {
                        var serviceType = new string(pNameHost.Value);
                        if (DnsSdNameValidator.TryNormalizeServiceType(serviceType, out var cleanType))
                        {
                            if (_discoveredTypes.TryAdd(cleanType, 0))
                            {
                                _logger.LogInformation("Discovered advertised DNS-SD service type: '{ServiceType}' -> Recursively scanning instances", cleanType);
                                BrowseServiceType(cleanType, isPrimaryBrowse: false);
                            }

                            if (DnsSdNameValidator.TryExtractBaseServiceType(cleanType, out var baseType) &&
                                _discoveredTypes.TryAdd(baseType, 0))
                            {
                                _logger.LogInformation("Discovered base DNS-SD service type from subtype: '{BaseType}'", baseType);
                                BrowseServiceType(baseType, isPrimaryBrowse: false);
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(serviceType))
                        {
                            _logger.LogDebug("Ignoring invalid meta-browse PTR record: '{ServiceType}'", serviceType);
                        }
                    }
                }
                curr = curr->pNext;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing meta browse record");
        }
        finally
        {
            try
            {
                PInvoke.DnsFree(pDnsRecord, DNS_FREE_TYPE.DnsFreeRecordList);
            }
            catch { }
        }
    }

    private unsafe void HandleTypeBrowseRecord(uint status, void* pQueryContext, DNS_RECORDW* pDnsRecord)
    {
        if (pDnsRecord == null)
            return;

        try
        {
            var sessionToken = GetSessionToken();
            if (sessionToken.IsCancellationRequested)
                return;

            var curr = pDnsRecord;
            while (curr != null)
            {
                if (sessionToken.IsCancellationRequested)
                    break;

                if (curr->wType == (ushort)PInvoke.DNS_TYPE_PTR)
                {
                    var pNameHost = curr->Data.PTR.pNameHost;
                    if (pNameHost.Value != null)
                    {
                        var fullInstancePath = new string(pNameHost.Value);
                        if (DnsSdNameValidator.IsValidInstancePath(fullInstancePath))
                        {
                            var (instanceName, serviceType, domain) = ParseFullInstancePath(fullInstancePath);

                            // Process valid instance paths (ignore bare service types without an instance name)
                            if (!string.IsNullOrWhiteSpace(instanceName))
                            {
                                var serviceId = fullInstancePath;

                                // RFC 6762 Section 10.1: Goodbye packets send PTR with TTL = 0 when departing
                                if (curr->dwTtl == 0)
                                {
                                    if (_discoveredServices.TryGetValue(serviceId, out var existing))
                                    {
                                        existing.IsOnline = false;
                                        existing.LastSeen = (_currentInstance?._timeProvider ?? TimeProvider.System).GetUtcNow();
                                        _logger.LogInformation("Service departed network (Goodbye packet): '{InstancePath}'", fullInstancePath);
                                        ServiceLost?.Invoke(this, new ServiceLostEventArgs(serviceId));
                                    }
                                }
                                else
                                {
                                    var now = (_currentInstance?._timeProvider ?? TimeProvider.System).GetUtcNow();
                                    var initialService = new DiscoveredService
                                    {
                                        Id = serviceId,
                                        InstanceName = instanceName,
                                        ServiceType = serviceType,
                                        Domain = domain,
                                        ProviderId = "win32",
                                        IsOnline = true,
                                        FirstSeen = now,
                                        LastSeen = now
                                    };

                                    if (_discoveredServices.TryAdd(initialService.Id, initialService))
                                    {
                                        _logger.LogInformation("Discovered service instance: '{InstancePath}'", fullInstancePath);
                                        ServiceDiscovered?.Invoke(this, new ServiceDiscoveredEventArgs(initialService));
                                        EnqueueResolveServiceInstance(fullInstancePath);
                                    }
                                    else
                                    {
                                        if (_discoveredServices.TryGetValue(initialService.Id, out var existing))
                                        {
                                            existing.LastSeen = now;
                                            existing.IsOnline = true;
                                        }
                                    }
                                }
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(fullInstancePath))
                        {
                            _logger.LogDebug("Ignoring invalid instance PTR record: '{InstancePath}'", fullInstancePath);
                        }
                    }
                }
                curr = curr->pNext;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing type browse record");
        }
        finally
        {
            try
            {
                PInvoke.DnsFree(pDnsRecord, DNS_FREE_TYPE.DnsFreeRecordList);
            }
            catch { }
        }
    }

    private unsafe void CleanupResolveRequest(string fullInstancePath, bool cancelInFlight = true, bool drainQueue = true)
    {
        if (_resolveTimeouts.TryRemove(fullInstancePath, out var timeoutCts))
        {
            try
            {
                timeoutCts.Cancel();
                timeoutCts.Dispose();
            }
            catch { }
        }

        if (_activeResolveCancels.TryRemove(fullInstancePath, out var pCancelInt))
        {
            var pCancel = (DNS_SERVICE_CANCEL*)pCancelInt;
            try
            {
                if (cancelInFlight && pCancel != null)
                {
                    var dnsStatus = PInvoke.DnsServiceResolveCancel(in *pCancel);
                    var hr = PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)dnsStatus);
                    hr.ThrowOnFailure();
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Exception cancelling resolve for '{Instance}'", fullInstancePath);
            }
            finally
            {
                if (pCancel != null)
                {
                    NativeMemory.Free(pCancel);
                }
            }
        }

        if (_activeResolveRequests.TryRemove(fullInstancePath, out var pReqInt))
        {
            var pReq = (DNS_SERVICE_RESOLVE_REQUEST*)pReqInt;
            try
            {
                if (pReq != null && pReq->QueryName.Value != null)
                {
                    Marshal.FreeHGlobal((nint)pReq->QueryName.Value);
                }
            }
            finally
            {
                if (pReq != null)
                {
                    NativeMemory.Free(pReq);
                }
            }
        }

        _queuedOrActiveResolves.TryRemove(fullInstancePath, out _);

        if (drainQueue)
        {
            DrainResolveQueue();
        }
    }

    private void EnqueueResolveServiceInstance(string fullInstancePath)
    {
        if (GetSessionToken().IsCancellationRequested)
            return;

        if (!_queuedOrActiveResolves.TryAdd(fullInstancePath, 0))
            return;

        _pendingResolves.Enqueue(fullInstancePath);
        DrainResolveQueue();
    }

    private void DrainResolveQueue()
    {
        var sessionToken = GetSessionToken();
        if (sessionToken.IsCancellationRequested)
            return;

        lock (_resolveQueueLock)
        {
            while (!sessionToken.IsCancellationRequested &&
                   _activeResolveCancels.Count < MaxConcurrentResolves &&
                   _pendingResolves.TryDequeue(out var nextInstancePath))
            {
                StartResolveServiceInstance(nextInstancePath, sessionToken);
            }
        }
    }

    private void HandleResolutionTimeoutOrFailure(string fullInstancePath, ResolutionFailureReason reason, string? details = null, bool cancelInFlight = true)
    {
        CleanupResolveRequest(fullInstancePath, cancelInFlight: cancelInFlight);

        var sessionToken = GetSessionToken();
        if (sessionToken.IsCancellationRequested)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (sessionToken.IsCancellationRequested)
                    return;

                if (_discoveredServices.TryGetValue(fullInstancePath, out var svc))
                {
                    if (svc.ResolutionStatus == ResolutionStatus.Resolved || svc.IPv4Addresses.Count > 0 || svc.IPv6Addresses.Count > 0)
                    {
                        return;
                    }

                    if (svc.ResolutionStatus == ResolutionStatus.Resolving)
                    {
                        // If host is not provided, try inferring from '@ <host>' in instance name (e.g. CUPS Bonjour printers)
                        if (string.IsNullOrWhiteSpace(svc.HostName) && svc.InstanceName.Contains('@'))
                        {
                            var atIdx = svc.InstanceName.LastIndexOf('@');
                            var hostCandidate = svc.InstanceName[(atIdx + 1)..].Trim();
                            if (!string.IsNullOrWhiteSpace(hostCandidate))
                            {
                                var candidate = hostCandidate.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                                    ? hostCandidate
                                    : $"{hostCandidate}.local";
                                if (DnsSdNameValidator.TryNormalizeHostName(candidate, out var normalizedHost))
                                {
                                    svc.HostName = normalizedHost;
                                    _logger.LogInformation("Inferred host '{Host}' from instance '{Instance}'", svc.HostName, svc.InstanceName);
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(svc.HostName))
                        {
                            await ResolveIpAddressesAsync(svc, sessionToken).ConfigureAwait(false);
                        }
                        else
                        {
                            svc.ResolutionStatus = ResolutionStatus.Failed;
                            svc.FailureReason = reason;
                            svc.FailureDetails = details;
                            ServiceUpdated?.Invoke(this, new ServiceUpdatedEventArgs(svc));
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error handling resolution failure for '{InstancePath}'", fullInstancePath);
            }
        }, sessionToken);
    }

    private void ScheduleResolveTimeout(string fullInstancePath, CancellationToken token)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_resolveTimeout, token).ConfigureAwait(false);
                _logger.LogInformation("Resolution timed out for instance '{InstancePath}'", fullInstancePath);
                HandleResolutionTimeoutOrFailure(fullInstancePath, ResolutionFailureReason.Timeout, null);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error in resolve timeout watchdog for '{InstancePath}'", fullInstancePath);
            }
        }, token);
    }

    private unsafe void StartResolveServiceInstance(string fullInstancePath, CancellationToken sessionToken)
    {
        if (sessionToken.IsCancellationRequested || _activeResolveCancels.ContainsKey(fullInstancePath))
            return;

        try
        {
            var pQueryName = Marshal.StringToHGlobalUni(fullInstancePath);
            var pReq = (DNS_SERVICE_RESOLVE_REQUEST*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_RESOLVE_REQUEST));
            var pCancel = (DNS_SERVICE_CANCEL*)NativeMemory.AllocZeroed((nuint)sizeof(DNS_SERVICE_CANCEL));

            pReq->Version = (uint)DNS_QUERY_OPTIONS.DNS_QUERY_REQUEST_VERSION1;
            pReq->InterfaceIndex = 0; // Canonical 0 = all interfaces
            pReq->QueryName = new PWSTR((char*)pQueryName);
            pReq->pResolveCompletionCallback = &StaticResolveCallback;
            pReq->pQueryContext = null;

            _activeResolveRequests[fullInstancePath] = (nint)pReq;
            _activeResolveCancels[fullInstancePath] = (nint)pCancel;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _resolveTimeouts[fullInstancePath] = cts;
            ScheduleResolveTimeout(fullInstancePath, cts.Token);

            var dnsStatus = PInvoke.DnsServiceResolve(in *pReq, ref *pCancel);
            if (dnsStatus is not (int)WIN32_ERROR.NO_ERROR and not PInvoke.DNS_REQUEST_PENDING)
            {
                var hr = PInvoke.HRESULT_FROM_WIN32((WIN32_ERROR)dnsStatus);
                try
                {
                    hr.ThrowOnFailure();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex, "DnsServiceResolve for '{InstancePath}' returned non-pending code: {ErrorCode} (0x{Hr:X8})",
                        fullInstancePath, dnsStatus, (uint)hr);
                    HandleResolutionTimeoutOrFailure(fullInstancePath, ResolutionFailureReason.DnsQueryFailed, ex.Message, cancelInFlight: false);
                }
            }
            else
            {
                _logger.LogDebug("DnsServiceResolve for '{InstancePath}' scheduled", fullInstancePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to resolve instance '{InstancePath}'", fullInstancePath);
            CleanupResolveRequest(fullInstancePath, cancelInFlight: false);
        }
    }

    private unsafe void HandleResolvedInstance(uint status, void* pQueryContext, DNS_SERVICE_INSTANCE* pInstance)
    {
        if (pInstance == null)
            return;

        try
        {
            if (pInstance->pszInstanceName.Value != null)
            {
                var fullPath = new string(pInstance->pszInstanceName.Value);
                CleanupResolveRequest(fullPath, cancelInFlight: false);
            }

            var sessionToken = GetSessionToken();
            if (sessionToken.IsCancellationRequested)
                return;

            var service = ParseResolvedInstance(pInstance);
            if (service != null)
            {

                var isNew = _discoveredServices.TryAdd(service.Id, service);
                if (isNew)
                {
                    _logger.LogInformation("Discovered service [{ServiceType}]: '{InstanceName}' on host '{Host}' ({Endpoint}) via Win32",
                        service.ServiceType, service.InstanceName, service.HostName, service.FormattedEndpoint);
                    ServiceDiscovered?.Invoke(this, new ServiceDiscoveredEventArgs(service));
                    _ = Task.Run(() => ResolveIpAddressesAsync(service, sessionToken), sessionToken);
                }
                else
                {
                    var existing = _discoveredServices[service.Id];
                    var changed = false;
                    if (!string.IsNullOrWhiteSpace(service.HostName) && existing.HostName != service.HostName)
                    { existing.HostName = service.HostName; changed = true; }
                    if (service.Port.HasValue && existing.Port != service.Port)
                    { existing.Port = service.Port; changed = true; }
                    if (service.TxtRecords.Count > 0 && existing.TxtRecords.Count != service.TxtRecords.Count)
                    { existing.TxtRecords = service.TxtRecords; changed = true; }
                    foreach (var ip in service.IPv4Addresses)
                        if (!existing.IPv4Addresses.Contains(ip))
                        { existing.IPv4Addresses.Add(ip); changed = true; }
                    foreach (var ip in service.IPv6Addresses)
                        if (!existing.IPv6Addresses.Contains(ip))
                        { existing.IPv6Addresses.Add(ip); changed = true; }

                    if (service.IPv4Addresses.Count > 0 || service.IPv6Addresses.Count > 0)
                    {
                        existing.ResolutionStatus = ResolutionStatus.Resolved;
                        existing.FailureReason = ResolutionFailureReason.None;
                        existing.FailureDetails = null;
                        changed = true;
                    }
                    else if (!string.IsNullOrWhiteSpace(service.HostName) && existing.ResolutionStatus == ResolutionStatus.Failed)
                    {
                        // Reset status back to Resolving to allow host address resolution to proceed
                        existing.ResolutionStatus = ResolutionStatus.Resolving;
                        existing.FailureReason = ResolutionFailureReason.None;
                        existing.FailureDetails = null;
                        changed = true;
                    }

                    existing.LastSeen = (_currentInstance?._timeProvider ?? TimeProvider.System).GetUtcNow();
                    existing.IsOnline = true;

                    if (changed)
                    {
                        ServiceUpdated?.Invoke(this, new ServiceUpdatedEventArgs(existing));
                        _ = Task.Run(() => ResolveIpAddressesAsync(existing, sessionToken), sessionToken);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling resolved DNS-SD instance");
        }
        finally
        {
            try
            {
                PInvoke.DnsServiceFreeInstance(pInstance);
            }
            catch { }
        }
    }

    private unsafe DiscoveredService? ParseResolvedInstance(DNS_SERVICE_INSTANCE* pInst)
    {
        if (pInst->pszInstanceName.Value == null)
            return null;

        var fullInstancePath = new string(pInst->pszInstanceName.Value);
        var hostName = pInst->pszHostName.Value != null ? new string(pInst->pszHostName.Value) : null;
        var (instanceName, serviceType, domain) = ParseFullInstancePath(fullInstancePath);

        var txtRecords = new List<TxtRecordItem>();
        if (pInst->dwPropertyCount > 0 && pInst->keys != null && pInst->values != null)
        {
            for (var i = 0; i < pInst->dwPropertyCount; i++)
            {
                var pKey = pInst->keys[i];
                var pVal = pInst->values[i];
                var k = pKey.Value != null ? new string(pKey.Value) : null;
                var v = pVal.Value != null ? new string(pVal.Value) : null;
                if (!string.IsNullOrWhiteSpace(k))
                {
                    txtRecords.Add(new TxtRecordItem(k, v ?? string.Empty));
                }
            }
        }

        var now = (_currentInstance?._timeProvider ?? TimeProvider.System).GetUtcNow();
        var service = new DiscoveredService
        {
            Id = fullInstancePath,
            InstanceName = instanceName,
            ServiceType = serviceType,
            Domain = domain,
            HostName = hostName,
            Port = pInst->wPort > 0 ? pInst->wPort : null,
            TxtRecords = txtRecords,
            ProviderId = "win32",
            IsOnline = true,
            FirstSeen = now,
            LastSeen = now,
            ResolutionStatus = ResolutionStatus.Resolving
        };

        if (pInst->ip4Address != null && IPAddressExtensions.IsValidIPv4(*pInst->ip4Address))
        {
            var ip4 = new IPAddress(*pInst->ip4Address);
            if (!service.IPv4Addresses.Contains(ip4))
            {
                service.IPv4Addresses.Add(ip4);
            }
        }

        if (pInst->ip6Address != null)
        {
            var span = new ReadOnlySpan<byte>(pInst->ip6Address, sizeof(IP6_ADDRESS));
            if (IPAddressExtensions.IsValidIPv6(span))
            {
                var ip6 = new IPAddress(span);
                if (!service.IPv6Addresses.Contains(ip6))
                {
                    service.IPv6Addresses.Add(ip6);
                }
            }
        }

        if (service.IPv4Addresses.Count > 0 || service.IPv6Addresses.Count > 0)
        {
            service.ResolutionStatus = ResolutionStatus.Resolved;
        }
        else if (string.IsNullOrWhiteSpace(service.HostName))
        {
            service.ResolutionStatus = ResolutionStatus.Failed;
            service.FailureReason = ResolutionFailureReason.NoHostName;
        }

        return service;
    }

    private static (string InstanceName, string ServiceType, string Domain) ParseFullInstancePath(string fullPath)
    {
        var span = fullPath.AsSpan().TrimEnd('.');

        var lastDot = span.LastIndexOf('.');
        if (lastDot < 0)
            return (span.ToString(), "_unknown._tcp", "local");
        var domainSpan = span[(lastDot + 1)..];
        var rest1 = span[..lastDot];

        var secondDot = rest1.LastIndexOf('.');
        if (secondDot < 0)
            return (rest1.ToString(), "_unknown._tcp", domainSpan.ToString());
        var protoSpan = rest1[(secondDot + 1)..];
        var rest2 = rest1[..secondDot];

        var thirdDot = rest2.LastIndexOf('.');
        if (thirdDot < 0)
        {
            var typeOnly = rest2;
            return (string.Empty, $"{typeOnly}.{protoSpan}", domainSpan.ToString());
        }

        var typeSpan = rest2[(thirdDot + 1)..];
        var instanceSpan = rest2[..thirdDot];

        return (instanceSpan.ToString(), $"{typeSpan}.{protoSpan}", domainSpan.ToString());
    }

    private async Task ResolveIpAddressesAsync(DiscoveredService service, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return;

        var hadNativeAddresses = service.IPv4Addresses.Count > 0 || service.IPv6Addresses.Count > 0;

        if (string.IsNullOrWhiteSpace(service.HostName))
        {
            if (!hadNativeAddresses)
            {
                service.ResolutionStatus = ResolutionStatus.Failed;
                service.FailureReason = ResolutionFailureReason.NoHostName;
                service.FailureDetails = null;
                if (!ct.IsCancellationRequested && _discoveredServices.TryGetValue(service.Id, out var existingNoHost))
                {
                    existingNoHost.ResolutionStatus = service.ResolutionStatus;
                    existingNoHost.FailureReason = service.FailureReason;
                    existingNoHost.FailureDetails = service.FailureDetails;
                    ServiceUpdated?.Invoke(this, new ServiceUpdatedEventArgs(existingNoHost));
                }
            }
            return;
        }

        HostResolutionResult result;
        try
        {
            result = await NativeDnsHostResolver.ResolveHostAddressesAsync(service.HostName, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ct.IsCancellationRequested)
            return;

        foreach (var ip in result.IPv4Addresses)
        {
            if (!service.IPv4Addresses.Contains(ip))
            {
                service.IPv4Addresses.Add(ip);
            }
        }

        foreach (var ip in result.IPv6Addresses)
        {
            if (!service.IPv6Addresses.Contains(ip))
            {
                service.IPv6Addresses.Add(ip);
            }
        }

        service.IsFallbackResolution = !hadNativeAddresses && result.IsFallback;

        if (service.IPv4Addresses.Count > 0 || service.IPv6Addresses.Count > 0)
        {
            service.ResolutionStatus = ResolutionStatus.Resolved;
            service.FailureReason = ResolutionFailureReason.None;
            service.FailureDetails = null;
        }
        else
        {
            service.ResolutionStatus = ResolutionStatus.Failed;
            service.FailureReason = result.FailureReason != ResolutionFailureReason.None ? result.FailureReason : ResolutionFailureReason.NoAddressesFound;
            service.FailureDetails = result.FailureDetails;
        }

        if (!ct.IsCancellationRequested && _discoveredServices.TryGetValue(service.Id, out var target))
        {
            target.IPv4Addresses = service.IPv4Addresses;
            target.IPv6Addresses = service.IPv6Addresses;
            target.ResolutionStatus = service.ResolutionStatus;
            target.FailureReason = service.FailureReason;
            target.FailureDetails = service.FailureDetails;
            target.IsFallbackResolution = service.IsFallbackResolution;
            ServiceUpdated?.Invoke(this, new ServiceUpdatedEventArgs(target));
        }
    }

    public async Task<DiscoveredService?> ResolveDetailsAsync(DiscoveredService service, CancellationToken ct = default)
    {
        service.ResolutionStatus = ResolutionStatus.Resolving;
        service.FailureReason = ResolutionFailureReason.None;
        service.FailureDetails = null;
        if (_discoveredServices.TryGetValue(service.Id, out var existing))
        {
            existing.ResolutionStatus = ResolutionStatus.Resolving;
            existing.FailureReason = ResolutionFailureReason.None;
            existing.FailureDetails = null;
            ServiceUpdated?.Invoke(this, new ServiceUpdatedEventArgs(existing));
        }

        CleanupResolveRequest(service.Id);

        // 1. Re-initiate full DNS-SD instance resolution to query SRV/TXT and discover host name
        EnqueueResolveServiceInstance(service.Id);

        // 2. If host name is already present, also resolve host IP addresses directly
        if (!string.IsNullOrWhiteSpace(service.HostName))
        {
            await ResolveIpAddressesAsync(service, ct);
        }

        return service;
    }

    private unsafe void StopInternal()
    {
        lock (_lock)
        {
            var oldCts = Interlocked.Exchange(ref _sessionCts, null);
            if (oldCts != null)
            {
                try
                {
                    oldCts.Cancel();
                    oldCts.Dispose();
                }
                catch { }
            }

            while (_pendingResolves.TryDequeue(out _))
            { }
            _queuedOrActiveResolves.Clear();

            var browseKeys = _activeBrowseCancels.Keys.Union(_activeBrowseRequests.Keys, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var key in browseKeys)
            {
                CleanupBrowseRequest(key, cancelInFlight: true);
            }

            var resolveKeys = _activeResolveCancels.Keys
                .Union(_activeResolveRequests.Keys, StringComparer.OrdinalIgnoreCase)
                .Union(_resolveTimeouts.Keys, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var key in resolveKeys)
            {
                CleanupResolveRequest(key, cancelInFlight: true, drainQueue: false);
            }

            State = DiscoveryState.Idle;
        }
    }

    public Task StopDiscoveryAsync()
    {
        return Task.Run(() =>
        {
            StopInternal();
            _logger.LogInformation("Win32 DNS-SD discovery stopped");
        });
    }

    public async ValueTask DisposeAsync()
    {
        await StopDiscoveryAsync();
        GC.SuppressFinalize(this);
    }
}
