using System.Text.Json;
using Win10Clean.Protocol;

namespace Win10Clean.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void Request_serializes_with_camel_case_and_omits_null_fields()
    {
        var request = new ClientRequest { RequestId = "r1", Action = RequestActions.Scan };
        var json = JsonSerializer.Serialize(request, ProtocolJson.Options);

        Assert.Contains("\"requestId\":\"r1\"", json, StringComparison.Ordinal);
        Assert.Contains("\"action\":\"scan\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("categoryIds", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Request_round_trips_category_ids()
    {
        var request = new ClientRequest { RequestId = "r2", Action = RequestActions.Clean, CategoryIds = ["userTemp", "systemTemp"] };
        var roundTrip = JsonSerializer.Deserialize<ClientRequest>(JsonSerializer.Serialize(request, ProtocolJson.Options), ProtocolJson.Options);

        Assert.NotNull(roundTrip);
        Assert.Equal("r2", roundTrip.RequestId);
        Assert.Equal(RequestActions.Clean, roundTrip.Action);
        Assert.Equal(["userTemp", "systemTemp"], roundTrip.CategoryIds!);
    }

    [Theory]
    [InlineData(typeof(PongMessage))]
    [InlineData(typeof(ProgressMessage))]
    [InlineData(typeof(ScanCompletedMessage))]
    [InlineData(typeof(CleanCompletedMessage))]
    [InlineData(typeof(QuarantineSummaryMessage))]
    [InlineData(typeof(ErrorMessage))]
    public void Every_message_type_round_trips_through_the_polymorphic_base(Type type)
    {
        var original = (ServerMessage)Activator.CreateInstance(type)!;
        original = original switch
        {
            PongMessage pong => pong with { RequestId = "p", ServiceVersion = "1.2.3", ElapsedMilliseconds = 7 },
            ProgressMessage progress => progress with { RequestId = "p", Stage = "scan", CategoryId = "userTemp", FilesScanned = 3, BytesScanned = 123 },
            ScanCompletedMessage scan => scan with
            {
                RequestId = "p",
                IsElevated = true,
                TotalBytes = 10,
                Categories = [new CategoryReport { CategoryId = "userTemp", Title = "临时文件", Scope = "user", Roots = [@"C:\Users\a\Temp"], Bytes = 10, Files = 1 }],
            },
            CleanCompletedMessage clean => clean with { RequestId = "p", CleanedFiles = 2, CleanedBytes = 20, SkippedLocked = 1, QuarantineBatchId = "batch-1" },
            QuarantineSummaryMessage summary => summary with { RequestId = "p", BatchCount = 1, EntryCount = 2, Bytes = 30, RetentionDays = 14 },
            ErrorMessage error => error with { RequestId = "p", Code = "invalid_request", Message = "请求的格式不正确。" },
            _ => original,
        };

        var json = JsonSerializer.Serialize<ServerMessage>(original, ProtocolJson.Options);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(type.Name, original.GetType().Name);
        Assert.True(document.RootElement.TryGetProperty("type", out var discriminator), json);
        var restored = JsonSerializer.Deserialize<ServerMessage>(json, ProtocolJson.Options);
        Assert.True(JsonElementEquivalency.Instance.Equals(original, restored), json + " != " + JsonSerializer.Serialize(restored, ProtocolJson.Options));

        // 进度消息之后还会有后续消息，其余消息都意味着一次请求结束。
        Assert.Equal(original is not ProgressMessage, restored!.IsTerminal());

        switch (original)
        {
            case ScanCompletedMessage:
                // 中文必须原样传输，不能被转义成 \uXXXX。
                Assert.Contains("临时文件", json, StringComparison.Ordinal);
                break;
            case ErrorMessage error:
                Assert.Contains(error.Message, json, StringComparison.Ordinal);
                break;
        }
    }

    /// <summary>逐字段比较两条消息，忽略数组与只读列表在类型上的差别。</summary>
    private sealed class JsonElementEquivalency : IEqualityComparer<ServerMessage?>
    {
        public static readonly JsonElementEquivalency Instance = new();

        public bool Equals(ServerMessage? x, ServerMessage? y) =>
            JsonSerializer.Serialize(x, ProtocolJson.Options) == JsonSerializer.Serialize(y, ProtocolJson.Options);

        public int GetHashCode(ServerMessage? obj) => 0;
    }

    [Fact]
    public void Malformed_lines_do_not_produce_a_request()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClientRequest>("not json", ProtocolJson.Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ClientRequest>("{\"action\":42}", ProtocolJson.Options));
    }

    [Fact]
    public void Action_names_are_stable_identifiers()
    {
        Assert.Equal("ping", RequestActions.Ping);
        Assert.Equal("scan", RequestActions.Scan);
        Assert.Equal("clean", RequestActions.Clean);
        Assert.Equal("quarantine", RequestActions.Quarantine);
    }
}
