using System.Text.Json;
using Anthropic;
using Anthropic.Models.Messages;
using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// The Intelligence (AI Engine) — sends error descriptions to Claude (Anthropic)
/// and receives a structured safe action recommendation.
/// Uses the official Anthropic SDK.
/// </summary>
public sealed class AIService
{
    private readonly ILogger<AIService> _logger;
    private readonly ClaudeOptions _claudeOptions;
    private readonly ServerHealerOptions _healerOptions;
    private readonly AnthropicClient _client;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public AIService(
        ILogger<AIService> logger,
        IOptions<ClaudeOptions> claudeOptions,
        IOptions<ServerHealerOptions> healerOptions)
    {
        _logger = logger;
        _claudeOptions = claudeOptions.Value;
        _healerOptions = healerOptions.Value;

        var apiKey = !string.IsNullOrWhiteSpace(_claudeOptions.ApiKey)
            ? _claudeOptions.ApiKey
            : Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");

        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException(
                "Anthropic API key is required. Set 'Claude:ApiKey' in appsettings or the ANTHROPIC_API_KEY environment variable.");

        _client = new AnthropicClient { ApiKey = apiKey };
    }

    /// <summary>
    /// Analyzes a detected issue using Claude and returns a recommended healing action.
    /// </summary>
    public async Task<HealingAction?> AnalyzeIssueAsync(DetectedIssue issue, CancellationToken ct = default)
    {
        var safeActions = string.Join(", ", Enum.GetNames<SafeAction>());
        var monitoredServices = string.Join(", ", _healerOptions.MonitoredServices);
        var monitoredPools = string.Join(", ", _healerOptions.MonitoredAppPools);
        var healthUrls = string.Join(", ", _healerOptions.HealthCheckUrls);
        var drives = string.Join(", ", _healerOptions.MonitoredDrives);

        var prompt = $@"You are a Windows Server administrator AI. A monitoring system detected the following issue:

Source: {issue.Source}
Category: {issue.Category}
Timestamp: {issue.DetectedAt:O}
Error Message: {issue.Message}

Available safe actions: [{safeActions}]
Monitored Windows Services: [{monitoredServices}]
Monitored IIS App Pools: [{monitoredPools}]
Health Check URLs: [{healthUrls}]
Monitored Drives: [{drives}]

Issue categories you may see:
- Error/Warning: from Windows Event Log
- ServiceDown: a monitored Windows Service is stopped
- AppPoolDown: an IIS Application Pool is stopped
- HealthCheckFailed/HealthCheckTimeout: an HTTP health endpoint is down or slow
- DiskSpaceLow: a drive is running low on disk space

Rules:
1. Choose EXACTLY ONE action from the safe actions list.
2. The 'target' must be a specific service name or app pool name from the monitored lists.
3. If the error clearly relates to a stopped service, use RestartService.
4. If the error relates to an IIS/web application issue or app pool crash, use RestartAppPool.
5. If the error relates to high CPU, memory, or a health check failure/timeout, use RecycleAppPool (softer than full restart).
6. For disk space, service crashes you cannot fix, or anything uncertain, use NotifyAdmin.
7. Never suggest destructive actions like deleting application data or stopping services.

Respond with ONLY a JSON object — no markdown, no explanation:
{{""action"": ""<SafeAction>"", ""target"": ""<target_name>"", ""reasoning"": ""<brief_explanation>""}}";

        const int maxAttempts = 4;               // 1 original + 3 retries
        const int baseDelaySeconds = 2;          // network errors:    2s → 4s → 8s
        const int rateLimitBaseDelaySeconds = 30; // 429 rate-limit: 30s → 60s → 120s

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var parameters = new MessageCreateParams
                {
                    Model = _claudeOptions.Model,
                    MaxTokens = _claudeOptions.MaxTokens,
                    Messages =
                    [
                        new() { Role = Role.User, Content = prompt }
                    ]
                };

                var response = await _client.Messages.Create(parameters, ct);
                var responseText = response.Content?.FirstOrDefault()?.ToString() ?? "";

                _logger.LogInformation("AI raw response: {Response}", responseText);

                return ParseAIResponse(responseText);
            }
            catch (Exception ex) when (IsRateLimit(ex) && attempt < maxAttempts)
            {
                int waitSeconds = rateLimitBaseDelaySeconds * (int)Math.Pow(2, attempt - 1);
                _logger.LogWarning(
                    "Claude API rate-limited (attempt {Attempt}/{Max}). Waiting {Wait}s before retry...",
                    attempt, maxAttempts, waitSeconds);
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is not OperationCanceledException)
            {
                int waitSeconds = baseDelaySeconds * (int)Math.Pow(2, attempt - 1);
                _logger.LogWarning(ex,
                    "Claude API call failed (attempt {Attempt}/{Max}). Waiting {Wait}s before retry...",
                    attempt, maxAttempts, waitSeconds);
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
            }
        }

        // All retry attempts exhausted — fall back to admin notification
        _logger.LogError(
            "All {Max} Claude API attempts failed for issue {Source}. Defaulting to NotifyAdmin.",
            maxAttempts, issue.Source);

        return new HealingAction
        {
            Action = SafeAction.NotifyAdmin,
            Target = "admin",
            Reasoning = $"Claude API unavailable after {maxAttempts} attempts. Defaulting to admin notification."
        };
    }

    /// <summary>
    /// Returns true if the exception is an HTTP 429 (Too Many Requests) rate-limit error.
    /// </summary>
    private static bool IsRateLimit(Exception ex)
    {
        var msg = ex.Message;
        return msg.Contains("429") || msg.Contains("rate", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("too many requests", StringComparison.OrdinalIgnoreCase);
    }

    private HealingAction? ParseAIResponse(string responseText)
    {
        try
        {
            // Strip markdown code fences if present
            var json = responseText.Trim();
            if (json.StartsWith("```"))
            {
                var start = json.IndexOf('{');
                var end = json.LastIndexOf('}');
                if (start >= 0 && end > start)
                    json = json[start..(end + 1)];
            }

            var parsed = JsonSerializer.Deserialize<AIResponseDto>(json, JsonOpts);
            if (parsed == null)
                return null;

            if (!Enum.TryParse<SafeAction>(parsed.Action, ignoreCase: true, out var action))
            {
                _logger.LogWarning("AI returned unknown action '{Action}', defaulting to NotifyAdmin", parsed.Action);
                action = SafeAction.NotifyAdmin;
            }

            return new HealingAction
            {
                Action = action,
                Target = parsed.Target ?? "unknown",
                Reasoning = parsed.Reasoning ?? ""
            };
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse AI response as JSON: {Response}", responseText);
            return new HealingAction
            {
                Action = SafeAction.NotifyAdmin,
                Target = "admin",
                Reasoning = "Failed to parse AI response. Defaulting to admin notification."
            };
        }
    }

    private sealed class AIResponseDto
    {
        public string Action { get; set; } = "";
        public string Target { get; set; } = "";
        public string Reasoning { get; set; } = "";
    }
}
