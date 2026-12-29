using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCim.Gem.EquipmentSim;

namespace OpenCim.Gem.EquipmentSim.Cli;

/// <summary>最小 MCP stdio 适配层：单设备模拟器宿主 API 的 tools 映射。</summary>
internal static class McpStdioServer
{
    private const string DefaultProtocolVersion = "2024-11-05";
    private const int ParseErrorCode = -32700;
    private const int InvalidRequestCode = -32600;
    private const int MethodNotFoundCode = -32601;
    private const int InvalidParamsCode = -32602;
    private const int InternalErrorCode = -32603;
    private const int DefaultLogLimit = 200;
    private const int MaxLogLimit = 5000;

    private static readonly JsonSerializerOptions RpcJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly HashSet<string> KnownTools = new(StringComparer.Ordinal)
    {
        "sim_start",
        "sim_get_state",
        "sim_operator",
        "sim_list_svs",
        "sim_get_sv",
        "sim_set_sv",
        "sim_reset_sv",
        "sim_run_scenario",
        "sim_read_log",
        "sim_shutdown",
    };

    private const string ToolsJson = """
        {
          "tools": [
            {
              "name": "sim_start",
              "description": "启动本地设备模拟器宿主（后台 daemon）并返回设备状态。未运行时必须提供 configPath；已运行且 configPath 相同或未提供时返回当前状态，不同配置报 already_started。典型流程：sim_start → sim_operator(online) → sim_get_state 等 HSMS Selected 且 ON-LINE → sim_run_scenario / sim_set_sv → sim_read_log → sim_shutdown。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "configPath": { "type": "string", "description": "设备实例配置（eap-sim-device）路径；未运行时必填" },
                  "logPath": { "type": "string", "description": "可选 JSONL 日志文件路径" }
                },
                "additionalProperties": false
              }
            },
            {
              "name": "sim_get_state",
              "description": "获取设备状态：eqpNo、MDLN/SOFTREV、HSMS 状态（Selected/NotSelected/NotConnected）、Communications（E30）、CONTROL（E30）、Processing、LoadPort 工位状态和可用场景列表。",
              "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false }
            },
            {
              "name": "sim_operator",
              "description": "执行设备操作员动作：online（仅 EQUIPMENT OFF-LINE 时允许，进入 ATTEMPT ON-LINE 并发 S1F1）、offline（任意状态置 EQUIPMENT OFF-LINE）、local/remote（仅 ON-LINE 时切换，自动发控制状态事件）。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "action": { "type": "string", "enum": ["online", "offline", "local", "remote"] }
                },
                "required": ["action"],
                "additionalProperties": false
              }
            },
            {
              "name": "sim_list_svs",
              "description": "列出全部 SV 定义与当前值：id、name、type、value、defaultValue、range（可选）、editable、builtin、group。内置状态 SV（ControlState/CommunicationsState/ProcessingState）只读。",
              "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false }
            },
            {
              "name": "sim_get_sv",
              "description": "按 SVID 读取单个 SV 当前值。",
              "inputSchema": {
                "type": "object",
                "properties": { "id": { "description": "SVID（数字或数字字符串）" } },
                "required": ["id"],
                "additionalProperties": false
              }
            },
            {
              "name": "sim_set_sv",
              "description": "实时修改可编辑 SV 的值，立即生效并校验类型/可选范围。value 是 JSON 值（ascii 用字符串、bool 用 true/false、binary 用字节数组、数值用数字）。只读或非法值返回错误信封。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "id": { "description": "SVID（数字或数字字符串）" },
                  "value": { "description": "新的值（任意 JSON 值）" }
                },
                "required": ["id", "value"],
                "additionalProperties": false
              }
            },
            {
              "name": "sim_reset_sv",
              "description": "把可编辑 SV 重置为生效默认值（配置类型默认值或实例 overrides）。",
              "inputSchema": {
                "type": "object",
                "properties": { "id": { "description": "SVID（数字或数字字符串）" } },
                "required": ["id"],
                "additionalProperties": false
              }
            },
            {
              "name": "sim_run_scenario",
              "description": "执行配置中定义的预设场景（如 LoadPort 载具到达：先设置 SV，再按配置发 S6F11 条码/到达事件）。inputs 为场景声明的输入名到字符串值的映射；省略则用配置默认值。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "id": { "type": "string", "description": "场景 id" },
                  "inputs": {
                    "type": "object",
                    "additionalProperties": { "type": "string" },
                    "description": "可选场景输入，如 {\"carrierId\":\"FOUP-0002\"}"
                  }
                },
                "required": ["id"],
                "additionalProperties": false
              }
            },
            {
              "name": "sim_read_log",
              "description": "分页读取设备时间线（session/state/rx/tx/sv/scenario/error），可按 kind 过滤；limit 默认 200（1–5000），offset 默认 0。",
              "inputSchema": {
                "type": "object",
                "properties": {
                  "kind": { "type": "string", "description": "可选 kind 过滤：session/state/rx/tx/sv/scenario/error" },
                  "limit": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 200 },
                  "offset": { "type": "integer", "minimum": 0, "default": 0 }
                },
                "additionalProperties": false
              }
            },
            {
              "name": "sim_shutdown",
              "description": "停止本地设备模拟器宿主。警告：会关闭设备连接并停止 Web UI 可见的宿主；正在共用该宿主的人工操作会中断。",
              "inputSchema": { "type": "object", "properties": {}, "additionalProperties": false }
            }
          ]
        }
        """;

