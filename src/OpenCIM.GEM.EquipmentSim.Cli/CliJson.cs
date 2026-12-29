using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using OpenCim.Gem.EquipmentSim;

namespace OpenCim.Gem.EquipmentSim.Cli;

internal static class CliJson
{
    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    public static readonly JsonSerializerOptions Default = Create(indented: false);

    public static readonly JsonSerializerOptions Indented = Create(indented: true);

    public static JsonSerializerOptions Create(bool indented) => new(JsonSerializerDefaults.Web)
    {
        Encoder = Encoder,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indented,
        TypeInfoResolver = CliJsonContext.Default,
    };

    public static string Serialize<T>(T value, bool indented = false)
    {
        var options = indented ? Indented : Default;
        var typeInfo = (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));
        return JsonSerializer.Serialize(value, typeInfo);
    }

    public static T? Deserialize<T>(string json)
    {
        var typeInfo = (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T));
        return JsonSerializer.Deserialize(json, typeInfo);
    }

    public static T? Deserialize<T>(JsonElement element)
    {
        var typeInfo = (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T));
        return element.Deserialize(typeInfo);
    }

    public static string SerializeSuccess(object? data, bool indented = false)
        => Envelope(true, data, null, indented);

    public static string SerializeError(ApiError error, bool indented = false)
        => Envelope(false, null, error, indented);

    private static string Envelope(bool ok, object? data, ApiError? error, bool indented)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = indented, Encoder = Encoder }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", ok);
            if (ok)
            {
                writer.WritePropertyName("data");
                WriteValue(writer, data);
            }
            else
            {
                writer.WritePropertyName("error");
                WriteValue(writer, error);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonElement element:
                element.WriteTo(writer);
                break;
            case DeviceStatusResponse status:
                JsonSerializer.Serialize(writer, status, CliJsonContext.Default.DeviceStatusResponse);
                break;
            case SvView sv:
                JsonSerializer.Serialize(writer, sv, CliJsonContext.Default.SvView);
                break;
            case SvListResponse svs:
                JsonSerializer.Serialize(writer, svs, CliJsonContext.Default.SvListResponse);
                break;
            case ScenarioRunResult scenario:
                JsonSerializer.Serialize(writer, scenario, CliJsonContext.Default.ScenarioRunResult);
                break;
            case TimelinePage timeline:
                JsonSerializer.Serialize(writer, timeline, CliJsonContext.Default.TimelinePage);
                break;
            case ShutdownResponse shutdown:
                JsonSerializer.Serialize(writer, shutdown, CliJsonContext.Default.ShutdownResponse);
                break;
            case ScenarioListResponse scenarios:
                JsonSerializer.Serialize(writer, scenarios, CliJsonContext.Default.ScenarioListResponse);
                break;
            case VersionInfo version:
                JsonSerializer.Serialize(writer, version, CliJsonContext.Default.VersionInfo);
                break;
            case UiInfo ui:
                JsonSerializer.Serialize(writer, ui, CliJsonContext.Default.UiInfo);
                break;
            case ValidateResult validation:
                JsonSerializer.Serialize(writer, validation, CliJsonContext.Default.ValidateResult);
                break;
            case ApiError error:
                JsonSerializer.Serialize(writer, error, CliJsonContext.Default.ApiError);
                break;
            default:
                throw new InvalidOperationException($"不支持序列化的响应类型：{value.GetType().FullName}");
        }
    }
}

internal sealed record SetSvRequest(JsonElement Value);

internal sealed record ScenarioRequest(Dictionary<string, string>? Inputs);

internal sealed record VersionInfo(string Name, string Version);

internal sealed record UiInfo(string Instance, string UiUrl);

internal sealed record ScenarioListResponse(IReadOnlyList<ScenarioView> Scenarios);

internal sealed record ValidateStateMachine(string CommMode, string InitialControl, string OnlineSubstate);

