namespace ServerHealer.Models;

/// <summary>
/// The set of safe actions the AI is allowed to recommend.
/// </summary>
public enum SafeAction
{
    RestartAppPool,
    RestartService,
    RecycleAppPool,
    NotifyAdmin
}

/// <summary>
/// Represents the AI's recommended fix for a detected issue.
/// </summary>
public sealed class HealingAction
{
    public SafeAction Action { get; set; }
    public string Target { get; set; } = string.Empty;
    public string Reasoning { get; set; } = string.Empty;
}
