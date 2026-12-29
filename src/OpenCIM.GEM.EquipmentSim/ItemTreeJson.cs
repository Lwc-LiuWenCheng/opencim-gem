using System.Buffers;
using System.Text;
using System.Text.Json;
using OpenCim.Secs.Contracts;

namespace OpenCim.Gem.EquipmentSim;

/// <summary>
/// 单键 item 树 ↔ SecsItem（与 SECS 模拟器配置/日志保持同一表达习惯）：
/// {"list":[...]} / {"ascii":"..."} / {"uint4":1} / {"binary":[0,1]} / {"bool":true} ...
/// 模板中的字符串允许 ${input.x} / ${sv.3001} 占位符，运行时替换后再解析。
/// </summary>
public static class ItemTreeJson
{
    public static SecsItem ParseTemplate(JsonElement element, string path)
        => ParseCore(element, path, allowPlaceholder: true, out _);

    public static SecsItem Parse(JsonElement element, string path)
        => ParseCore(element, path, allowPlaceholder: false, out _);

    public static bool ContainsPlaceholder(string text) => text.Contains("${", StringComparison.Ordinal);

    public static JsonElement Substitute(JsonElement element, Func<string, string> replace)
        => SubstituteCore(element, replace, "");

    public static JsonElement ToJsonElement(SecsItem item)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteItem(writer, item);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement SubstituteCore(JsonElement element, Func<string, string> replace, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                var text = replace(element.GetString()!);
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStringValue(text);
                }

