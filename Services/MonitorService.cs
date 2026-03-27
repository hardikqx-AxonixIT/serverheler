using System.Diagnostics;
using System.Net.Http;
using System.ServiceProcess;
using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// The Monitor (Watcher) — polls Windows Event Log, Windows Services,
/// IIS App Pools, HTTP health endpoints, and disk space.
/// </summary>
public sealed class MonitorService
{
    private readonly ILogger<MonitorService> _logger;
    private readonly ServerHealerOptions _options;
    private readonly HttpClient _httpClient;

    // Track the last-seen entry count per log so we never re-process old entries.
    // On startup this is set to current count (skip all history).
    private readonly Dictionary<string, int> _lastEntryIndex = new();
    private bool _initialized;

    public MonitorService(ILogger<MonitorService> logger, IOptions<ServerHealerOptions> options)
    {
        _logger = logger;
        _options = options.Value;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(_options.HealthCheckTimeoutSeconds)
        };
    }

    /// <summary>
    /// Scans all configured sources and returns any detected issues.
    /// </summary>
    public async Task<List<DetectedIssue>> ScanForIssuesAsync(CancellationToken ct = default)
    {
        // First call: snapshot current event log positions so we skip all old entries
        if (!_initialized)
        {
            InitializeEventLogPositions();
            _initialized = true;
            _logger.LogInformation("Monitor initialized — skipped existing event log history");
        }

        
        var issues = new List<DetectedIssue>();

        issues.AddRange(CheckEventLogs());
        issues.AddRange(CheckWindowsServices());
        issues.AddRange(CheckAppPools());
        issues.AddRange(await CheckHealthEndpointsAsync(ct));
        issues.AddRange(CheckDiskSpace());

        return issues;
    }

    /// <summary>
    /// On startup, record the current entry count for each log
    /// so the first real scan only picks up NEW entries.
    /// </summary>
    private void InitializeEventLogPositions()
    {
        foreach (var logName in _options.EventLogNames)
        {
            try
            {
                if (!EventLog.Exists(logName))
                    continue;

                using var eventLog = new EventLog(logName);
                _lastEntryIndex[logName] = eventLog.Entries.Count;
                _logger.LogDebug("Event log '{LogName}' baseline: {Count} entries", logName, eventLog.Entries.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not initialize position for event log '{LogName}'", logName);
                _lastEntryIndex[logName] = 0;
            }
        }
    }

    private List<DetectedIssue> CheckEventLogs()
    {
        var issues = new List<DetectedIssue>();

        foreach (var logName in _options.EventLogNames)
        {
            try
            {
                if (!EventLog.Exists(logName))
                {
                    _logger.LogWarning("Event log '{LogName}' does not exist, skipping", logName);
                    continue;
                }

                using var eventLog = new EventLog(logName);
                var entries = eventLog.Entries;
                var currentCount = entries.Count;
                var lastIndex = _lastEntryIndex.GetValueOrDefault(logName, currentCount);

                // Only read entries written since our last check
                for (int i = lastIndex; i < currentCount; i++)
                {
                    EventLogEntry entry;
                    try
                    {
                        entry = entries[i];
                    }
                    catch (ArgumentException)
                    {
                        // Entry may have been purged between count and access
                        continue;
                    }

                    // Only process Error-level (and optionally Warning)
                    if (entry.EntryType != EventLogEntryType.Error &&
                        (_options.MinEventLevel < 2 || entry.EntryType != EventLogEntryType.Warning))
                        continue;

                    issues.Add(new DetectedIssue
                    {
                        Source = $"EventLog:{logName}:{entry.Source}",
                        Message = entry.Message.Length > 500
                            ? entry.Message[..500] + "..."
                            : entry.Message,
                        Category = entry.EntryType.ToString(),
                        DetectedAt = new DateTimeOffset(entry.TimeGenerated),
                        EventId = entry.InstanceId
                    });
                }

                // Update watermark
                _lastEntryIndex[logName] = currentCount;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to read event log '{LogName}'", logName);
            }
        }

        return issues;
    }

    private List<DetectedIssue> CheckWindowsServices()
    {
        var issues = new List<DetectedIssue>();

        foreach (var serviceName in _options.MonitoredServices)
        {
            try
            {
                using var sc = new ServiceController(serviceName);
                sc.Refresh();

                if (sc.Status == ServiceControllerStatus.Stopped ||
                    sc.Status == ServiceControllerStatus.StopPending)
                {
                    issues.Add(new DetectedIssue
                    {
                        Source = $"WindowsService:{serviceName}",
                        Message = $"Service '{serviceName}' is in '{sc.Status}' state.",
                        Category = "ServiceDown",
                        DetectedAt = DateTimeOffset.UtcNow
                    });
                }
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Service '{ServiceName}' not found", serviceName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking service '{ServiceName}'", serviceName);
            }
        }

        return issues;
    }

    private List<DetectedIssue> CheckAppPools()
    {
        var issues = new List<DetectedIssue>();

        if (_options.MonitoredAppPools.Count == 0)
            return issues;

        try
        {
            using var serverManager = new Microsoft.Web.Administration.ServerManager();

            foreach (var poolName in _options.MonitoredAppPools)
            {
                var pool = serverManager.ApplicationPools[poolName];
                if (pool == null)
                {
                    _logger.LogWarning("AppPool '{PoolName}' not found in IIS", poolName);
                    continue;
                }

                if (pool.State == Microsoft.Web.Administration.ObjectState.Stopped)
                {
                    issues.Add(new DetectedIssue
                    {
                        Source = $"AppPool:{poolName}",
                        Message = $"IIS Application Pool '{poolName}' is stopped.",
                        Category = "AppPoolDown",
                        DetectedAt = DateTimeOffset.UtcNow
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to check IIS application pools (IIS may not be installed)");
        }

        return issues;
    }

    private async Task<List<DetectedIssue>> CheckHealthEndpointsAsync(CancellationToken ct)
    {
        var issues = new List<DetectedIssue>();

        if (_options.HealthCheckUrls.Count == 0)
            return issues;

        foreach (var url in _options.HealthCheckUrls)
        {
            try
            {
                using var response = await _httpClient.GetAsync(url, ct);

                if (!response.IsSuccessStatusCode)
                {
                    issues.Add(new DetectedIssue
                    {
                        Source = $"HealthCheck:{url}",
                        Message = $"Health endpoint '{url}' returned HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                        Category = "HealthCheckFailed",
                        DetectedAt = DateTimeOffset.UtcNow
                    });
                }
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                issues.Add(new DetectedIssue
                {
                    Source = $"HealthCheck:{url}",
                    Message = $"Health endpoint '{url}' timed out after {_options.HealthCheckTimeoutSeconds}s.",
                    Category = "HealthCheckTimeout",
                    DetectedAt = DateTimeOffset.UtcNow
                });
            }
            catch (HttpRequestException ex)
            {
                issues.Add(new DetectedIssue
                {
                    Source = $"HealthCheck:{url}",
                    Message = $"Health endpoint '{url}' unreachable: {ex.Message}",
                    Category = "HealthCheckFailed",
                    DetectedAt = DateTimeOffset.UtcNow
                });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Error checking health endpoint '{Url}'", url);
            }
        }

        return issues;
    }

    private List<DetectedIssue> CheckDiskSpace()
    {
        var issues = new List<DetectedIssue>();

        foreach (var driveLetter in _options.MonitoredDrives)
        {
            try
            {
                var driveInfo = new DriveInfo(driveLetter);
                if (!driveInfo.IsReady)
                    continue;

                var usedPercent = 100.0 * (1 - (double)driveInfo.AvailableFreeSpace / driveInfo.TotalSize);

                if (usedPercent >= _options.DiskSpaceThresholdPercent)
                {
                    var freeGb = driveInfo.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                    issues.Add(new DetectedIssue
                    {
                        Source = $"DiskSpace:{driveLetter}:",
                        Message = $"Drive {driveLetter}: is {usedPercent:F1}% full ({freeGb:F1} GB free).",
                        Category = "DiskSpaceLow",
                        DetectedAt = DateTimeOffset.UtcNow
                    });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking disk space for drive '{Drive}'", driveLetter);
            }
        }

        return issues;
    }
}
