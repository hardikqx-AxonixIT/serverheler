using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;
using ServerHealer.Services;

namespace ServerHealer;

/// <summary>
/// Main orchestrator — implements the MAPE-K loop:
/// Monitor → Analyze (AI / Direct) → Plan (Guardrail) → Execute → Knowledge (Audit + Email)
/// </summary>
public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly MonitorService _monitor;
    private readonly AIService _ai;
    private readonly ExecutorService _executor;
    private readonly GuardrailService _guardrail;
    private readonly AuditLogService _audit;
    private readonly EmailService _email;
    private readonly ServerHealerOptions _options;

    // Cross-cycle cooldown: tracks the last time each issue key was fully processed.
    // Key = "{Source}:{Category}" — prevents re-triggering AI & NotifyAdmin every poll
    // cycle for the same persistent issue (e.g. a service that stays down for hours).
    private readonly Dictionary<string, DateTimeOffset> _issueCooldowns = new();

    public Worker(
        ILogger<Worker> logger,
        MonitorService monitor,
        AIService ai,
        ExecutorService executor,
        GuardrailService guardrail,
        AuditLogService audit,
        EmailService email,
        IOptions<ServerHealerOptions> options)
    {
        _logger = logger;
        _monitor = monitor;
        _ai = ai;
        _executor = executor;
        _guardrail = guardrail;
        _audit = audit;
        _email = email;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ServerHealer started. Polling every {Interval}s", _options.PollingIntervalSeconds);
        _logger.LogInformation("Monitoring services: [{Services}]", string.Join(", ", _options.MonitoredServices));
        _logger.LogInformation("Monitoring app pools: [{Pools}]", string.Join(", ", _options.MonitoredAppPools));
        _logger.LogInformation("Health check URLs: [{Urls}]", string.Join(", ", _options.HealthCheckUrls));
        _logger.LogInformation("Monitoring drives: [{Drives}] (threshold: {Pct}%)",
            string.Join(", ", _options.MonitoredDrives), _options.DiskSpaceThresholdPercent);
        _logger.LogInformation("Loop protection: max {Max} retries per target within {Hours}h",
            _options.MaxRetriesPerTarget, _options.CooldownWindowHours);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunHealingCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled error in healing cycle");
            }

            await Task.Delay(TimeSpan.FromSeconds(_options.PollingIntervalSeconds), stoppingToken);
        }

        _logger.LogInformation("ServerHealer stopped");
    }

    private async Task RunHealingCycleAsync(CancellationToken ct)
    {
        // 1. MONITOR — Detect issues
        var issues = await _monitor.ScanForIssuesAsync(ct);

        if (issues.Count == 0)
        {
            // No issues this cycle — still check if digest is due
            await _email.SendHourlyDigestIfNeededAsync();
            return;
        }

        _logger.LogInformation("Detected {Count} issue(s) this cycle", issues.Count);

        // Evict expired cross-cycle cooldowns once per cycle to keep the dict lean
        PruneIssueCooldowns();

        var processedIssues = new List<DetectedIssue>();

        foreach (var issue in issues)
        {
            if (ct.IsCancellationRequested) break;

            // Deduplicate within this cycle (same source+message within 5 minutes)
            if (_guardrail.IsDuplicateIssue(issue, processedIssues))
            {
                _logger.LogDebug("Skipping intra-cycle duplicate issue: {Source}", issue.Source);
                continue;
            }

            processedIssues.Add(issue);

            // Cross-cycle cooldown: skip re-processing the same persistent issue
            // until IssueCooldownMinutes has elapsed since last successful processing.
            var issueKey = $"{issue.Source}:{issue.Category}";
            if (_issueCooldowns.TryGetValue(issueKey, out var lastProcessed))
            {
                var elapsed = DateTimeOffset.UtcNow - lastProcessed;
                if (elapsed < TimeSpan.FromMinutes(_options.IssueCooldownMinutes))
                {
                    _logger.LogDebug(
                        "Issue '{IssueKey}' is in cooldown ({Elapsed:F0}/{Max} min elapsed), skipping",
                        issueKey, elapsed.TotalMinutes, _options.IssueCooldownMinutes);
                    continue;
                }
            }

            _logger.LogInformation("Processing issue: [{Category}] {Source} — {Message}",
                issue.Category, issue.Source, issue.Message[..Math.Min(100, issue.Message.Length)]);

            // 2. ANALYZE — Direct heal for stopped services/pools; ask AI for everything else
            HealingAction? action;

            if (issue.Category is "ServiceDown" or "AppPoolDown")
            {
                // Fast path: no AI call needed — directly restart the stopped target.
                // This is faster, cheaper, and works even when the AI API is unavailable.
                action = BuildDirectHealAction(issue);
                _logger.LogInformation(
                    "Direct heal (bypassing AI): {Action} on '{Target}'",
                    action.Action, action.Target);
            }
            else
            {
                action = await _ai.AnalyzeIssueAsync(issue, ct);
                if (action == null)
                {
                    _logger.LogWarning("AI returned no action for issue: {Source}", issue.Source);
                    continue;
                }

                _logger.LogInformation("AI recommends: {Action} on '{Target}' — {Reasoning}",
                    action.Action, action.Target, action.Reasoning);
            }

            // 3. PLAN — Check guardrails before executing
            if (!_guardrail.IsActionAllowed(action))
            {
                _logger.LogWarning("Action blocked by guardrail. Escalating to NotifyAdmin");
                action = new HealingAction
                {
                    Action = SafeAction.NotifyAdmin,
                    Target = issue.Source,   // use issue source so NotifyAdmin is also throttled per-issue
                    Reasoning = $"Original action ({action.Action} on '{action.Target}') blocked by guardrail — max retries exceeded."
                };

                // If NotifyAdmin for this issue is also throttled, skip entirely
                if (!_guardrail.IsActionAllowed(action))
                {
                    _logger.LogDebug(
                        "NotifyAdmin for '{Source}' also throttled — suppressing to avoid notification spam",
                        issue.Source);
                    // Still stamp the cooldown so we don't re-evaluate next cycle
                    _issueCooldowns[issueKey] = DateTimeOffset.UtcNow;
                    continue;
                }
            }

            // 4. EXECUTE — Perform the healing action
            _guardrail.RecordAttempt(action);
            var result = await _executor.ExecuteAsync(action, issue);

            // 5. KNOWLEDGE — Log + audit the outcome
            LogHealingResult(result);
            _audit.LogResult(result);

            // Buffer the task for the hourly digest report
            _email.TrackHealingTask(result);

            // Send an immediate critical alert for NotifyAdmin actions or failed heals
            if (action.Action == SafeAction.NotifyAdmin || !result.Success)
            {
                await _email.SendCriticalAlertAsync(issue, action, result);
            }

            // Stamp the cross-cycle cooldown so this issue is suppressed for the next window
            _issueCooldowns[issueKey] = DateTimeOffset.UtcNow;
        }

        // Log throttle status periodically
        var throttleStatus = _guardrail.GetThrottleStatus();
        if (throttleStatus.Count > 0)
        {
            _logger.LogInformation("Current throttle status: {Status}",
                string.Join(", ", throttleStatus.Select(kv => $"{kv.Key}={kv.Value}/{_options.MaxRetriesPerTarget}")));
        }

        // Send hourly digest if interval has elapsed and tasks were performed
        await _email.SendHourlyDigestIfNeededAsync();
    }

    /// <summary>
    /// Builds a direct (AI-free) healing action for ServiceDown and AppPoolDown issues.
    /// Source format is "WindowsService:{name}" or "AppPool:{name}".
    /// </summary>
    private static HealingAction BuildDirectHealAction(DetectedIssue issue)
    {
        // Source format: "WindowsService:{serviceName}" or "AppPool:{poolName}"
        var parts = issue.Source.Split(':', 2);
        var target = parts.Length == 2 ? parts[1] : issue.Source;

        return issue.Category switch
        {
            "ServiceDown" => new HealingAction
            {
                Action    = SafeAction.RestartService,
                Target    = target,
                Reasoning = $"Service '{target}' is stopped — direct auto-restart (no AI)."
            },
            "AppPoolDown" => new HealingAction
            {
                Action    = SafeAction.RestartAppPool,
                Target    = target,
                Reasoning = $"IIS Application Pool '{target}' is stopped — direct auto-restart (no AI)."
            },
            _ => new HealingAction
            {
                Action    = SafeAction.NotifyAdmin,
                Target    = issue.Source,
                Reasoning = "Unexpected category in direct-heal path — escalating to admin."
            }
        };
    }

    /// <summary>
    /// Removes expired entries from the cross-cycle issue cooldown dictionary
    /// to prevent unbounded memory growth during long-running service lifetimes.
    /// </summary>
    private void PruneIssueCooldowns()
    {
        var expiry = DateTimeOffset.UtcNow.AddMinutes(-_options.IssueCooldownMinutes);
        var expiredKeys = _issueCooldowns
            .Where(kv => kv.Value < expiry)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var key in expiredKeys)
            _issueCooldowns.Remove(key);
    }

    private void LogHealingResult(HealingResult result)
    {
        if (result.Success)
        {
            _logger.LogInformation(
                "HEALED: {Action} on '{Target}' succeeded. Details: {Details}",
                result.Action.Action, result.Action.Target, result.Details);
        }
        else
        {
            _logger.LogError(
                "FAILED: {Action} on '{Target}' failed. Details: {Details}",
                result.Action.Action, result.Action.Target, result.Details);
        }
    }
}
