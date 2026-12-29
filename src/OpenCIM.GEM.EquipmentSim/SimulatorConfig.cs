using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCim.Gem.EquipmentSim;

/// <summary>设备配置校验失败；<see cref="Exception.Message"/> 带 JSON 路径。</summary>
public sealed class SimulatorConfigException : Exception
{
    public SimulatorConfigException(string path, string message)
        : base($"{path}: {message}")
    {
        Path = path;
    }

    public string Path { get; }
}

/// <summary>模拟器运行时操作错误（未知 SV/只读/状态不允许/场景失败等）。</summary>
public sealed class SimulatorOperationException : Exception
{
    public SimulatorOperationException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}

public enum SimCommMode
{
    HostInitiated,
    EquipmentInitiated,
}

public enum SimInitialControlState
{
    EquipmentOffline,
    HostOffline,
    OnlineLocal,
    OnlineRemote,
}

public enum SimOnlineSubstate
{
    Local,
    Remote,
}

public enum CommunicationsState
{
    Disabled,
    Enabled,
    NotCommunicating,
    WaitCra,
    WaitDelay,
    WaitCrFromHost,
    Communicating,
}

public enum ControlState
{
    EquipmentOffline,
    AttemptOnline,
    HostOffline,
    OnlineLocal,
    OnlineRemote,
}

public enum SvType
{
    Ascii,
    Binary,
    Boolean,
    UInt1,
    UInt2,
    UInt4,
    Int1,
    Int2,
    Int4,
    Float4,
    Float8,
}

public sealed record SvRange(double? Min, double? Max, int? MinLength, int? MaxLength)
{
    [JsonIgnore]
    public bool IsEmpty => Min is null && Max is null && MinLength is null && MaxLength is null;
}

public sealed record SvDefinition(
    uint Id,
    string Name,
    SvType Type,
    SvValue DefaultValue,
    SvRange? Range,
    bool Editable,
    string? Builtin,
    string? Group)
{
    public void ValidateValue(SvValue value, string path)
    {
        if (value.Type != Type)
        {
            throw new SimulatorConfigException(path, $"SV {Id} 类型为 {SvTypeText.Name(Type)}，值类型不匹配。");
        }

        if (Range is null)
        {
            return;
        }

        if (Range.Min is not null || Range.Max is not null)
        {
            var number = value.ToDouble();
            if (Range.Min is { } min && number < min)
            {
                throw new SimulatorConfigException(path, $"SV {Id} 值 {number} 小于最小值 {min}。");
            }

            if (Range.Max is { } max && number > max)
            {
                throw new SimulatorConfigException(path, $"SV {Id} 值 {number} 大于最大值 {max}。");
            }
        }

        if (Range.MinLength is not null || Range.MaxLength is not null)
        {
            var length = value.Length();
            if (Range.MinLength is { } minLength && length < minLength)
            {
                throw new SimulatorConfigException(path, $"SV {Id} 长度 {length} 小于最小长度 {minLength}。");
            }

            if (Range.MaxLength is { } maxLength && length > maxLength)
            {
                throw new SimulatorConfigException(path, $"SV {Id} 长度 {length} 大于最大长度 {maxLength}。");
            }
        }
    }
}

public sealed record StateMachineConfig(
    SimCommMode CommMode,
    SimInitialControlState InitialControl,
    SimOnlineSubstate OnlineSubstate,
    SimInitialControlState AttemptOnlineFailure);

public sealed record IdentityConfig(string Mdln, string Softrev);

public sealed record ReportConfig(uint RptId, IReadOnlyList<uint> Variables);

public sealed record EventConfig(string Key, uint Ceid, IReadOnlyList<ReportConfig> Reports);

public sealed record ScenarioInputConfig(
    string Name,
    string Label,
    string Kind,
    string? DefaultValue,
    IReadOnlyList<string>? Options)
{
    public string ResolveValue(string? supplied)
    {
        var value = supplied ?? DefaultValue ?? string.Empty;
        if (Kind == "select" && Options is not null && !Options.Contains(value, StringComparer.Ordinal))
        {
            throw new SimulatorOperationException("scenario_input_invalid", $"输入 {Name} 的值 '{value}' 不在可选列表中。");
        }

        return value;
    }
}

