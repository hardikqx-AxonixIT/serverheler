using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// The Guardrail — prevents runaway healing loops by tracking retry counts
/// per target within a configurable cooldown window.
/// Also validates that AI-recommended actions are within the safe action set.
/// </summary>
public sealed class GuardrailService
{
    private readonly ILogger<GuardrailService> _logger;
    private readonly ServerHealerOptions _options;

    // Tracks (target -> list of attempt timestamps)
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _attemptTracker = new();

    public GuardrailService(ILogger<GuardrailService> logger, IOptions<ServerHealerOptions> options)
    {
        _logger = logger;
        _options = options.Value;
    }

    /// <summary>
    /// Checks whether a healing action is allowed to proceed.
    /// Returns true if the action is safe and within retry limits.
    /// NotifyAdmin actions use a separate per-target cooldown to prevent notification spam.
    /// </summary>
    public bool IsActionAllowed(HealingAction action)
    {
        // Validate the action is in the safe action set
        if (!Enum.IsDefined(typeof(SafeAction), action.Action))
        {
            _logger.LogWarning("GUARDRAIL BLOCKED: Unknown action '{Action}'", action.Action);
            return false;
        }

        if (action.Action == SafeAction.NotifyAdmin)
        {
            // NotifyAdmin gets its own per-target cooldown to avoid flooding admins
            // with the same alert every 30 seconds when an issue persists.
            var notifyKey = $"notifyadmin:{action.Target}".ToLowerInvariant();
            var now = DateTimeOffset.UtcNow;
            var notifyCooldown = now.AddMinutes(-_options.NotifyAdminCooldownMinutes);

            var notifyAttempts = _attemptTracker.GetOrAdd(notifyKey, _ => new List<DateTimeOffset>());

            lock (notifyAttempts)
            {
                notifyAttempts.RemoveAll(t => t < notifyCooldown);

                if (notifyAttempts.Count >= 1)
                {
                    _logger.LogDebug(
                        "GUARDRAIL SUPPRESSED: NotifyAdmin for '{Target}' — already notified within {Minutes} min cooldown",
                        action.Target, _options.NotifyAdminCooldownMinutes);
                    return false;
                }
            }

            return true;
        }

        // Check retry limit for this target
        var key = $"{action.Action}:{action.Target}".ToLowerInvariant();
        var windowStart = DateTimeOffset.UtcNow.AddHours(-_options.CooldownWindowHours);

        var attempts = _attemptTracker.GetOrAdd(key, _ => new List<DateTimeOffset>());

        lock (attempts)
        {
            // Prune old attempts outside the cooldown window
            attempts.RemoveAll(t => t < windowStart);

            if (attempts.Count >= _options.MaxRetriesPerTarget)
            {
                _logger.LogWarning(
                    "GUARDRAIL BLOCKED: {Action} on '{Target}' — reached max retries ({Count}/{Max}) within {Hours}h window",
                    action.Action, action.Target, attempts.Count, _options.MaxRetriesPerTarget, _options.CooldownWindowHours);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Records that a healing attempt was made for loop tracking.
    /// Also records NotifyAdmin sends so the per-target cooldown is enforced.
    /// </summary>
    public void RecordAttempt(HealingAction action)
    {
        // Use a prefixed key for NotifyAdmin to keep its counter separate
        var key = action.Action == SafeAction.NotifyAdmin
            ? $"notifyadmin:{action.Target}".ToLowerInvariant()
            : $"{action.Action}:{action.Target}".ToLowerInvariant();

        var attempts = _attemptTracker.GetOrAdd(key, _ => new List<DateTimeOffset>());

        lock (attempts)
        {
            attempts.Add(DateTimeOffset.UtcNow);
        }

        _logger.LogInformation("Recorded healing attempt: {Action} on '{Target}'", action.Action, action.Target);
    }

    /// <summary>
    /// Validates that a detected issue hasn't already been processed recently
    /// (deduplication within the current polling cycle).
    /// </summary>
    public bool IsDuplicateIssue(DetectedIssue issue, IReadOnlyList<DetectedIssue> recentIssues)
    {
        return recentIssues.Any(existing =>
            existing.Source == issue.Source &&
            existing.Message == issue.Message &&
            (issue.DetectedAt - existing.DetectedAt).Duration() < TimeSpan.FromMinutes(5));
    }

    /// <summary>
    /// Gets a summary of current throttle status for logging/diagnostics.
    /// </summary>
    public Dictionary<string, int> GetThrottleStatus()
    {
        var now = DateTimeOffset.UtcNow;
        var windowStart = now.AddHours(-_options.CooldownWindowHours);
        var status = new Dictionary<string, int>();

        foreach (var (key, attempts) in _attemptTracker)
        {
            lock (attempts)
            {
                var recentCount = attempts.Count(t => t >= windowStart);
                if (recentCount > 0)
                    status[key] = recentCount;
            }
        }

        return status;
    }
}
