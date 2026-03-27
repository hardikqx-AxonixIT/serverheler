# ServerHealer — Project Documentation

## What is ServerHealer?

ServerHealer is an **automatic Windows Server monitoring and self-healing service**.

Think of it like a **doctor for your server** that works 24 hours a day, 7 days a week.
Normally when something breaks on a server (website goes down, database stops, disk gets full),
someone gets called at 2 AM to fix it manually. ServerHealer removes that problem — it detects
the issue, fixes it automatically (or asks Claude AI for advice), and emails you a report.

---

## Where Can You Use It?

| Scenario | Example |
|---|---|
| Insurance software server (like Nexsure) | Keeps IIS and SQL Server running automatically |
| Any Windows web server | ASP.NET / .NET apps hosted on IIS |
| Small IT teams | No dedicated ops person needed overnight |
| After-hours coverage | Fixes problems at 2 AM without waking anyone |
| Multiple client servers | Deploy on each client's server separately |

> **Not suitable for:** Linux servers, complex issues needing human judgment,
> or database data problems (it never touches application data).

---

## What Does It Watch?

Every **60 seconds** it checks 5 things on the server:

```
┌──────────────────────────────────────────────────────────┐
│  1. Windows Event Logs  →  New Error / Warning entries   │
│  2. Windows Services    →  Is IIS / SQL Server running?  │
│  3. IIS App Pools       →  Is the website pool up?       │
│  4. Health Check URLs   →  Is the app responding?        │
│  5. Disk Space          →  Is the drive 90%+ full?       │
└──────────────────────────────────────────────────────────┘
```

---

## How Does It Work? (Step by Step)

```
Step 1 — MONITOR
    Every 60 seconds, scan the server for problems.
    Example: "IIS App Pool 'DefaultAppPool' is stopped."

Step 2 — ANALYZE
    ┌─ ServiceDown or AppPoolDown?
    │     → DIRECT HEAL: restart immediately — no AI needed (faster, cheaper)
    └─ All other issues (Event Log errors, health check failures, etc.)?
          → Ask Claude AI what to do

Step 3 — GUARDRAIL CHECK
    Has it already tried to fix this 3 times today?
      → Yes: Block the fix. Send admin notification + email instead.
      → No:  Allow the fix to proceed.

Step 4 — EXECUTE
    Automatically perform the fix (restart app pool, restart service, etc.)
    No human needed!

Step 5 — LOG + NOTIFY (Audit + Email)
    Write the result to audit.log.
    If critical (NotifyAdmin or failed heal) → send immediate alert email.
    Every 60 minutes (if any tasks were done) → send digest report email.
```

---

## What Actions Can It Take?

Only **4 safe actions** are allowed. It cannot delete files, modify databases,
or take any destructive action.

| Action | What It Does |
|---|---|
| `RestartService` | Restarts a Windows Service (e.g. IIS, SQL Server) |
| `RestartAppPool` | Fully stops and starts an IIS Application Pool |
| `RecycleAppPool` | Gently recycles an IIS Application Pool (softer fix) |
| `NotifyAdmin` | Logs a warning + sends email when it cannot fix the issue automatically |

---

## Auto-Fix Capability by Issue Type

| Issue Detected | How It's Fixed | Action Taken |
|---|---|---|
| Windows Service stopped | **Direct (no AI)** | `RestartService` |
| IIS App Pool stopped | **Direct (no AI)** | `RestartAppPool` |
| Health check failed / timeout | AI decision | `RecycleAppPool` |
| Windows Event Log error | AI decision | Restarts the related service |
| **Disk space 90%+ full** | **No auto-fix** | **NotifyAdmin + Email** |

> **Direct heal (no AI):** For stopped services and app pools, ServerHealer acts immediately
> without calling Claude AI. This is faster, costs nothing, and still works if the API is down.
>
> **Why can't disk space be auto-fixed?**
> Disk is full because of old logs, backups, or application data.
> Deleting the wrong files could break the application or cause data loss.
> So the system always escalates disk space issues to the admin for manual review.

---

## Adding Windows Services for Auto-Restart

