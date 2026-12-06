using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Win10Clean.Core.Cleaning;
using Win10Clean.Core.Rules;
using Win10Clean.Scanner;
using Win10Clean.Service;
using Win10Clean.Service.Ipc;

var builder = Host.CreateApplicationBuilder(args);

// 以 Windows 服务方式启动时自动处理服务生命周期；从控制台运行时就是一个普通的控制台程序，方便调试。
builder.Services.AddWindowsService(options => options.ServiceName = "Win10Clean");

builder.Services.AddOptions<ServiceOptions>()
    .Bind(builder.Configuration.GetSection(ServiceOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(20));

// 结构化 JSON 日志，每条都带请求 ID。不记录任何文件内容或用户数据。
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(options =>
{
    options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    options.UseUtcTimestamp = true;
});

if (WindowsServiceHelpers.IsWindowsService())
{
    // 作为服务运行时没有控制台，日志改写入 Windows 事件日志（可在“事件查看器 > 应用程序”里查看）。
    builder.Logging.AddEventLog(settings => settings.SourceName = "Win10Clean");
}

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IRuleCatalog, BuiltInRuleCatalog>();
builder.Services.AddSingleton<IJunkScanner>(sp => new ParallelJunkScanner(
    sp.GetRequiredService<IOptions<ServiceOptions>>().Value.MaxParallelism,
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<QuarantineStore>(sp => new QuarantineStore(
    sp.GetRequiredService<IOptions<ServiceOptions>>().Value.ResolveQuarantineDirectory(),
    sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<ICleaner, QuarantineCleaner>();
builder.Services.AddSingleton<StartupApprovedStore>();
builder.Services.AddSingleton<UninstallRegistryStore>();
builder.Services.AddSingleton<RequestDispatcher>();
builder.Services.AddHostedService<PipeServerService>();
builder.Services.AddHostedService<QuarantineMaintenanceService>();

var host = builder.Build();

var startupOptions = host.Services.GetRequiredService<IOptions<ServiceOptions>>().Value;
var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");
startupLogger.LogInformation(
    "Win10Clean service {Version} starting. Pipe: {PipeName}; elevated: {IsElevated}; running as service: {IsService}; quarantine: {Quarantine}",
    typeof(ServiceOptions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    startupOptions.PipeName,
    ClientIdentityResolver.IsCurrentProcessElevated(),
    WindowsServiceHelpers.IsWindowsService(),
    startupOptions.ResolveQuarantineDirectory());

host.Run();

public partial class Program;
