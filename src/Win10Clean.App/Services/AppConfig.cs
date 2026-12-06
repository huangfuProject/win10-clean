using System.IO;
using System.Text.Json;

namespace Win10Clean.App.Services;

public sealed record AppConfig(string PipeName, TimeSpan ConnectTimeout)
{
    public const string PipeNameEnvironmentVariable = "WIN10CLEAN_PIPE";
    public const string DefaultPipeName = "Win10Clean.Service";

    /// <summary>环境变量优先，其次 appsettings.json，最后用默认值。</summary>
    public static AppConfig Load()
    {
        var pipeName = Environment.GetEnvironmentVariable(PipeNameEnvironmentVariable);
        var timeoutSeconds = 2;

        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (File.Exists(path))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("PipeName", out var pipe) && pipe.GetString() is { Length: > 0 } configured)
                {
                    pipeName ??= configured;
                }

                if (document.RootElement.TryGetProperty("ConnectTimeoutSeconds", out var timeout) && timeout.TryGetInt32(out var seconds))
                {
                    timeoutSeconds = seconds;
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // 配置文件坏了就用默认值，不影响启动。
            }
        }

        return new AppConfig(
            PipeName: string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName,
            ConnectTimeout: TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30)));
    }
}