Any Windows service you add to `MonitoredServices` in `appsettings.json` will be
**automatically restarted** if it stops — no code change, no rebuild required.

### How to add a service

Open `appsettings.json` and add the service name to the list:

```json
"ServerHealer": {
  "MonitoredServices": [
    "W3SVC",
    "MSSQLSERVER",
    "OracleServiceXE",
    "RabbitMQ",
    "YourCustomService"
  ]
}
```

Save the file and restart the ServerHealer service. That's it.

### How to find the correct service name

> Use the **service name** (short internal name), NOT the display name.

**Method 1 — services.msc (GUI)**
1. Press `Win + R` → type `services.msc` → press Enter
2. Right-click a service → click **Properties**
3. The **"Service name"** field at the top is what you put in `appsettings.json`

```
Display name:  World Wide Web Publishing Service   ← DO NOT use this
Service name:  W3SVC                               ← Use this ✓
```

**Method 2 — Command Prompt**
```cmd
sc query
```
Lists all services with their short `SERVICE_NAME` on the left.

### Common service names

| Service | Name in appsettings.json |
|---|---|
| IIS (Web Server) | `W3SVC` |
| SQL Server (default instance) | `MSSQLSERVER` |
| SQL Server (named instance) | `MSSQL$INSTANCENAME` |
| SQL Server Agent | `SQLSERVERAGENT` |
| Oracle Database | `OracleServiceXE` |
| RabbitMQ | `RabbitMQ` |
| Windows Print Spooler | `Spooler` |
| Remote Desktop | `TermService` |

### What happens when a service stops

```
Service 'MSSQLSERVER' stops at 3:00 AM.

3:00:00   ServerHealer detects: Service 'MSSQLSERVER' is stopped.
3:00:00   Category = ServiceDown → DIRECT HEAL (no AI call).
3:00:00   Guardrail check: attempts today = 0 — allowed.
3:00:01   ServerHealer stops → waits → starts MSSQLSERVER.
3:00:05   SQL Server is running again.
3:00:05   Audit log written. Digest email queued.
          Nobody woke up.
```

> **If a service keeps crashing** (e.g. stops again within the cooldown window),
> ServerHealer will attempt up to 3 restarts within 24 hours.
> After the 3rd attempt it stops trying and sends a **critical alert email** to the admin
> so a human can investigate the root cause.

---

## Configurable Polling Interval

The monitoring interval is fully configurable in `appsettings.json`:

```json
"ServerHealer": {
  "PollingIntervalSeconds": 60
}
```

| Value | Effect |
|---|---|
| `30` | Scan every 30 seconds (aggressive, more responsive) |
| `60` | Scan every 60 seconds (default — balanced) |
| `120` | Scan every 2 minutes (light monitoring) |

Change this value and restart the service. No rebuild required.

---

## Email Notifications (Outlook)

ServerHealer can send two types of email notifications via Outlook SMTP:

### 1. Critical Alert (Immediate)
Sent immediately when:
- A `NotifyAdmin` action is triggered (guardrail blocked too many retries)
- A healing action **fails** (e.g. service restart failed)
- Disk space is critically low

**Example subject:** `[ServerHealer ALERT] ServiceDown — WindowsService:W3SVC`

### 2. Hourly Digest Report
Sent every 60 minutes **only if healing tasks were performed** during that window.
Lists all actions taken, their results, and reasoning.

**Example subject:** `[ServerHealer Report] 3 healing task(s) performed — 2026-03-26 02:00`

### Email Setup

Set these values in `appsettings.json` under the `"Email"` section:

```json
"Email": {
  "Enabled": true,
  "SmtpHost": "smtp.office365.com",
  "SmtpPort": 587,
  "SenderEmail": "server@yourcompany.com",
  "SenderPassword": "",
  "RecipientEmail": "admin@yourcompany.com",
  "SendOnCriticalIssue": true,
  "SendHourlyReport": true,
  "HourlyReportIntervalMinutes": 60
}
```

