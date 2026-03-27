using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Options;
using ServerHealer.Configuration;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// Email notification service for Outlook SMTP.
/// Sends an immediate critical alert when a serious issue occurs and
/// batches all performed healing tasks into a periodic digest report.
/// </summary>
public sealed class EmailService
{
    private readonly ILogger<EmailService> _logger;
    private readonly EmailOptions _options;

    // Hourly digest buffer — accumulates results between report sends
    private readonly List<HealingResult> _digestBuffer = new();
    private readonly object _bufferLock = new();
    private DateTimeOffset _lastDigestSent = DateTimeOffset.MinValue;

    public EmailService(ILogger<EmailService> logger, IOptions<EmailOptions> options)
    {
        _logger = logger;
        _options = options.Value;
    }

    /// <summary>
    /// Sends an immediate critical alert email.
    /// Called when a NotifyAdmin action is executed or a healing action fails.
    /// </summary>
    public async Task SendCriticalAlertAsync(DetectedIssue issue, HealingAction action, HealingResult result)
    {
        if (!_options.Enabled || !_options.SendOnCriticalIssue)
            return;

        var subject = $"[ServerHealer ALERT] {issue.Category} — {issue.Source}";
        var body = BuildAlertBody(issue, action, result);
        await SendEmailAsync(subject, body);
    }

    /// <summary>
    /// Buffers a completed healing task for inclusion in the next digest report.
    /// Call this after every executed action (success or failure).
    /// </summary>
    public void TrackHealingTask(HealingResult result)
    {
        if (!_options.Enabled || !_options.SendHourlyReport)
            return;

        lock (_bufferLock)
        {
            _digestBuffer.Add(result);
        }
    }

    /// <summary>
    /// Checks whether the digest interval has elapsed and, if buffered tasks exist,
    /// sends the healing report and clears the buffer.
    /// Call once per poll cycle (runs after all issues are processed).
    /// </summary>
    public async Task SendHourlyDigestIfNeededAsync()
    {
        if (!_options.Enabled || !_options.SendHourlyReport)
            return;

        var elapsed = DateTimeOffset.UtcNow - _lastDigestSent;
        if (elapsed < TimeSpan.FromMinutes(_options.HourlyReportIntervalMinutes))
            return;

        List<HealingResult> snapshot;
        lock (_bufferLock)
        {
            if (_digestBuffer.Count == 0)
            {
                // No tasks this period — reset the timer and skip the report
                _lastDigestSent = DateTimeOffset.UtcNow;
                return;
            }

            snapshot = new List<HealingResult>(_digestBuffer);
            _digestBuffer.Clear();
        }

        _lastDigestSent = DateTimeOffset.UtcNow;

        var subject = $"[ServerHealer Report] {snapshot.Count} healing task(s) performed — {DateTime.Now:yyyy-MM-dd HH:mm}";
        var body = BuildDigestBody(snapshot);
        await SendEmailAsync(subject, body);
    }

    // ─── Body Builders ────────────────────────────────────────────────────────

    private static string BuildAlertBody(DetectedIssue issue, HealingAction action, HealingResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ServerHealer — Critical Issue Alert");
        sb.AppendLine(new string('=', 50));
        sb.AppendLine();
        sb.AppendLine($"Detected At : {issue.DetectedAt:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Source      : {issue.Source}");
        sb.AppendLine($"Category    : {issue.Category}");
        sb.AppendLine($"Message     : {issue.Message}");
        sb.AppendLine();
        sb.AppendLine("Action Taken");
        sb.AppendLine(new string('-', 30));
        sb.AppendLine($"Action      : {action.Action}");
        sb.AppendLine($"Target      : {action.Target}");
        sb.AppendLine($"Reasoning   : {action.Reasoning}");
        sb.AppendLine($"Outcome     : {(result.Success ? "SUCCESS" : "FAILED")}");
        sb.AppendLine($"Details     : {result.Details}");
        sb.AppendLine();
        sb.AppendLine("Please review the server and take manual action if required.");
        sb.AppendLine();
        sb.AppendLine("-- ServerHealer Automatic Monitoring Service");
        return sb.ToString();
    }

    private static string BuildDigestBody(List<HealingResult> tasks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ServerHealer — Healing Report");
        sb.AppendLine(new string('=', 50));
        sb.AppendLine($"Report Time  : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Total Tasks  : {tasks.Count}");
        sb.AppendLine($"Successful   : {tasks.Count(t => t.Success)}");
        sb.AppendLine($"Failed       : {tasks.Count(t => !t.Success)}");
        sb.AppendLine();

        for (int i = 0; i < tasks.Count; i++)
        {
            var r = tasks[i];
            sb.AppendLine($"--- Task {i + 1} of {tasks.Count} ---");
            sb.AppendLine($"  Time      : {r.ExecutedAt:HH:mm:ss}");
            sb.AppendLine($"  Issue     : [{r.Issue.Category}] {r.Issue.Source}");
            sb.AppendLine($"  Message   : {r.Issue.Message[..Math.Min(120, r.Issue.Message.Length)]}");
            sb.AppendLine($"  Action    : {r.Action.Action} on '{r.Action.Target}'");
            sb.AppendLine($"  Reasoning : {r.Action.Reasoning}");
            sb.AppendLine($"  Result    : {(r.Success ? "SUCCESS" : "FAILED")} — {r.Details}");
            sb.AppendLine();
        }

        sb.AppendLine("-- ServerHealer Automatic Monitoring Service");
        return sb.ToString();
    }

    // ─── SMTP Sender ──────────────────────────────────────────────────────────

    private async Task SendEmailAsync(string subject, string body)
    {
        if (string.IsNullOrWhiteSpace(_options.SenderEmail) ||
            string.IsNullOrWhiteSpace(_options.RecipientEmail))
        {
            _logger.LogWarning("Email skipped — SenderEmail or RecipientEmail is not configured");
            return;
        }

        // Resolve password: config value takes priority, then environment variable
        var password = !string.IsNullOrWhiteSpace(_options.SenderPassword)
            ? _options.SenderPassword
            : Environment.GetEnvironmentVariable("EMAIL_PASSWORD") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(password))
        {
            _logger.LogWarning(
                "Email skipped — no password configured " +
                "(set 'Email:SenderPassword' in appsettings.json or the EMAIL_PASSWORD environment variable)");
            return;
        }

        try
        {
            using var smtp = new SmtpClient(_options.SmtpHost, _options.SmtpPort)
            {
                EnableSsl = true,
                Credentials = new NetworkCredential(_options.SenderEmail, password)
            };

            using var message = new MailMessage(_options.SenderEmail, _options.RecipientEmail)
            {
                Subject  = subject,
                Body     = body,
                IsBodyHtml = false
            };

            // SmtpClient.Send is synchronous; wrap in Task.Run to avoid blocking
            await Task.Run(() => smtp.Send(message));

            _logger.LogInformation("Email sent to {Recipient}: {Subject}", _options.RecipientEmail, subject);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send email: {Subject}", subject);
        }
    }
}
