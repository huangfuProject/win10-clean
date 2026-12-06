using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Win10Clean.Core.Formatting;
using Win10Clean.Protocol;

// 只读探测工具。这个程序刻意不提供“清理”命令：它只用来确认服务能连上、能扫描、隔离区能读。
// startup / uninstall-entry 两条会真的写注册表，用来验证请求链路，随时可以改回来。
var known = new[] { RequestActions.Ping, RequestActions.Scan, RequestActions.Quarantine, "startup", "uninstall-entry" };
if (args.Length < 1 || !known.Contains(args[0]))
{
    Console.Error.WriteLine("用法：Win10Clean.Probe <ping|scan|quarantine|startup <user|machine> <run|folder> <名称> <on|off>|uninstall-entry <user|machine> <注册表路径>> [管道名]");
    return 2;
}

var action = args[0] switch
{
    "startup" => RequestActions.StartupSet,
    "uninstall-entry" => RequestActions.RemoveUninstallEntry,
    _ => args[0],
};

// 与服务的 ServiceOptions.DefaultPipeName 保持一致；带参数的命令要把参数个数跳过去。
var pipeIndex = args[0] switch
{
    "startup" => 5,
    "uninstall-entry" => 3,
    _ => 1,
};
var pipeName = args.Length > pipeIndex ? args[pipeIndex] : "Win10Clean.Service";

try
{
    return await RunAsync(action, pipeName, args);
}
catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"无法连接后台服务（管道 {pipeName}）：{ex.Message}");
    return 3;
}

static async Task<int> RunAsync(string action, string pipeName, string[] args)
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
    await pipe.ConnectAsync(timeout.Token);

    using var writer = new StreamWriter(pipe, utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
    using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

    var request = new ClientRequest { RequestId = Guid.NewGuid().ToString("N"), Action = action };
    if (action == RequestActions.StartupSet)
    {
        if (args is not { Length: >= 5 })
        {
            Console.Error.WriteLine("用法：startup <user|machine> <run|folder> <名称> <on|off>");
            return 2;
        }

        request = request with
        {
            Startup = new StartupChange
            {
                Scope = args[1],
                Kind = args[2],
                Name = args[3],
                Enabled = string.Equals(args[4], "on", StringComparison.OrdinalIgnoreCase),
            },
        };
    }
    else if (action == RequestActions.RemoveUninstallEntry)
    {
        if (args is not { Length: >= 3 })
        {
            Console.Error.WriteLine("用法：uninstall-entry <user|machine> <注册表路径>");
            return 2;
        }

        request = request with
        {
            UninstallEntry = new UninstallEntryRef { Scope = args[1], Path = args[2] },
        };
    }

    await writer.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJson.Options));

    while (await reader.ReadLineAsync() is { Length: > 0 } line)
    {
        var message = JsonSerializer.Deserialize<ServerMessage>(line, ProtocolJson.Options);
        if (message is null)
        {
            continue;
        }

        switch (message)
        {
            case PongMessage pong:
                Console.WriteLine($"pong  服务版本 {pong.ServiceVersion}，往返 {pong.ElapsedMilliseconds} ms");
                return 0;

            case ErrorMessage error:
                Console.Error.WriteLine($"error [{error.Code}] {error.Message}");
                return 1;

            case QuarantineSummaryMessage summary:
                Console.WriteLine($"quarantine  批次 {summary.BatchCount}，文件 {summary.EntryCount}，占用 {ByteSize.Format(summary.Bytes)}，保留 {summary.RetentionDays} 天");
                return 0;

            case ScanCompletedMessage scan:
                Console.WriteLine($"scan  {scan.Categories.Count} 个类别，共 {ByteSize.Format(scan.TotalBytes)}（{scan.TotalFiles.ToString("N0", CultureInfo.InvariantCulture)} 个文件），{scan.ElapsedMilliseconds} ms，调用方已提权：{scan.IsElevated}");
                foreach (var category in scan.Categories.OrderByDescending(item => item.Bytes))
                {
                    var flag = string.IsNullOrEmpty(category.Warning) ? string.Empty : $"  ⚠ {category.Warning}";
                    Console.WriteLine($"  {category.CategoryId,-18} {category.Scope,-7} {ByteSize.Format(category.Bytes),10}  {category.Files.ToString("N0", CultureInfo.InvariantCulture),8} 个文件  {category.Title}{flag}");
                }

                return 0;

            case ProgressMessage progress:
                Console.WriteLine($"  … 正在扫描 {progress.CategoryId}：{progress.FilesScanned.ToString("N0", CultureInfo.InvariantCulture)} 个文件，{ByteSize.Format(progress.BytesScanned)}");
                break;

            case StartupSetMessage startup:
                Console.WriteLine($"startup  {startup.Scope}/{startup.Kind} “{startup.Name}” → {(startup.Enabled ? "启用" : "禁用")}：{(startup.Applied ? "成功" : "未生效")}" +
                                  (startup.Message is { Length: > 0 } note ? $"（{note}）" : string.Empty));
                return startup.Applied ? 0 : 1;

            case UninstallEntryMessage entry:
                Console.WriteLine($"uninstall-entry  卸载登记：{(entry.Removed ? "已删除" : "未删除")}" +
                                  (entry.Message is { Length: > 0 } reason ? $"（{reason}）" : string.Empty));
                return entry.Removed ? 0 : 1;
        }
    }

    Console.Error.WriteLine("连接在收到结果之前被关闭。");
    return 4;
}
