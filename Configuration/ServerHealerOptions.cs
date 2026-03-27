namespace ServerHealer.Configuration;

/// <summary>
/// Configuration options for the ServerHealer application.
/// Bound from appsettings.json section "ServerHealer".
/// </summary>
public sealed class ServerHealerOptions
{
    public const string SectionName = "ServerHealer";

    /// <summary>How often the monitor polls for issues (seconds). Default: 60 seconds.</summary>
    public int PollingIntervalSeconds { get; set; } = 60;

    /// <summary>Windows services to monitor. If empty, no service monitoring occurs.</summary>
    public List<string> MonitoredServices { get; set; } = new();

    /// <summary>IIS application pools to monitor. If empty, no AppPool monitoring occurs.</summary>
    public List<string> MonitoredAppPools { get; set; } = new();

    /// <summary>Max number of healing attempts per target within the cooldown window.</summary>
    public int MaxRetriesPerTarget { get; set; } = 3;

    /// <summary>Cooldown window in hours. After MaxRetries within this window, further attempts are blocked.</summary>
    public int CooldownWindowHours { get; set; } = 24;

    /// <summary>Event log names to monitor (e.g., "Application", "System").</summary>
    public List<string> EventLogNames { get; set; } = new() { "Application" };

    /// <summary>Minimum Event Log level to process (Error = 1, Warning = 2).</summary>
    public int MinEventLevel { get; set; } = 1;

    /// <summary>Admin email for NotifyAdmin action (placeholder for SMTP integration).</summary>
    public string AdminEmail { get; set; } = string.Empty;

    /// <summary>HTTP URLs to health-check each cycle (e.g., "http://localhost/health").</summary>
    public List<string> HealthCheckUrls { get; set; } = new();

    /// <summary>HTTP timeout in seconds for health checks.</summary>
    public int HealthCheckTimeoutSeconds { get; set; } = 10;

    /// <summary>Disk usage percent threshold to trigger a DiskSpaceLow issue.</summary>
    public double DiskSpaceThresholdPercent { get; set; } = 90;

    /// <summary>Drive letters to monitor for disk space (e.g., "C", "D").</summary>
    public List<string> MonitoredDrives { get; set; } = new() { "C" };

    /// <summary>File path for the persistent audit log. Empty disables file auditing.</summary>
    public string AuditLogPath { get; set; } = string.Empty;

    /// <summary>
    /// How long (minutes) to suppress re-processing the same issue after it has been handled.
    /// Prevents the AI from being called and NotifyAdmin from firing every poll cycle
    /// for the same persistent issue (e.g., a service that stays down). Default: 10 minutes.
    /// </summary>
    public int IssueCooldownMinutes { get; set; } = 10;

    /// <summary>
    /// Separate cooldown (minutes) for NotifyAdmin escalations on the same issue source.
    /// Prevents admin-notification spam when a guardrail blocks a heal action repeatedly.
    /// Default: 60 minutes.
    /// </summary>
    public int NotifyAdminCooldownMinutes { get; set; } = 60;

    /// <summary>
    /// Maximum audit log file size in megabytes before it is rotated.
    /// 0 = no rotation (grow unboundedly). Default: 10 MB.
    /// </summary>
    public int AuditLogMaxSizeMb { get; set; } = 10;
}

/// <summary>
/// Configuration for Outlook email notifications.
/// Used for critical alerts (immediate) and hourly healing reports.
/// </summary>
public sealed class EmailOptions
{
    public const string SectionName = "Email";

    /// <summary>Set to true to enable email notifications. Default: false.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Outlook SMTP server. Default: smtp.office365.com</summary>
    public string SmtpHost { get; set; } = "smtp.office365.com";

    /// <summary>Outlook SMTP port. Default: 587 (TLS).</summary>
    public int SmtpPort { get; set; } = 587;

    /// <summary>Your Outlook sender email address (e.g. server@yourcompany.com).</summary>
    public string SenderEmail { get; set; } = string.Empty;

    /// <summary>
    /// Outlook account password or App Password.
    /// Prefer environment variable EMAIL_PASSWORD to keep this out of config files.
    /// </summary>
    public string SenderPassword { get; set; } = string.Empty;

    /// <summary>Admin email address to receive alerts and reports.</summary>
    public string RecipientEmail { get; set; } = string.Empty;

    /// <summary>Send an immediate email when a critical issue is detected. Default: true.</summary>
    public bool SendOnCriticalIssue { get; set; } = true;

    /// <summary>Send an hourly summary email if any healing tasks were performed. Default: true.</summary>
    public bool SendHourlyReport { get; set; } = true;

    /// <summary>How often (minutes) to send the digest report. Default: 60 minutes.</summary>
    public int HourlyReportIntervalMinutes { get; set; } = 60;
}

/// <summary>
/// Configuration for the Anthropic Claude AI integration.
/// </summary>
public sealed class ClaudeOptions
{
    public const string SectionName = "Claude";

    /// <summary>Anthropic API key. Prefer environment variable ANTHROPIC_API_KEY.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Claude model ID to use (e.g. claude-3-5-haiku-20241022, claude-3-5-sonnet-20241022).</summary>
    public string Model { get; set; } = "claude-3-5-haiku-20241022";

    /// <summary>Max tokens for AI response.</summary>
    public int MaxTokens { get; set; } = 1024;
}