    public static async Task<int> RunAsync(
        string instance,
        Stream input,
        Stream output,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        using var writer = new StreamWriter(output, encoding, bufferSize: 1024, leaveOpen: true)
        {
            AutoFlush = false,
            NewLine = "\n",
        };

        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            canceled);
        try
        {
            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return 0;
                }

                string? line;
                var readTask = reader.ReadLineAsync(cancellationToken).AsTask();
                try
                {
                    if (await Task.WhenAny(readTask, canceled.Task).ConfigureAwait(false) != readTask)
                    {
                        Observe(readTask);
                        return 0;
                    }

                    line = await readTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
                catch (IOException ex)
                {
                    await stderr.WriteLineAsync($"eapsim mcp: 读取标准输入失败：{ex.Message}").ConfigureAwait(false);
                    return 1;
                }

                if (line is null)
                {
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var response = await HandleLineAsync(instance, line, cancellationToken).ConfigureAwait(false);
                if (response is null)
                {
                    continue;
                }

                await writer.WriteLineAsync(response.ToJsonString(RpcJson)).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
    }

    private static void Observe(Task task)
        => _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static async Task<JsonObject?> HandleLineAsync(string instance, string line, CancellationToken cancellationToken)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(line);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ErrorResponse(null, ParseErrorCode, "Parse error");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(null, InvalidRequestCode, "Invalid Request");
        }

        JsonElement? id = null;
        var hasId = root.TryGetProperty("id", out var idElement);
        if (hasId)
        {
            if (idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null))
            {
                return ErrorResponse(null, InvalidRequestCode, "Invalid Request");
            }

