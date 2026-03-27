using System.ServiceProcess;
using ServerHealer.Models;

namespace ServerHealer.Services;

/// <summary>
/// The Executor — performs the actual healing actions on the server.
/// Interacts with IIS (Microsoft.Web.Administration) and Windows Services
/// (System.ServiceProcess.ServiceController) with elevated permissions.
/// Critical alerts and digest emails are handled by EmailService in Worker.cs.
/// </summary>
public sealed class ExecutorService
{
    private readonly ILogger<ExecutorService> _logger;

    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(60);

    public ExecutorService(ILogger<ExecutorService> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Executes the healing action and returns the result.
    /// </summary>
    public async Task<HealingResult> ExecuteAsync(HealingAction action, DetectedIssue issue)
    {
        _logger.LogInformation("Executing {Action} on target '{Target}' — Reason: {Reasoning}",
            action.Action, action.Target, action.Reasoning);

        try
        {
            var details = action.Action switch
            {
                SafeAction.RestartAppPool => RestartAppPool(action.Target),
                SafeAction.RecycleAppPool => RecycleAppPool(action.Target),
                SafeAction.RestartService => await RestartServiceAsync(action.Target),
                SafeAction.NotifyAdmin => NotifyAdmin(issue, action),
                _ => $"Unknown action: {action.Action}"
            };

            return new HealingResult
            {
                Success = true,
                Action = action,
                Issue = issue,
                Details = details
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute {Action} on '{Target}'", action.Action, action.Target);

            return new HealingResult
            {
                Success = false,
                Action = action,
                Issue = issue,
                Details = $"Execution failed: {ex.Message}"
            };
        }
    }

    private string RestartAppPool(string poolName)
    {
        using var serverManager = new Microsoft.Web.Administration.ServerManager();
        var pool = serverManager.ApplicationPools[poolName]
            ?? throw new InvalidOperationException($"AppPool '{poolName}' not found.");

        if (pool.State == Microsoft.Web.Administration.ObjectState.Started)
            pool.Stop();

        // Wait briefly for stop
        var maxWait = 10;
        while (pool.State != Microsoft.Web.Administration.ObjectState.Stopped && maxWait-- > 0)
        {
            Thread.Sleep(1000);
        }

        pool.Start();
        _logger.LogInformation("AppPool '{PoolName}' restarted successfully", poolName);
        return $"AppPool '{poolName}' restarted successfully.";
    }

    private string RecycleAppPool(string poolName)
    {
        using var serverManager = new Microsoft.Web.Administration.ServerManager();
        var pool = serverManager.ApplicationPools[poolName]
            ?? throw new InvalidOperationException($"AppPool '{poolName}' not found.");

        pool.Recycle();
        _logger.LogInformation("AppPool '{PoolName}' recycled successfully", poolName);
        return $"AppPool '{poolName}' recycled successfully.";
    }

    private async Task<string> RestartServiceAsync(string serviceName)
    {
        using var sc = new ServiceController(serviceName);
        sc.Refresh();

        if (sc.Status == ServiceControllerStatus.Running ||
            sc.Status == ServiceControllerStatus.StartPending)
        {
            _logger.LogInformation("Stopping service '{ServiceName}'...", serviceName);
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, ServiceTimeout);
        }

        _logger.LogInformation("Starting service '{ServiceName}'...", serviceName);
        sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, ServiceTimeout);

        await Task.CompletedTask; // Keep async signature for consistency
        _logger.LogInformation("Service '{ServiceName}' restarted successfully", serviceName);
        return $"Service '{serviceName}' restarted successfully.";
    }

    private string NotifyAdmin(DetectedIssue issue, HealingAction action)
    {
        var message = $"[ADMIN ALERT] Issue detected:\n" +
                      $"  Source: {issue.Source}\n" +
                      $"  Message: {issue.Message}\n" +
                      $"  Recommendation: {action.Action} on '{action.Target}'\n" +
                      $"  Reasoning: {action.Reasoning}";

        _logger.LogWarning("{AdminNotification}", message);

        // Email notification is handled by EmailService (called from Worker.cs)
        return $"Admin notified. Issue: {issue.Source} — {issue.Message[..Math.Min(100, issue.Message.Length)]}";
    }
}
