namespace ServerHealer.Models;

/// <summary>
/// Represents an issue detected by the monitoring system.
/// </summary>
public sealed class DetectedIssue
{
    public string Source { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public DateTimeOffset DetectedAt { get; set; } = DateTimeOffset.UtcNow;
    public long? EventId { get; set; }
}