            id = idElement.Clone();
        }

        if (!root.TryGetProperty("jsonrpc", out var jsonrpcElement)
            || jsonrpcElement.ValueKind != JsonValueKind.String
            || jsonrpcElement.GetString() != "2.0"
            || !root.TryGetProperty("method", out var methodElement)
            || methodElement.ValueKind != JsonValueKind.String)
        {
            return ErrorResponse(id, InvalidRequestCode, "Invalid Request");
        }

        var method = methodElement.GetString()!;
        JsonElement? parameters = root.TryGetProperty("params", out var paramsElement)
            && paramsElement.ValueKind != JsonValueKind.Null
            ? paramsElement
            : null;

        if (!hasId)
        {
            return null;
        }

        switch (method)
        {
            case "initialize":
            {
                if (parameters is { } supplied && supplied.ValueKind != JsonValueKind.Object)
                {
                    return ErrorResponse(id, InvalidParamsCode, "Invalid params");
                }

                var protocolVersion = DefaultProtocolVersion;
                if (parameters is { } initParams
                    && initParams.TryGetProperty("protocolVersion", out var versionElement)
                    && versionElement.ValueKind == JsonValueKind.String)
                {
                    protocolVersion = versionElement.GetString() ?? DefaultProtocolVersion;
                }

                var result = new JsonObject
                {
                    ["protocolVersion"] = protocolVersion,
                    ["capabilities"] = new JsonObject
                    {
                        ["tools"] = new JsonObject { ["listChanged"] = false },
                    },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "eapsim",
                        ["version"] = "0.1.0",
                    },
                };
                return ResultResponse(id, result);
            }
            case "notifications/initialized":
                return ResultResponse(id, new JsonObject());
            case "ping":
                return ResultResponse(id, new JsonObject());
            case "tools/list":
                if (parameters is { } listParams && listParams.ValueKind != JsonValueKind.Object)
                {
                    return ErrorResponse(id, InvalidParamsCode, "Invalid params");
                }

                return ResultResponse(id, JsonNode.Parse(ToolsJson)!);
            case "tools/call":
                return await HandleToolsCallAsync(instance, id, parameters, cancellationToken).ConfigureAwait(false);
            default:
                return ErrorResponse(id, MethodNotFoundCode, $"Method not found: {method}");
        }
    }

    private static async Task<JsonObject> HandleToolsCallAsync(
        string instance,
        JsonElement? id,
        JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is not { } callParams || callParams.ValueKind != JsonValueKind.Object)
        {
            return ErrorResponse(id, InvalidParamsCode, "Invalid params: params 必须是对象。");
        }

        if (!callParams.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            return ErrorResponse(id, InvalidParamsCode, "Invalid params: 缺少工具名 name。");
        }

        var toolName = nameElement.GetString()!;
        if (!KnownTools.Contains(toolName))
        {
            return ErrorResponse(id, InvalidParamsCode, $"Invalid params: 未知工具 {toolName}。");
        }

        var arguments = default(JsonElement);
        if (callParams.TryGetProperty("arguments", out var argsElement))
        {
            if (argsElement.ValueKind == JsonValueKind.Object)
            {
                arguments = argsElement;
            }
            else if (argsElement.ValueKind != JsonValueKind.Null)
            {
                return ErrorResponse(id, InvalidParamsCode, "Invalid params: arguments 必须是对象。");
            }
        }

        try
        {
            var result = await CallToolAsync(instance, toolName, arguments, cancellationToken).ConfigureAwait(false);
            return ResultResponse(id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorResponse(id, InternalErrorCode, $"Internal error: {ex.Message}");
        }
    }

    private static async Task<JsonObject> CallToolAsync(
        string instance,
        string name,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var data = await InvokeToolAsync(instance, name, arguments, cancellationToken).ConfigureAwait(false);
            return TextResult(CliJson.SerializeSuccess(data), isError: false);
        }
        catch (CliException ex)
        {
            return TextResult(CliJson.SerializeError(ex.ToApiError()), isError: true);
        }
    }

    private static async Task<object?> InvokeToolAsync(
        string instance,
        string name,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        switch (name)
        {
            case "sim_start":
                return await StartAsync(instance, arguments, cancellationToken).ConfigureAwait(false);
            case "sim_get_state":
            {
                using var client = HostClient.Connect(instance);
                return await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }
            case "sim_operator":
            {
                var action = RequiredString(arguments, "action");
                using var client = HostClient.Connect(instance);
                return await client.OperatorAsync(action, cancellationToken).ConfigureAwait(false);
            }
            case "sim_list_svs":
            {
                using var client = HostClient.Connect(instance);
                return new SvListResponse(await client.ListSvsAsync(cancellationToken).ConfigureAwait(false));
            }
            case "sim_get_sv":
            {
                var id = RequiredSvId(arguments, "id");
                using var client = HostClient.Connect(instance);
                var list = await client.ListSvsAsync(cancellationToken).ConfigureAwait(false);
                return list.FirstOrDefault(sv => sv.Id == id)
                    ?? throw new CliException("sv_not_found", $"未找到 SVID {id}。", 3);
            }
            case "sim_set_sv":
            {
                var id = RequiredSvId(arguments, "id");
                if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("value", out var valueElement))
                {
                    throw CliException.Usage("缺少必需参数 value。");
                }

                using var client = HostClient.Connect(instance);
                return await client.SetSvAsync(id, valueElement.Clone(), cancellationToken).ConfigureAwait(false);
            }
            case "sim_reset_sv":
            {
                var id = RequiredSvId(arguments, "id");
                using var client = HostClient.Connect(instance);
                return await client.ResetSvAsync(id, cancellationToken).ConfigureAwait(false);
            }
            case "sim_run_scenario":
            {
                var scenarioId = RequiredString(arguments, "id");
                Dictionary<string, string?>? inputs = null;
                if (arguments.ValueKind == JsonValueKind.Object
                    && arguments.TryGetProperty("inputs", out var inputsElement)
                    && inputsElement.ValueKind != JsonValueKind.Null)
                {
                    if (inputsElement.ValueKind != JsonValueKind.Object)
                    {
                        throw CliException.Usage("inputs 必须是对象。");
                    }

                    inputs = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var property in inputsElement.EnumerateObject())
                    {
                        inputs[property.Name] = property.Value.ValueKind switch
                        {
                            JsonValueKind.String => property.Value.GetString(),
                            JsonValueKind.Null => null,
                            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                            _ => throw CliException.Usage($"输入 {property.Name} 必须是字符串。"),
                        };
                    }
                }

                using var client = HostClient.Connect(instance);
                return await client.RunScenarioAsync(scenarioId, inputs, cancellationToken).ConfigureAwait(false);
            }
            case "sim_read_log":
            {
                var limit = OptionalInt(arguments, "limit", 1, MaxLogLimit) ?? DefaultLogLimit;
                var offset = OptionalInt(arguments, "offset", 0, int.MaxValue) ?? 0;
                using var client = HostClient.Connect(instance);
                return await client.ReadLogsAsync(NullIfEmpty(OptionalString(arguments, "kind")), limit, offset, cancellationToken).ConfigureAwait(false);
            }
            case "sim_shutdown":
                return await DaemonLauncher.StopAsync(instance, cancellationToken).ConfigureAwait(false);
            default:
                throw CliException.Usage($"未知工具：{name}");
        }
    }

    private static async Task<DeviceStatusResponse> StartAsync(
        string instance,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        var configPath = NullIfEmpty(OptionalString(arguments, "configPath"));
        var logPath = NullIfEmpty(OptionalString(arguments, "logPath"));

        HostClient? probe = null;
        try
        {
            try
            {
                probe = HostClient.Connect(instance);
            }
            catch (CliException ex) when (ex.Code == "not_started")
            {
            }

            DeviceStatusResponse? status = null;
            if (probe is not null)
            {
                try
                {
                    status = await probe.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CliException ex) when (ex.Code is "daemon_unavailable" or "not_started")
                {
                    status = null;
                }
            }

            if (status is not null)
            {
                if (configPath is not null)
                {
                    var requested = NormalizePath(configPath);
                    if (!string.Equals(requested, probe!.Metadata.ConfigPath, PathComparison))
                    {
                        throw new CliException(
                            "already_started",
                            $"实例 '{instance}' 已用另一配置运行（当前配置：{probe.Metadata.ConfigPath}），不能切换为 {requested}。",
                            4);
                    }
                }

                return status;
            }

            if (configPath is null)
            {
                throw CliException.Usage("sim_start 需要 configPath（实例未运行时必填）。");
            }

            return await DaemonLauncher.StartAsync(instance, configPath, logPath, 0, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            probe?.Dispose();
        }
    }

    private static string? OptionalString(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => throw CliException.Usage($"参数 {name} 必须是字符串。"),
        };
    }

    private static string RequiredString(JsonElement arguments, string name)
    {
        var value = OptionalString(arguments, name);
        if (string.IsNullOrEmpty(value))
        {
            throw CliException.Usage($"缺少必需字符串参数 {name}。");
        }

        return value;
    }

    private static uint RequiredSvId(JsonElement arguments, string name)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty(name, out var value))
        {
            throw CliException.Usage($"缺少必需参数 {name}。");
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt32(out var numeric))
        {
            return numeric;
        }

        if (value.ValueKind == JsonValueKind.String
            && uint.TryParse(value.GetString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var text))
        {
            return text;
        }

        throw CliException.Usage($"参数 {name} 必须是非负整数 SVID。");
    }

    private static int? OptionalInt(JsonElement arguments, string name, int min, int max)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty(name, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw CliException.Usage($"参数 {name} 必须是整数。");
        }

        if (number < min || number > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return number;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw CliException.Usage($"configPath 无效：{ex.Message}");
        }
    }

    private static StringComparison PathComparison
        => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static JsonObject TextResult(string text, bool isError)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text,
            }),
        };
        if (isError)
        {
            result["isError"] = true;
        }

        return result;
    }

    private static JsonObject ResultResponse(JsonElement? id, JsonNode result)
    {
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ToIdNode(id),
        };
        response["result"] = result;
        return response;
    }

    private static JsonObject ErrorResponse(JsonElement? id, int code, string message)
        => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = ToIdNode(id),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

    private static JsonNode? ToIdNode(JsonElement? id)
    {
        if (id is not { } value || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return JsonNode.Parse(value.GetRawText());
    }
}
