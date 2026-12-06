using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Win10Clean.Core.Errors;
using Win10Clean.Protocol;

namespace Win10Clean.Service.Ipc;

/// <summary>管道服务端：每个连接交给 RequestDispatcher 处理，一个连接同时只处理一个请求。</summary>
internal sealed class PipeServerService(
    IOptions<ServiceOptions> options,
    RequestDispatcher dispatcher,
    ILogger<PipeServerService> logger) : BackgroundService
{
    private const int MaxInstances = 16;
    private const int MaxRequestBytes = 16 * 1024;
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<long, Task> _connections = new();
    private long _nextId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var pipeName = options.Value.PipeName;
        var securityDescriptor = PipeSecurityFactory.CreateSddl();
        var firstInstanceCreated = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                // 每接受一个连接就立刻再建一个管道实例，下一个客户端不用等。
                pipe = NamedPipeCreator.Create(pipeName, MaxInstances, securityDescriptor, mustBeFirstInstance: !firstInstanceCreated);
                firstInstanceCreated = true;
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Failed to create a pipe instance; retrying in one second.");
                await DelayOneSecondAsync(stoppingToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                await DisposeQuietlyAsync(pipe).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to accept a client connection.");
                await DisposeQuietlyAsync(pipe).ConfigureAwait(false);
                continue;
            }

            var connectionId = Interlocked.Increment(ref _nextId);
            var task = HandleConnectionAsync(pipe, connectionId, stoppingToken);
            _connections[connectionId] = task;
            _ = task.ContinueWith(
                completed => _connections.TryRemove(connectionId, out _),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);

        // 优雅停机：给正在进行的清理最多 10 秒收尾，让它把隔离区清单写完。
        var pending = _connections.Values.ToList();
        if (pending.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            logger.LogWarning("Some client connections did not finish before the shutdown timeout.");
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, long connectionId, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(ConnectionTimeout);
        var ct = timeout.Token;

        try
        {
            // 在读任何数据之前先确认对方是谁。
            if (!ClientIdentityResolver.TryGetClientProcessId(pipe.SafePipeHandle, out var clientPid))
            {
                logger.LogWarning("Connection {ConnectionId}: cannot determine the client process; closing.", connectionId);
                return;
            }

            using var connectionScope = logger.BeginScope(new Dictionary<string, object?>
            {
                ["ConnectionId"] = connectionId,
                ["ClientPid"] = clientPid,
            });

            var client = ClientIdentityResolver.Resolve(clientPid);
            if (client is null)
            {
                logger.LogWarning("Connection rejected: client process cannot be identified.");
                WriteDirectly(pipe, new ErrorMessage
                {
                    Code = ErrorCodes.Unauthorized,
                    Message = "无法确认调用方的身份，连接已拒绝。",
                });
                return;
            }

            logger.LogInformation(
                "Client connected: {ClientSid}, elevated: {ClientElevated}.",
                client.UserSid.Value,
                client.IsElevatedAdministrator);

            var reader = new LineReader(pipe, MaxRequestBytes);
            using var writer = new StreamWriter(pipe, Wire.Utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null || line.Length == 0)
                {
                    break;
                }

                ClientRequest? request = null;
                try
                {
                    request = JsonSerializer.Deserialize<ClientRequest>(line, ProtocolJson.Options);
                }
                catch (JsonException)
                {
                    // 下面统一按无效请求处理。
                }

                using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var sink = new PipeMessageSink(writer, operation);
                if (request is null || request.RequestId.Length == 0 || request.Action.Length == 0)
                {
                    sink.Write(new ErrorMessage
                    {
                        Code = ErrorCodes.InvalidRequest,
                        Message = "请求的格式不正确。",
                    });
                    continue;
                }

                using var requestScope = logger.BeginScope(new Dictionary<string, object?> { ["RequestId"] = request.RequestId });
                try
                {
                    await dispatcher.DispatchAsync(request, client, sink, operation.Token).ConfigureAwait(false);
                }
                catch (CleanException ex)
                {
                    logger.LogWarning("Request rejected: {Code}", ex.Code);
                    sink.Write(new ErrorMessage { RequestId = request.RequestId, Code = ex.Code, Message = ex.Message });
                }
                catch (OperationCanceledException)
                {
                    // 客户端断开，或者服务正在停止。
                    logger.LogInformation("Request cancelled (client disconnected or service shutting down).");
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    // 内部细节只进日志，不发给客户端。
                    logger.LogError(ex, "Request failed with an unexpected error.");
                    sink.Write(new ErrorMessage
                    {
                        RequestId = request.RequestId,
                        Code = ErrorCodes.InternalError,
                        Message = "后台服务处理请求时发生内部错误。",
                    });
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            // 客户端断开、超时或管道异常都属于正常的连接结束。
            logger.LogDebug("Connection {ConnectionId} closed: {Reason}", connectionId, ex.GetType().Name);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Connection {ConnectionId} failed.", connectionId);
        }
        finally
        {
            await DisposeQuietlyAsync(pipe).ConfigureAwait(false);
        }
    }

    private static void WriteDirectly(NamedPipeServerStream pipe, ServerMessage message)
    {
        try
        {
            var json = JsonSerializer.Serialize<ServerMessage>(message, ProtocolJson.Options);
            var bytes = Wire.Utf8.GetBytes(json + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            // 写不进去也没有别的办法通知对方。
        }
    }

    private static async Task DelayOneSecondAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正在停止，回到循环顶部自然退出。
        }
    }

    private static async Task DisposeQuietlyAsync(Stream stream)
    {
        try
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 对端已经不存在时释放句柄会抛出异常，可以忽略。
        }
    }

    private static class Wire
    {
        public static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }

    /// <summary>按字节读取一行，带长度上限，避免恶意客户端用超长的一行把内存耗尽。</summary>
    private sealed class LineReader(Stream stream, int maxLineBytes)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _length;
        private int _offset;

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var line = new List<byte>(256);
            while (true)
            {
                if (_offset == _length)
                {
                    _length = await stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    _offset = 0;
                    if (_length == 0)
                    {
                        // 对端关闭：有没有剩下的半行都当作结束。
                        return line.Count == 0 ? null : Decode(line);
                    }
                }

                var start = _offset;
                while (_offset < _length && _buffer[_offset] != (byte)'\n')
                {
                    _offset++;
                }

                line.AddRange(new ArraySegment<byte>(_buffer, start, _offset - start));

                if (_offset < _length)
                {
                    _offset++;
                    return Decode(line);
                }

                if (line.Count > maxLineBytes)
                {
                    throw new InvalidDataException("Request line exceeds the maximum allowed length.");
                }
            }
        }

        private static string Decode(List<byte> bytes) =>
            Wire.Utf8.GetString(CollectionsMarshal.AsSpan(bytes)).TrimEnd('\r');
    }
}
