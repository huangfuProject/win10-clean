using System.Text.Json;
using Win10Clean.Protocol;

namespace Win10Clean.Service.Ipc;

/// <summary>
/// 向一个连接写消息。写入失败说明客户端已经断开：
/// 这时取消 <see cref="Lifeline"/>，让正在进行的扫描或清理立刻停下来。
/// </summary>
internal sealed class PipeMessageSink(TextWriter writer, CancellationTokenSource lifeline)
{
    private readonly object _lock = new();

    public CancellationTokenSource Lifeline { get; } = lifeline;

    public bool IsCancelled => Lifeline.IsCancellationRequested;

    public void Write(ServerMessage message)
    {
        if (IsCancelled)
        {
            return;
        }

        var json = JsonSerializer.Serialize<ServerMessage>(message, ProtocolJson.Options);
        try
        {
            lock (_lock)
            {
                writer.WriteLine(json);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            Lifeline.Cancel();
        }
    }
}

/// <summary>限流的进度上报：不论扫描线程多快，最多每个间隔发一条消息。</summary>
internal sealed class ThrottledProgress<T>(TimeProvider timeProvider, TimeSpan interval, PipeMessageSink sink, Action<T> deliver)
    : IProgress<T>
{
    private readonly object _lock = new();
    private long _lastTimestamp;

    public void Report(T value)
    {
        lock (_lock)
        {
            if (sink.IsCancelled)
            {
                return;
            }

            var now = timeProvider.GetTimestamp();
            if (timeProvider.GetElapsedTime(_lastTimestamp, now) < interval)
            {
                return;
            }

            _lastTimestamp = now;
            try
            {
                deliver(value);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
            {
                // 写入失败时 sink 已经取消了操作令牌，这里不用再处理。
            }
        }
    }
}
