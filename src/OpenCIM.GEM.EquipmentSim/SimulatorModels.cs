using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCim.Gem.EquipmentSim;

public static class SimulatorJson
{
    public static string SerializeTimeline(TimelineEntry entry)
        => JsonSerializer.Serialize(entry, SimulatorJsonContext.Default.TimelineEntry);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(TimelineEntry))]
internal partial class SimulatorJsonContext : JsonSerializerContext;

public sealed record TimelineHeader(ushort DeviceId, byte Stream, byte Function, bool W, uint SystemBytes);

public sealed record TimelineEntry(
    long Seq,
    string Ts,
    string Kind,
    string? Event = null,
    string? Source = null,
    TimelineHeader? Header = null,
    JsonElement? Body = null,
    string? Model = null,
    string? From = null,
    string? To = null,
    string? Name = null,
    string? Message = null,
    string? Code = null,
    uint? SvId = null,
    string? ScenarioId = null,
    string? Value = null);

public sealed record TimelinePage(IReadOnlyList<TimelineEntry> Entries, int Total, long NextSeq);

public sealed record StationState(
    string Id,
    string Name,
    string Kind,
    bool Occupied,
    string? CarrierId,
    string? Barcode,
    IReadOnlyDictionary<string, string> Scenarios);

public sealed record ScenarioInputView(string Name, string Label, string Type, string? Default, IReadOnlyList<string>? Options);

public sealed record ScenarioView(string Id, string Label, string? Group, IReadOnlyList<ScenarioInputView> Inputs);

public sealed record DeviceState(
    string EqpNo,
    string TypeId,
    string Mdln,
    string Softrev,
    string HsmsState,
    string Communications,
    string Control,
    string Processing,
    IReadOnlyList<StationState> Stations);

public sealed record ScenarioRunResult(string ScenarioId, int StepsExecuted);

public sealed class SimulatorRuntimeOptions
{
    public string? LogPath { get; init; }

    public TimeProvider? Clock { get; init; }

    public OpenCim.Secs.Connector.IConnectorTransport? Transport { get; init; }
}

public sealed class TimelineSubscription : IDisposable
{
    private readonly Action<TimelineSubscription> _unsubscribe;
    private readonly System.Threading.Channels.Channel<TimelineEntry> _channel;
    private int _disposed;

    internal TimelineSubscription(Action<TimelineSubscription> unsubscribe)
    {
        _unsubscribe = unsubscribe;
        _channel = System.Threading.Channels.Channel.CreateUnbounded<TimelineEntry>(
            new System.Threading.Channels.UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    }

    public System.Threading.Channels.ChannelReader<TimelineEntry> Reader => _channel.Reader;

    internal void Publish(TimelineEntry entry) => _channel.Writer.TryWrite(entry);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _channel.Writer.TryComplete();
            _unsubscribe(this);
        }
    }
}
