using ServerHealer;
using ServerHealer.Configuration;
using ServerHealer.Services;

var builder = Host.CreateApplicationBuilder(args);

// Bind configuration sections
builder.Services.Configure<ServerHealerOptions>(
    builder.Configuration.GetSection(ServerHealerOptions.SectionName));
builder.Services.Configure<ClaudeOptions>(
    builder.Configuration.GetSection(ClaudeOptions.SectionName));
builder.Services.Configure<EmailOptions>(
    builder.Configuration.GetSection(EmailOptions.SectionName));

// Register services
builder.Services.AddSingleton<MonitorService>();
builder.Services.AddSingleton<AIService>();
builder.Services.AddSingleton<ExecutorService>();
builder.Services.AddSingleton<GuardrailService>();
builder.Services.AddSingleton<AuditLogService>();
builder.Services.AddSingleton<EmailService>();

// Register the Worker
builder.Services.AddHostedService<Worker>();

// Enable running as a Windows Service
builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "ServerHealer";
});

var host = builder.Build();
host.Run();