> **Security tip:** Never put your password in `appsettings.json` in production.
> Instead, set the Windows environment variable:
> ```cmd
> setx EMAIL_PASSWORD "your-outlook-password" /M
> ```
> ServerHealer reads `EMAIL_PASSWORD` automatically when `SenderPassword` is empty.

---

## Loop & Spam Protection

The system has built-in protection to prevent running in circles:

| Protection | How It Works |
|---|---|
| **Max Retries** | Only tries to fix the same target 3 times within 24 hours |
| **Issue Cooldown** | After fixing an issue, waits 10 minutes before processing it again |
| **NotifyAdmin Cooldown** | Only sends one admin notification per issue per 60 minutes |
| **Intra-cycle Dedup** | Skips the same issue if it appears twice in one scan |

If an issue keeps happening after 3 fix attempts, it escalates to `NotifyAdmin`
instead of looping forever.

---

## Real Example — Nexsure Website Goes Down

```
11:45 PM   Nexsure website goes down.

11:45:00   ServerHealer detects: "AppPool 'DefaultAppPool' is stopped."

11:45:00   Category = AppPoolDown → DIRECT HEAL (no AI call needed).

11:45:00   Guardrail check: Only 0 attempts today — allowed.

11:45:01   ServerHealer restarts the app pool.

11:45:03   Website is back online.

11:45:03   Audit log: "Healed at 11:45 PM — RestartAppPool succeeded."

           Nobody woke up. Nobody got called.
```

---

## Project File Structure

```
ServerHealer/
│
├── Worker.cs                         ← Main loop — runs every 60 seconds
│
├── Services/
│   ├── MonitorService.cs             ← Detects problems (the "eyes")
│   ├── AIService.cs                  ← Asks Claude AI for advice (the "advisor")
│   ├── GuardrailService.cs           ← Prevents loops and spam (the "safety net")
│   ├── ExecutorService.cs            ← Performs the fix (the "hands")
│   ├── AuditLogService.cs            ← Logs everything (the "diary")
│   └── EmailService.cs               ← Sends email alerts and digest reports
│
├── Models/
│   ├── DetectedIssue.cs              ← Represents a detected problem
│   ├── HealingAction.cs              ← Represents what to do (action + target)
│   └── HealingResult.cs              ← Represents the outcome (success/fail)
│
├── Configuration/
│   └── ServerHealerOptions.cs        ← All settings (polling, retries, cooldowns, email)
│
├── appsettings.json                  ← Your configuration file
├── DOCUMENTATION.md                  ← This file
└── ServerHealer.csproj               ← .NET project file
```

---

## Configuration Reference (appsettings.json)

```json
"ServerHealer": {
  "PollingIntervalSeconds": 60,        // How often to scan (seconds) — configurable
  "MonitoredServices": ["W3SVC", "MSSQLSERVER"],  // Services to watch — auto-restarted if stopped
  "MonitoredAppPools": ["DefaultAppPool"],         // IIS app pools — auto-restarted if stopped
  "HealthCheckUrls": ["http://localhost/health"],  // URLs to ping
  "MonitoredDrives": ["C"],            // Drives to check for disk space
  "DiskSpaceThresholdPercent": 90,     // Alert when drive is this % full
  "EventLogNames": ["Application", "System"],      // Windows event logs to read
  "MinEventLevel": 1,                  // 1 = Errors only, 2 = Errors + Warnings
  "AdminEmail": "",                    // Legacy field (email now uses the Email section)
  "MaxRetriesPerTarget": 3,            // Max fix attempts per target per 24h
  "CooldownWindowHours": 24,           // Retry window in hours
  "IssueCooldownMinutes": 10,          // Wait before re-processing same issue
  "NotifyAdminCooldownMinutes": 60,    // Wait between admin notifications
  "AuditLogPath": "C:\\ServerHealer\\audit.log",   // Where to write the log
  "AuditLogMaxSizeMb": 10             // Rotate log when it reaches this size
},
"Claude": {
  "ApiKey": "",                        // Your Anthropic API key
  "Model": "claude-3-5-haiku-20241022", // AI model (fast and cost-effective)
  "MaxTokens": 1024                    // Max AI response length
},
"Email": {
  "Enabled": false,                    // Set to true to enable email notifications
  "SmtpHost": "smtp.office365.com",    // Outlook SMTP server
  "SmtpPort": 587,                     // TLS port
  "SenderEmail": "",                   // Your Outlook sender address
  "SenderPassword": "",                // Password (or use EMAIL_PASSWORD env var)
  "RecipientEmail": "",                // Admin email to receive alerts
  "SendOnCriticalIssue": true,         // Immediate alert for critical issues
  "SendHourlyReport": true,            // Digest report every hour (if tasks performed)
  "HourlyReportIntervalMinutes": 60    // How often to send the digest (minutes)
}
```

