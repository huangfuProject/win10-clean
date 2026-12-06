using System.IO;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Win10Clean.Protocol;

namespace Win10Clean.App.Services;

/// <summary>后台服务不存在或没有响应。</summary>
public sealed class ServiceUnavailableException()
    : Exception("后台服务没有响应。");

/// <summary>请求进行到一半连接断了。</summary>
public sealed class ServiceConnectionException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>后台服务返回的可预期错误。</summary>
public sealed class ServerErrorException(string code, string message)
    : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>把技术性的异常翻译成给用户看的中文提示。</summary>
public static class UserFacing
{
    public static string Describe(Exception exception) => exception switch
    {
        ServerErrorException error => DescribeCode(error.Code, error.Message),
        ServiceUnavailableException => "无法连接到后台服务。请确认 Win10Clean 服务正在运行；如果没有，请重新安装本软件。",
        ServiceConnectionException => "与后台服务的连接中断了，请重试。",
        OperationCanceledException => "已取消。",
        TimeoutException => "操作超时，请重试。",
        UnauthorizedAccessException => "没有权限执行这个操作。可以右键以管理员身份运行后再试。",
        FileNotFoundException => "找不到文件，它可能已经被移动或删除。",
        IOException => "访问文件时出错，文件可能正在被使用。",
        _ => "发生了未预期的错误：" + exception.Message,
    };

    private static string DescribeCode(string code, string fallback) => code switch
    {
        "elevation_required" => "清理系统级项目需要管理员权限。请右键以管理员身份运行本程序。",
        "unknown_category" => "所选的清理类别无效，请重新扫描。",
        "invalid_request" => "请求无效，请重新扫描后再试。",
        "unknown_action" => "后台服务不支持这个操作，可能版本不匹配，请重新安装。",
        "unauthorized" => "没有权限执行这个操作。",
        "internal_error" => "后台服务发生了内部错误，详情请查看事件查看器中的 Win10Clean 日志。",
        "cancelled" => "操作已取消。",
        _ => fallback,
    };
}

/// <summary>
/// 后台服务的客户端。每次请求用一个独立的管道连接；
/// 服务端在连接断开时会中止对应的操作，所以取消只需要断开连接。
/// </summary>
public sealed class ServiceClient(AppConfig config)
{
    private const int ConnectAttempts = 3;

    public string PipeName => config.PipeName;

    /// <summary>服务是否在运行。启动时用来决定走后台服务还是本地回退。</summary>
    public async Task<bool> IsServiceAvailableAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var message in SendAsync(RequestActions.Ping, null, ct).ConfigureAwait(false))
            {
                if (message.IsTerminal())
                {
                    return message is PongMessage;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceConnectionException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>启动时用的快速探测：只试一次，服务没在运行时不反复重试，不拖慢启动。</summary>
    public async Task<bool> ProbeAsync(TimeSpan timeout, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", config.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);
            await WriteRequestAsync(pipe, new ClientRequest
            {
                RequestId = Guid.NewGuid().ToString("N"),
                Action = RequestActions.Ping,
            }, limit.Token).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, Wire.Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            var line = await reader.ReadLineAsync(limit.Token).ConfigureAwait(false);
            return line is not null && JsonSerializer.Deserialize<ServerMessage>(line, ProtocolJson.Options) is PongMessage;
        }
        catch (Exception ex) when (ex is ServiceConnectionException or IOException or TimeoutException or JsonException or OperationCanceledException)
        {
            return false;
        }
        finally
        {
            pipe.Dispose();
        }
    }

    public async IAsyncEnumerable<ServerMessage> SendAsync(
        string action,
        IReadOnlyList<string>? categoryIds,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var request = new ClientRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            Action = action,
            CategoryIds = categoryIds?.ToArray(),
        };

        await foreach (var message in SendAsync(request, ct).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    /// <summary>让后台服务打开或关闭一个登录项（所有用户的登录项写在受保护的注册表位置）。</summary>
    public async Task<StartupSetMessage> SetStartupAsync(StartupChange change, CancellationToken ct)
    {
        var request = new ClientRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            Action = RequestActions.StartupSet,
            Startup = change,
        };

        await foreach (var message in SendAsync(request, ct).ConfigureAwait(false))
        {
            switch (message)
            {
                case StartupSetMessage result:
                    return result;
                case ErrorMessage error:
                    throw new ServerErrorException(error.Code, error.Message);
            }
        }

        throw new ServiceConnectionException("后台服务没有返回结果。");
    }

    /// <summary>让后台服务删除一条已经失效的卸载登记（所有用户的登记写在受保护的注册表位置）。</summary>
    public async Task<UninstallEntryMessage> RemoveUninstallEntryAsync(UninstallEntryRef reference, CancellationToken ct)
    {
        var request = new ClientRequest
        {
            RequestId = Guid.NewGuid().ToString("N"),
            Action = RequestActions.RemoveUninstallEntry,
            UninstallEntry = reference,
        };

        await foreach (var message in SendAsync(request, ct).ConfigureAwait(false))
        {
            switch (message)
            {
                case UninstallEntryMessage result:
                    return result;
                case ErrorMessage error:
                    throw new ServerErrorException(error.Code, error.Message);
            }
        }

        throw new ServiceConnectionException("后台服务没有返回结果。");
    }

    public async IAsyncEnumerable<ServerMessage> SendAsync(
        ClientRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var pipe = await ConnectAsync(ct).ConfigureAwait(false);
        using (pipe)
        {
            await WriteRequestAsync(pipe, request, ct).ConfigureAwait(false);

            using var reader = new StreamReader(pipe, Wire.Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            while (true)
            {
                ServerMessage? message;
                try
                {
                    var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                    {
                        throw new ServiceConnectionException("连接在操作完成之前被关闭了。");
                    }

                    message = JsonSerializer.Deserialize<ServerMessage>(line, ProtocolJson.Options);
                    if (message is null)
                    {
                        throw new ServiceConnectionException("后台服务返回了无法识别的内容。");
                    }
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonException)
                {
                    throw new ServiceConnectionException("与后台服务的通信中断了，请重试。", ex);
                }

                yield return message;

                if (message.IsTerminal())
                {
                    yield break;
                }
            }
        }
    }

    // 管道实例偶尔会“正忙”，短暂重试几次即可；重试之后仍连不上才认为服务没有运行。
    private async Task<NamedPipeClientStream> ConnectAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < ConnectAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var pipe = new NamedPipeClientStream(".", config.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(config.ConnectTimeout);
                await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                return pipe;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                pipe.Dispose();
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(300 * (attempt + 1)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new ServiceUnavailableException();
            }
        }

        throw new ServiceUnavailableException();
    }

    private static async Task WriteRequestAsync(Stream stream, ClientRequest request, CancellationToken ct)
    {
        try
        {
            using var writer = new StreamWriter(stream, Wire.Utf8, bufferSize: 1024, leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, ProtocolJson.Options).AsMemory(), ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new ServiceConnectionException("无法向后端服务发送请求。", ex);
        }
    }

    private static class Wire
    {
        public static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }
}
