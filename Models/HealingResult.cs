namespace ServerHealer.Models;

/// <summary>
/// The outcome of an attempted healing action.
/// </summary>
public sealed class HealingResult
{
    public bool Success { get; set; }
    public HealingAction Action { get; set; } = default!;
    public DetectedIssue Issue { get; set; } = default!;
    public string Details { get; set; } = string.Empty;
    public DateTimeOffset ExecutedAt { get; set; } = DateTimeOffset.UtcNow;
}