internal sealed record ValidateVariable(
    uint Id,
    string Name,
    string Type,
    JsonElement DefaultValue,
    SvRange? Range,
    bool Editable,
    string? Builtin,
    string? Group);

internal sealed record ValidateReport(uint Rptid, IReadOnlyList<uint> Variables);

internal sealed record ValidateEvent(string Key, uint Ceid, IReadOnlyList<ValidateReport> Reports);

internal sealed record ValidateScenario(
    string Id,
    string Label,
    string? Group,
    IReadOnlyList<ScenarioInputConfig> Inputs,
    int Steps);

internal sealed record ValidateResult(
    string ConfigPath,
    string TypePath,
    string EqpNo,
    string TypeId,
    string Mdln,
    string Softrev,
    ValidateStateMachine StateMachine,
    IReadOnlyList<ValidateVariable> Variables,
    IReadOnlyList<ValidateEvent> Events,
    IReadOnlyList<ValidateScenario> Scenarios,
    IReadOnlyList<StationConfig> Stations,
    IReadOnlyList<string> Messages);

internal sealed record ApiError(string Code, string Message, string? Path = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeviceStatusResponse))]
[JsonSerializable(typeof(SvView))]
[JsonSerializable(typeof(SvListResponse))]
[JsonSerializable(typeof(ScenarioRunResult))]
[JsonSerializable(typeof(TimelinePage))]
[JsonSerializable(typeof(TimelineEntry))]
[JsonSerializable(typeof(ShutdownResponse))]
[JsonSerializable(typeof(ScenarioListResponse))]
[JsonSerializable(typeof(VersionInfo))]
[JsonSerializable(typeof(UiInfo))]
[JsonSerializable(typeof(ValidateResult))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(HostMetadata))]
[JsonSerializable(typeof(StartupErrorFile))]
[JsonSerializable(typeof(SetSvRequest))]
[JsonSerializable(typeof(ScenarioRequest))]
[JsonSerializable(typeof(SvRange))]
[JsonSerializable(typeof(string))]
internal partial class CliJsonContext : JsonSerializerContext;

internal sealed class CliException : Exception
{
    public CliException(string code, string message, int exitCode, string? path = null)
        : base(message)
    {
        Code = code;
        ExitCode = exitCode;
        Path = path;
    }

    public string Code { get; }

    public int ExitCode { get; }

    public string? Path { get; }

    public ApiError ToApiError() => new(Code, Message, Path);

    public static int ExitCodeFor(string code) => code switch
    {
        "usage_error" or "config_invalid" or "config_not_found" or "sv_invalid" or "scenario_input_invalid" => 2,
        "sv_not_found" or "scenario_not_found" => 3,
        "not_started" or "daemon_unavailable" or "already_started" or "bind_failed"
            or "unauthorized" or "timeout" or "unsupported_platform" or "connect_failed"
            or "operator_not_allowed" or "invalid_action" or "sv_readonly" => 4,
        _ => 1,
    };

    public static CliException FromApi(ApiError error)
        => new(error.Code, error.Message, ExitCodeFor(error.Code), error.Path);

    public static CliException Usage(string message) => new("usage_error", message, 2);

    public static CliException FromException(Exception ex, string context) => ex switch
    {
        CliException cli => cli,
        SimulatorConfigException config => new CliException("config_invalid", config.Message, 2, config.Path),
        SimulatorOperationException operation => new CliException(operation.Code, operation.Message, ExitCodeFor(operation.Code)),
        FileNotFoundException => new CliException("config_not_found", $"{context}: {ex.Message}", 2),
        DirectoryNotFoundException => new CliException("config_not_found", $"{context}: {ex.Message}", 2),
        KeyNotFoundException => new CliException("not_found", ex.Message, 3),
        TimeoutException => new CliException("timeout", ex.Message, 4),
        OperationCanceledException => new CliException("timeout", $"{context}: 操作已取消或超时。", 4),
        _ => new CliException("internal_error", $"{context}: {ex.Message}", 1),
    };
}