                using var document = JsonDocument.Parse(buffer.WrittenMemory);
                return document.RootElement.Clone();
            }
            case JsonValueKind.Object:
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    var index = 0;
                    foreach (var property in element.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        SubstituteCore(property.Value, replace, $"{path}.{property.Name}").WriteTo(writer);
                        index++;
                    }

                    writer.WriteEndObject();
                }

                using var result = JsonDocument.Parse(buffer.WrittenMemory);
                return result.RootElement.Clone();
            }
            case JsonValueKind.Array:
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartArray();
                    foreach (var child in element.EnumerateArray())
                    {
                        SubstituteCore(child, replace, path).WriteTo(writer);
                    }

                    writer.WriteEndArray();
                }

                using var result = JsonDocument.Parse(buffer.WrittenMemory);
                return result.RootElement.Clone();
            }
            default:
                return element.Clone();
        }
    }

    private static SecsItem ParseCore(JsonElement element, string path, bool allowPlaceholder, out bool sawPlaceholder)
    {
        sawPlaceholder = false;
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new SimulatorConfigException(path, "item 必须是单键对象，例如 {\"ascii\":\"ABC\"}。");
        }

        var properties = element.EnumerateObject().ToList();
        if (properties.Count != 1)
        {
            throw new SimulatorConfigException(path, "item 对象必须且只能有一个键。");
        }

        var name = properties[0].Name;
        var value = properties[0].Value;
        return name switch
        {
            "list" => ParseList(value, $"{path}.list", allowPlaceholder),
            "ascii" => new SecsItem(SecsItemFormat.A, ParseStringValue(value, $"{path}.ascii", allowPlaceholder, ref sawPlaceholder)),
            "jis8" => new SecsItem(SecsItemFormat.J, ParseStringValue(value, $"{path}.jis8", allowPlaceholder, ref sawPlaceholder)),
            "binary" => new SecsItem(SecsItemFormat.B, ParseBytes(value, $"{path}.binary", allowPlaceholder, ref sawPlaceholder)),
            "bool" => ParseBooleanItem(value, $"{path}.bool", allowPlaceholder, ref sawPlaceholder),
            "int1" => ParseSignedItem<sbyte>(value, $"{path}.int1", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.I1, checked((sbyte)v))),
            "int2" => ParseSignedItem<short>(value, $"{path}.int2", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.I2, checked((short)v))),
            "int4" => ParseSignedItem<int>(value, $"{path}.int4", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.I4, checked((int)v))),
            "int8" => ParseSignedItem<long>(value, $"{path}.int8", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.I8, v)),
            "uint1" => ParseSignedItem<byte>(value, $"{path}.uint1", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.U1, v)),
            "uint2" => ParseSignedItem<ushort>(value, $"{path}.uint2", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.U2, v)),
            "uint4" => ParseSignedItem<uint>(value, $"{path}.uint4", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.U4, v)),
            "uint8" => ParseSignedItem<ulong>(value, $"{path}.uint8", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.U8, v)),
            "float4" => ParseFloatItem<float>(value, $"{path}.float4", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.F4, v)),
            "float8" => ParseFloatItem<double>(value, $"{path}.float8", allowPlaceholder, ref sawPlaceholder, v => new SecsItem(SecsItemFormat.F8, v)),
            "ch2" => ParseCh2(value, $"{path}.ch2", allowPlaceholder, ref sawPlaceholder),
            "unknown" => ParseUnknown(value, $"{path}.unknown"),
            _ => throw new SimulatorConfigException($"{path}.{name}", $"未知 item 类型 '{name}'。"),
        };
    }

    private static SecsItem ParseList(JsonElement value, string path, bool allowPlaceholder)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "list 值必须是数组。");
        }

        var children = new List<SecsItem>();
        var index = 0;
        foreach (var child in value.EnumerateArray())
        {
            children.Add(ParseCore(child, $"{path}[{index}]", allowPlaceholder, out _));
            index++;
        }

        var list = SecsItem.List();
        foreach (var child in children)
        {
            list.Children.Add(child);
        }

        return list;
    }

    private static string ParseStringValue(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new SimulatorConfigException(path, "ascii/jis8 值必须是字符串。");
        }

        var text = value.GetString()!;
        if (ContainsPlaceholder(text))
        {
            if (!allowPlaceholder)
            {
                throw new SimulatorConfigException(path, "此处不允许占位符。");
            }

            sawPlaceholder = true;
        }

        return text;
    }

    private static byte[] ParseBytes(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (ContainsPlaceholder(text) && allowPlaceholder)
            {
                sawPlaceholder = true;
                return [];
            }

            throw new SimulatorConfigException(path, "binary 值必须是字节数组。");
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "binary 值必须是字节数组。");
        }

        var bytes = new List<byte>();
        var index = 0;
        foreach (var child in value.EnumerateArray())
        {
            if (child.ValueKind != JsonValueKind.Number || !child.TryGetInt32(out var number) || number is < 0 or > 255)
            {
                throw new SimulatorConfigException($"{path}[{index}]", "字节必须在 0–255。");
            }

            bytes.Add((byte)number);
            index++;
        }

        return [.. bytes];
    }

    private static SecsItem ParseBooleanItem(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder)
    {
        if (value.ValueKind == JsonValueKind.String && allowPlaceholder && ContainsPlaceholder(value.GetString()!))
        {
            sawPlaceholder = true;
            return new SecsItem(SecsItemFormat.Boolean, false);
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return new SecsItem(SecsItemFormat.Boolean, value.GetBoolean());
        }

        throw new SimulatorConfigException(path, "bool 值必须是 true/false。");
    }

    private static T ParseNumber<T>(JsonElement value, string path)
        where T : struct, System.Numerics.INumber<T>
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (T.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            throw new SimulatorConfigException(path, $"值 '{text}' 不是合法数字。");
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (typeof(T) == typeof(ulong) && value.TryGetUInt64(out var u64))
            {
                return (T)(object)u64;
            }

            if (typeof(T) == typeof(uint) && value.TryGetUInt32(out var u32))
            {
                return (T)(object)u32;
            }

            if (typeof(T) == typeof(ushort) && value.TryGetUInt16(out var u16))
            {
                return (T)(object)u16;
            }

            if (typeof(T) == typeof(byte) && value.TryGetByte(out var u8))
            {
                return (T)(object)u8;
            }

            if (typeof(T) == typeof(long) && value.TryGetInt64(out var i64))
            {
                return (T)(object)i64;
            }

            if (typeof(T) == typeof(int) && value.TryGetInt32(out var i32))
            {
                return (T)(object)i32;
            }

            if (typeof(T) == typeof(short) && value.TryGetInt16(out var i16))
            {
                return (T)(object)i16;
            }

            if (typeof(T) == typeof(sbyte) && value.TryGetSByte(out var i8))
            {
                return (T)(object)i8;
            }
        }

        throw new SimulatorConfigException(path, $"值不是合法 {typeof(T).Name}。");
    }

    private static SecsItem ParseSignedItem<T>(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder, Func<T, SecsItem> create)
        where T : struct, System.Numerics.INumber<T>
    {
        if (value.ValueKind == JsonValueKind.String && allowPlaceholder && ContainsPlaceholder(value.GetString()!))
        {
            sawPlaceholder = true;
            return create(default);
        }

        return create(ParseNumber<T>(value, path));
    }

    private static SecsItem ParseFloatItem<T>(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder, Func<T, SecsItem> create)
        where T : struct, System.Numerics.IFloatingPointIeee754<T>
    {
        if (value.ValueKind == JsonValueKind.String && allowPlaceholder && ContainsPlaceholder(value.GetString()!))
        {
            sawPlaceholder = true;
            return create(T.Zero);
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            if (T.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            {
                return create(parsed);
            }

            throw new SimulatorConfigException(path, "值不是合法浮点数。");
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number))
        {
            throw new SimulatorConfigException(path, "值必须是数字。");
        }

        return create((T)Convert.ChangeType(number, typeof(T), System.Globalization.CultureInfo.InvariantCulture));
    }

    private static SecsItem ParseCh2(JsonElement value, string path, bool allowPlaceholder, ref bool sawPlaceholder)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new SimulatorConfigException(path, "ch2 值必须是对象。");
        }

        var properties = value.EnumerateObject().ToList();
        foreach (var property in properties)
        {
            if (property.Name is not ("encoding" or "text" or "bytes"))
            {
                throw new SimulatorConfigException($"{path}.{property.Name}", "ch2 只允许 encoding/text/bytes。");
            }
        }

        var encoding = properties.FirstOrDefault(p => p.Name == "encoding").Value;
        if (encoding.ValueKind != JsonValueKind.Number || !encoding.TryGetUInt16(out var code))
        {
            throw new SimulatorConfigException($"{path}.encoding", "ch2.encoding 必须是数字。");
        }

        var hasText = properties.Any(p => p.Name == "text");
        var hasBytes = properties.Any(p => p.Name == "bytes");
        if (hasText == hasBytes)
        {
            throw new SimulatorConfigException(path, "ch2 必须且只能有 text 或 bytes。");
        }

        var item = hasText
            ? new SecsItem(SecsItemFormat.Ch2, ParseStringValue(properties.First(p => p.Name == "text").Value, $"{path}.text", allowPlaceholder, ref sawPlaceholder))
            : new SecsItem(SecsItemFormat.Ch2, ParseBytes(properties.First(p => p.Name == "bytes").Value, $"{path}.bytes", allowPlaceholder, ref sawPlaceholder));
        item.EncodingCode = code;
        return item;
    }

    private static SecsItem ParseUnknown(JsonElement value, string path)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new SimulatorConfigException(path, "unknown 值必须是对象。");
        }

        ushort? octal = null;
        byte[]? bytes = null;
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case "octal":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetUInt16(out var number))
                    {
                        throw new SimulatorConfigException($"{path}.octal", "octal 必须是数字。");
                    }

                    octal = number;
                    break;
                case "bytes":
                {
                    var dummy = false;
                    bytes = ParseBytes(property.Value, $"{path}.bytes", allowPlaceholder: false, ref dummy);
                    break;
                }
                default:
                    throw new SimulatorConfigException($"{path}.{property.Name}", "unknown 只允许 octal/bytes。");
            }
        }

        if (octal is null || bytes is null)
        {
            throw new SimulatorConfigException(path, "unknown 需要 octal 和 bytes。");
        }

        return SecsItem.Unknown(octal.Value, bytes);
    }

    private static void WriteItem(Utf8JsonWriter writer, SecsItem item)
    {
        if (item.IsList)
        {
            writer.WriteStartObject();
            writer.WritePropertyName("list");
            writer.WriteStartArray();
            foreach (var child in item.Children)
            {
                WriteItem(writer, child);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
            return;
        }

        switch (item.Format)
        {
            case SecsItemFormat.A:
                writer.WriteStartObject();
                writer.WriteString("ascii", item.Value as string ?? string.Empty);
                writer.WriteEndObject();
                return;
            case SecsItemFormat.J:
                writer.WriteStartObject();
                writer.WriteString("jis8", item.Value as string ?? string.Empty);
                writer.WriteEndObject();
                return;
            case SecsItemFormat.B:
                writer.WriteStartObject();
                writer.WritePropertyName("binary");
                writer.WriteStartArray();
                foreach (var b in (byte[])item.Value!)
                {
                    writer.WriteNumberValue(b);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                return;
            case SecsItemFormat.Boolean:
                writer.WriteStartObject();
                writer.WriteBoolean("bool", (bool)item.Value!);
                writer.WriteEndObject();
                return;
            case SecsItemFormat.I1:
                WriteNumber(writer, "int1", (sbyte)item.Value!);
                return;
            case SecsItemFormat.I2:
                WriteNumber(writer, "int2", (short)item.Value!);
                return;
            case SecsItemFormat.I4:
                WriteNumber(writer, "int4", (int)item.Value!);
                return;
            case SecsItemFormat.U1:
                WriteNumber(writer, "uint1", (byte)item.Value!);
                return;
            case SecsItemFormat.U2:
                WriteNumber(writer, "uint2", (ushort)item.Value!);
                return;
            case SecsItemFormat.U4:
                WriteNumber(writer, "uint4", (uint)item.Value!);
                return;
            case SecsItemFormat.F4:
                WriteNumber(writer, "float4", (float)item.Value!);
                return;
            case SecsItemFormat.F8:
                WriteNumber(writer, "float8", (double)item.Value!);
                return;
            case SecsItemFormat.Ch2:
                writer.WriteStartObject();
                writer.WritePropertyName("ch2");
                writer.WriteStartObject();
                writer.WriteNumber("encoding", item.EncodingCode ?? 0);
                if (item.Value is string text)
                {
                    writer.WriteString("text", text);
                }
                else
                {
                    writer.WritePropertyName("bytes");
                    writer.WriteStartArray();
                    foreach (var b in (byte[])item.Value!)
                    {
                        writer.WriteNumberValue(b);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
                return;
            default:
                writer.WriteStartObject();
                writer.WritePropertyName("unknown");
                writer.WriteStartObject();
                writer.WriteNumber("octal", item.FormatOctal);
                writer.WritePropertyName("bytes");
                writer.WriteStartArray();
                foreach (var b in (byte[])item.Value!)
                {
                    writer.WriteNumberValue(b);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndObject();
                return;
        }
    }

    private static void WriteNumber<T>(Utf8JsonWriter writer, string key, T value)
        where T : System.Numerics.INumber<T>
    {
        writer.WriteStartObject();
        writer.WritePropertyName(key);
        if (typeof(T) == typeof(float))
        {
            writer.WriteNumberValue((float)(object)value);
        }
        else if (typeof(T) == typeof(double))
        {
            writer.WriteNumberValue((double)(object)value);
        }
        else if (typeof(T) == typeof(uint))
        {
            writer.WriteNumberValue((uint)(object)value);
        }
        else if (typeof(T) == typeof(int))
        {
            writer.WriteNumberValue((int)(object)value);
        }
        else if (typeof(T) == typeof(ushort))
        {
            writer.WriteNumberValue((ushort)(object)value);
        }
        else if (typeof(T) == typeof(short))
        {
            writer.WriteNumberValue((short)(object)value);
        }
        else if (typeof(T) == typeof(byte))
        {
            writer.WriteNumberValue((byte)(object)value);
        }
        else if (typeof(T) == typeof(sbyte))
        {
            writer.WriteNumberValue((sbyte)(object)value);
        }
        else
        {
            writer.WriteNumberValue(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture));
        }

        writer.WriteEndObject();
    }
}