---

## Setup Guide

### Step 1 — Get an Anthropic API Key
1. Go to **https://console.anthropic.com**
2. Sign in or create an account
3. Go to **API Keys** and click **"Create Key"**
4. Copy the key (starts with `sk-ant-...`)

### Step 2 — Set the API Key
Set it as a Windows environment variable (recommended — keeps it out of config files):
```cmd
setx ANTHROPIC_API_KEY "sk-ant-..." /M
```
Or put it directly in `appsettings.json` under `"Claude": { "ApiKey": "sk-ant-..." }` for development only.

### Step 3 — Configure What to Monitor
Edit `appsettings.json` and fill in:
- The Windows services running on your server
- The IIS app pool names
- Your health check URL (if your app has one)

### Step 4 — Configure Email (Optional)
In `appsettings.json`, set `Email.Enabled` to `true` and fill in:
- `SenderEmail` — your Outlook address
- `RecipientEmail` — where alerts should go
- Set the password via environment variable:
```cmd
setx EMAIL_PASSWORD "your-password" /M
```

### Step 5 — Build the Project
```cmd
cd D:\Nexure\Dyad-Inc\AdminMindLogFixer\ServerHealer
dotnet build
dotnet publish -c Release -o C:\ServerHealer
```

### Step 6 — Install as a Windows Service
```cmd
sc create ServerHealer binPath="C:\ServerHealer\ServerHealer.exe"
sc description ServerHealer "Automatic server monitoring and self-healing service"
sc start ServerHealer
```

The service now runs automatically in the background and restarts with Windows.

### Step 7 — Check the Audit Log
All healing activity is written to:
```
C:\ServerHealer\audit.log
```
Each line is a JSON entry showing what was detected, what was done, and whether it succeeded.

---

## Audit Log Format

Each line in `audit.log` looks like this:
```json
{
  "timestamp": "2026-03-26T02:34:11+00:00",
  "issueSource": "AppPool:DefaultAppPool",
  "issueMessage": "IIS Application Pool 'DefaultAppPool' is stopped.",
  "issueCategory": "AppPoolDown",
  "actionTaken": "RestartAppPool",
  "actionTarget": "DefaultAppPool",
  "aiReasoning": "IIS Application Pool 'DefaultAppPool' is stopped — direct auto-restart (no AI).",
  "success": true,
  "details": "AppPool 'DefaultAppPool' restarted successfully."
}
```

---

## Technology Stack

| Component | Technology |
|---|---|
| Language | C# / .NET 8 |
| Host | Windows Service |
| AI Provider | Claude by Anthropic (official SDK) |
| AI Model | claude-3-5-haiku-20241022 |
| IIS Management | Microsoft.Web.Administration |
| Service Control | System.ServiceProcess |
| Email | System.Net.Mail (Outlook / SMTP) |
| Configuration | appsettings.json (.NET Options pattern) |
| Logging | Microsoft.Extensions.Logging |

---

## Cost

| Item | Cost |
|---|---|
| Claude API (`claude-3-5-haiku`) | Pay per use — very low cost (~$0.001 per fix) |
| Direct heal (ServiceDown/AppPoolDown) | **Free** — no AI call made |
| .NET Runtime | Free |
| Server | Runs on your existing Windows server |

> Claude Haiku is the fastest and most affordable Claude model — ideal for
> server monitoring where responses are short and frequent.
> Direct heal for stopped services/pools costs nothing at all.

---

*ServerHealer — Automatic Windows Server Self-Healing Service*
