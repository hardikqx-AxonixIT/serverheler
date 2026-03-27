using System.Text.Json;
using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// Writes every healing decision and result to a persistent audit log file
/// (JSON-lines format, one entry per line).
/// </summary>
public sealed class AuditLogService
{
    private readonly ILogger<AuditLogService> _logger;
    private readonly string _logPath;
    private readonly long _maxSizeBytes;
    private readonly object _writeLock = new();

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public AuditLogService(ILogger<AuditLogService> logger, IOptions<ServerHealerOptions> options)
    {
        _logger = logger;
        _logPath = options.Value.AuditLogPath;
        _maxSizeBytes = options.Value.AuditLogMaxSizeMb > 0
            ? (long)options.Value.AuditLogMaxSizeMb * 1024 * 1024
            : 0;

        if (!string.IsNullOrWhiteSpace(_logPath))
        {
            var dir = Path.GetDirectoryName(_logPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
        }
    }

    public void LogResult(HealingResult result)
    {
        if (string.IsNullOrWhiteSpace(_logPath))
            return;

        try
        {
            var entry = new AuditEntry
            {
                Timestamp = result.ExecutedAt,
                IssueSource = result.Issue.Source,
                IssueMessage = result.Issue.Message,
                IssueCategory = result.Issue.Category,
                ActionTaken = result.Action.Action.ToString(),
                ActionTarget = result.Action.Target,
                AiReasoning = result.Action.Reasoning,
                Success = result.Success,
                Details = result.Details
            };

            var line = JsonSerializer.Serialize(entry, JsonOpts);

            lock (_writeLock)
            {
                RotateIfNeeded();
                File.AppendAllText(_logPath, line + Environment.NewLine);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write audit log to '{Path}'", _logPath);
        }
    }

    /// <summary>
    /// Rotates the audit log file when it exceeds the configured size limit.
    /// The current file is renamed to audit.log.1 (overwriting any existing .1 file),
    /// and a fresh audit.log is started. Must be called inside _writeLock.
    /// </summary>
    private void RotateIfNeeded()
    {
        if (_maxSizeBytes <= 0)
            return;

        if (!File.Exists(_logPath))
            return;

        var info = new FileInfo(_logPath);
        if (info.Length < _maxSizeBytes)
            return;

        // Rotate: rename current log to .1 backup, start fresh
        var rotatedPath = _logPath + ".1";
        try
        {
            if (File.Exists(rotatedPath))
                File.Delete(rotatedPath);

            File.Move(_logPath, rotatedPath);
            _logger.LogInformation(
                "Audit log rotated: '{OldPath}' → '{NewPath}' ({SizeMb:F2} MB)",
                _logPath, rotatedPath, info.Length / (1024.0 * 1024));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not rotate audit log '{Path}'", _logPath);
        }
    }

    private sealed class AuditEntry
    {
        public DateTimeOffset Timestamp { get; set; }
        public string IssueSource { get; set; } = "";
        public string IssueMessage { get; set; } = "";
        public string IssueCategory { get; set; } = "";
        public string ActionTaken { get; set; } = "";
        public string ActionTarget { get; set; } = "";
        public string AiReasoning { get; set; } = "";
        public bool Success { get; set; }
        public string Details { get; set; } = "";
    }
}