public sealed record ScenarioStepConfig(
    string Action,
    uint? SvId = null,
    JsonElement? Value = null,
    string? Event = null,
    string? Message = null,
    string? Text = null);

public sealed record ScenarioConfig(
    string Id,
    string Label,
    string? Group,
    IReadOnlyList<ScenarioInputConfig> Inputs,
    IReadOnlyList<ScenarioStepConfig> Steps);

public sealed record MessageTemplateConfig(
    string Id,
    byte Stream,
    byte Function,
    bool W,
    JsonElement? Body);

public sealed record StationConfig(
    string Id,
    string Name,
    string Kind,
    uint OccupiedSv,
    uint? CarrierIdSv,
    uint? BarcodeSv,
    IReadOnlyDictionary<string, string> Scenarios);

public sealed record SimDeviceType(
    string Id,
    string? Extends,
    IdentityConfig Identity,
    StateMachineConfig StateMachine,
    IReadOnlyList<SvDefinition> Variables,
    IReadOnlyDictionary<string, EventConfig> Events,
    IReadOnlyDictionary<string, ScenarioConfig> Scenarios,
    IReadOnlyDictionary<string, MessageTemplateConfig> Messages,
    IReadOnlyDictionary<string, StationConfig> Stations);

public sealed record ConnectionConfig(
    string Role,
    string? ListenHost,
    int? ListenPort,
    string? RemoteHost,
    int? RemotePort,
    ushort DeviceId);

public sealed record SimDeviceInstance(
    string EqpNo,
    string TypeReference,
    ConnectionConfig Connection,
    IReadOnlyDictionary<uint, SvValue> Overrides);

public sealed record ResolvedSimulatorConfig(
    string InstancePath,
    string TypePath,
    SimDeviceType Type,
    SimDeviceInstance Instance);

public static class EnumText
{
    public static string ToDisplay(this CommunicationsState state) => state switch
    {
        CommunicationsState.Disabled => "DISABLED",
        CommunicationsState.Enabled => "ENABLED",
        CommunicationsState.NotCommunicating => "NOT COMMUNICATING",
        CommunicationsState.WaitCra => "WAIT CRA",
        CommunicationsState.WaitDelay => "WAIT DELAY",
        CommunicationsState.WaitCrFromHost => "WAIT CR FROM HOST",
        CommunicationsState.Communicating => "COMMUNICATING",
        _ => state.ToString(),
    };

    public static string ToDisplay(this ControlState state) => state switch
    {
        ControlState.EquipmentOffline => "EQUIPMENT OFF-LINE",
        ControlState.AttemptOnline => "ATTEMPT ON-LINE",
        ControlState.HostOffline => "HOST OFF-LINE",
        ControlState.OnlineLocal => "ON-LINE LOCAL",
        ControlState.OnlineRemote => "ON-LINE REMOTE",
        _ => state.ToString(),
    };
}

public static class SvTypeText
{
    public static string Name(SvType type) => type switch
    {
        SvType.Ascii => "ascii",
        SvType.Binary => "binary",
        SvType.Boolean => "bool",
        SvType.UInt1 => "uint1",
        SvType.UInt2 => "uint2",
        SvType.UInt4 => "uint4",
        SvType.Int1 => "int1",
        SvType.Int2 => "int2",
        SvType.Int4 => "int4",
        SvType.Float4 => "float4",
        SvType.Float8 => "float8",
        _ => type.ToString(),
    };

    public static SvType Parse(string text) => text switch
    {
        "ascii" => SvType.Ascii,
        "binary" => SvType.Binary,
        "bool" => SvType.Boolean,
        "uint1" => SvType.UInt1,
        "uint2" => SvType.UInt2,
        "uint4" => SvType.UInt4,
        "int1" => SvType.Int1,
        "int2" => SvType.Int2,
        "int4" => SvType.Int4,
        "float4" => SvType.Float4,
        "float8" => SvType.Float8,
        _ => throw new ArgumentException($"未知 SV 类型 '{text}'。", nameof(text)),
    };

    public static bool IsNumeric(SvType type) => type is not (SvType.Ascii or SvType.Binary or SvType.Boolean);
}
