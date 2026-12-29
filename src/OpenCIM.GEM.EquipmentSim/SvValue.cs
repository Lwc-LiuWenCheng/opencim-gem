using System.Buffers;
using System.Text;
using System.Text.Json;
using OpenCim.Secs.Contracts;

namespace OpenCim.Gem.EquipmentSim;

/// <summary>SV 运行时值；类型在创建时固定。</summary>
public sealed record SvValue(SvType Type, object Value)
{
    public static SvValue Parse(SvType type, JsonElement element, string path)
    {
        try
        {
            return type switch
            {
                SvType.Ascii => new SvValue(type, RequireString(element, path)),
                SvType.Binary => new SvValue(type, RequireBytes(element, path)),
                SvType.Boolean => new SvValue(type, RequireBoolean(element, path)),
                SvType.UInt1 => new SvValue(type, checked((byte)RequireInteger(element, path, 0, byte.MaxValue))),
                SvType.UInt2 => new SvValue(type, checked((ushort)RequireInteger(element, path, 0, ushort.MaxValue))),
                SvType.UInt4 => new SvValue(type, checked((uint)RequireInteger(element, path, 0, uint.MaxValue))),
                SvType.Int1 => new SvValue(type, checked((sbyte)RequireInteger(element, path, sbyte.MinValue, sbyte.MaxValue))),
                SvType.Int2 => new SvValue(type, checked((short)RequireInteger(element, path, short.MinValue, short.MaxValue))),
                SvType.Int4 => new SvValue(type, checked((int)RequireInteger(element, path, int.MinValue, int.MaxValue))),
                SvType.Float4 => new SvValue(type, checked((float)RequireDouble(element, path))),
                SvType.Float8 => new SvValue(type, RequireDouble(element, path)),
                _ => throw new SimulatorConfigException(path, $"不支持的 SV 类型 {type}。"),
            };
        }
        catch (OverflowException)
        {
            throw new SimulatorConfigException(path, $"值超出 {SvTypeText.Name(type)} 范围。");
        }
        catch (FormatException)
        {
            throw new SimulatorConfigException(path, $"值不符合 {SvTypeText.Name(type)}。");
        }
    }

    public JsonElement ToJsonElement()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteJson(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    public string ToDisplayString()
    {
        if (Type == SvType.Ascii)
        {
            return (string)Value;
        }

        return ToJsonElement().GetRawText();
    }

    public double ToDouble() => Type switch
    {
        SvType.UInt1 or SvType.UInt2 or SvType.UInt4 or SvType.Int1 or SvType.Int2 or SvType.Int4 => Convert.ToDouble(Value, System.Globalization.CultureInfo.InvariantCulture),
        SvType.Float4 or SvType.Float8 => Convert.ToDouble(Value, System.Globalization.CultureInfo.InvariantCulture),
        SvType.Boolean => (bool)Value ? 1 : 0,
        SvType.Binary => ((byte[])Value).Length,
        SvType.Ascii => ((string)Value).Length,
        _ => 0,
    };

    public int Length() => Type switch
    {
        SvType.Ascii => Encoding.UTF8.GetByteCount((string)Value),
        SvType.Binary => ((byte[])Value).Length,
        _ => 0,
    };

    public SecsItem ToSecsItem()
    {
        var format = Type switch
        {
            SvType.Ascii => SecsItemFormat.A,
            SvType.Binary => SecsItemFormat.B,
            SvType.Boolean => SecsItemFormat.Boolean,
            SvType.UInt1 => SecsItemFormat.U1,
            SvType.UInt2 => SecsItemFormat.U2,
            SvType.UInt4 => SecsItemFormat.U4,
            SvType.Int1 => SecsItemFormat.I1,
            SvType.Int2 => SecsItemFormat.I2,
            SvType.Int4 => SecsItemFormat.I4,
            SvType.Float4 => SecsItemFormat.F4,
            SvType.Float8 => SecsItemFormat.F8,
            _ => throw new InvalidOperationException($"不支持的 SV 类型 {Type}。"),
        };
        return new SecsItem(format, Value);
    }

    private void WriteJson(Utf8JsonWriter writer)
    {
        switch (Type)
        {
            case SvType.Binary:
                writer.WriteStartArray();
                foreach (var value in (byte[])Value)
                {
                    writer.WriteNumberValue(value);
                }

                writer.WriteEndArray();
                return;
            case SvType.Ascii:
                writer.WriteStringValue((string)Value);
                return;
            case SvType.Boolean:
                writer.WriteBooleanValue((bool)Value);
                return;
            case SvType.UInt1:
                writer.WriteNumberValue((byte)Value);
                return;
            case SvType.UInt2:
                writer.WriteNumberValue((ushort)Value);
                return;
            case SvType.UInt4:
                writer.WriteNumberValue((uint)Value);
                return;
            case SvType.Int1:
                writer.WriteNumberValue((sbyte)Value);
                return;
            case SvType.Int2:
                writer.WriteNumberValue((short)Value);
                return;
            case SvType.Int4:
                writer.WriteNumberValue((int)Value);
                return;
            case SvType.Float4:
                writer.WriteNumberValue((float)Value);
                return;
            case SvType.Float8:
                writer.WriteNumberValue((double)Value);
                return;
            default:
                throw new InvalidOperationException($"不支持的 SV 类型 {Type}。");
        }
    }

    private static string RequireString(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new SimulatorConfigException(path, "ascii 值必须是字符串。");
        }

        return element.GetString()!;
    }

    private static byte[] RequireBytes(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "binary 值必须是字节数组。");
        }

        var bytes = new List<byte>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var value) || value is < 0 or > 255)
            {
                throw new SimulatorConfigException($"{path}[{index}]", "二进制字节必须在 0–255。");
            }

            bytes.Add((byte)value);
            index++;
        }

        return [.. bytes];
    }

    private static bool RequireBoolean(JsonElement element, string path)
    {
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new SimulatorConfigException(path, "bool 值必须是 true/false。");
        }

        return element.GetBoolean();
    }

    private static long RequireInteger(JsonElement element, string path, long min, long max)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var value))
        {
            throw new SimulatorConfigException(path, "值必须是整数。");
        }

        if (value < min || value > max)
        {
            throw new SimulatorConfigException(path, $"值必须在 {min}–{max}。");
        }

        return value;
    }

    private static double RequireDouble(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new SimulatorConfigException(path, "值必须是有限数字。");
        }

        return value;
    }
}
