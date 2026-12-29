using System.Globalization;
using System.Reflection;
using System.Text.Json;
using OpenCim.Gem.EquipmentSim;

namespace OpenCim.Gem.EquipmentSim.Cli;

internal sealed class ParsedArgs
{
    private static readonly HashSet<string> BooleanOptions = new(StringComparer.Ordinal) { "pretty", "help" };

    public required string Command { get; init; }

    public required IReadOnlyList<string> Positionals { get; init; }

    public required IReadOnlyDictionary<string, List<string>> Options { get; init; }

    public bool Pretty => Options.ContainsKey("pretty");

    public bool Help => Options.ContainsKey("help");

    public static ParsedArgs Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return new ParsedArgs { Command = "help", Positionals = [], Options = new Dictionary<string, List<string>>() };
        }

        var first = args[0];
        if (first is "-h" or "--help" or "help")
        {
            return new ParsedArgs { Command = "help", Positionals = [], Options = new Dictionary<string, List<string>>() };
        }

        if (first is "--version" or "version")
        {
            return new ParsedArgs { Command = "version", Positionals = [], Options = new Dictionary<string, List<string>>() };
        }

        if (first.StartsWith('-'))
        {
            throw CliException.Usage($"未知全局选项：{first}");
        }

        var positionals = new List<string>();
        var options = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            if (token == "-h")
            {
                Add(options, "help", "true");
                continue;
            }

            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var body = token[2..];
                if (body.Length == 0)
                {
                    throw CliException.Usage("无效选项 '--'。");
                }

                string name;
                string? value = null;
                var equals = body.IndexOf('=');
                if (equals >= 0)
                {
                    name = body[..equals];
                    value = body[(equals + 1)..];
                }
                else
                {
                    name = body;
                }

                if (BooleanOptions.Contains(name))
                {
                    if (value is not null and not "true" and not "false")
                    {
                        throw CliException.Usage($"选项 --{name} 不接受值 '{value}'。");
                    }

                    Add(options, name, value ?? "true");
                    continue;
                }

                if (value is null)
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw CliException.Usage($"选项 --{name} 需要一个值。");
                    }

                    value = args[++i];
                }

                Add(options, name, value);
                continue;
            }

            positionals.Add(token);
        }

        return new ParsedArgs { Command = first, Positionals = positionals, Options = options };
    }

    public string? Option(string name)
        => Options.TryGetValue(name, out var values) && values.Count > 0 ? values[^1] : null;

    public IReadOnlyList<string> AllOptions(string name)
        => Options.TryGetValue(name, out var values) ? values : [];

    public string RequireOption(string name)
        => Option(name) ?? throw CliException.Usage($"缺少必需选项 --{name}。");

    public void EnsureOptions(params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal) { "instance", "pretty", "help" };
        foreach (var name in Options.Keys)
        {
            if (!set.Contains(name))
            {
                throw CliException.Usage($"命令 {Command} 不支持选项 --{name}。");
            }
        }
    }

    public void RequirePositionals(int min, int max)
    {
        if (Positionals.Count < min || Positionals.Count > max)
        {
            throw CliException.Usage($"命令 {Command} 的位置参数数量不正确（期望 {min}–{max}，实际 {Positionals.Count}）。");
        }
    }

    private static void Add(Dictionary<string, List<string>> options, string name, string value)
    {
        if (!options.TryGetValue(name, out var list))
        {
            list = [];
            options[name] = list;
        }

        list.Add(value);
    }
}

public static class CliApp
{
    private const string UsageText = """
        eapsim - EAP 设备模拟器（单设备 / 单会话 E30 状态机）

        用法：
          eapsim start --config <设备实例配置> [--log <JSONL 路径>] [--instance <实例>] [--port <端口>]
          eapsim serve --config <设备实例配置> [--log <JSONL 路径>] [--instance <实例>] [--port <端口>]
          eapsim stop|shutdown [--instance <实例>]
          eapsim status [--instance <实例>]
          eapsim ui [--instance <实例>]
          eapsim validate <设备实例配置>
          eapsim operator <online|offline|local|remote> [--instance <实例>]
          eapsim sv list|get <id>|set <id> <value>|reset <id> [--instance <实例>]
          eapsim scenario list|run <id> [--input name=value ...] [--instance <实例>]
          eapsim logs [--kind <session|state|rx|tx|sv|scenario|error>] [--limit N] [--offset N] [--instance <实例>]
          eapsim mcp [--instance <实例>]      # MCP stdio 服务（AI 主入口）
          eapsim version | help

        全局选项：
          --instance <实例>   实例名，默认 default（也可用环境变量 EAPSIM_INSTANCE）
          --pretty            美化输出 JSON

        输出约定：
          除 mcp/help 外，stdout 输出单个 JSON 对象：
          成功 {"ok":true,"data":...}；失败 {"ok":false,"error":{"code","message","path?"}}
          退出码：0 成功；2 用法/配置/SV 校验错误；3 未找到；4 状态冲突/宿主不可用；1 内部错误
        """;

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken = default)
    {
        var pretty = args.Contains("--pretty", StringComparer.Ordinal);
        ParsedArgs parsed;
        try
        {
            parsed = ParsedArgs.Parse(args);
        }
        catch (CliException ex)
        {
            await WriteErrorAsync(stdout, ex, pretty).ConfigureAwait(false);
            return ex.ExitCode;
        }

        pretty = parsed.Pretty;
        if (parsed.Command == "help" || parsed.Help)
        {
            await stdout.WriteLineAsync(UsageText).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
            return 0;
        }

        try
        {
            var instance = ResolveInstance(parsed);
            var data = await DispatchAsync(parsed, instance, stdout, cancellationToken).ConfigureAwait(false);
            if (parsed.Command is "serve" or "__serve")
            {
                return 0;
            }

            await WriteSuccessAsync(stdout, data, pretty).ConfigureAwait(false);
            return 0;
        }
        catch (CliException ex)
        {
            await WriteErrorAsync(stdout, ex, pretty).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            var error = new CliException("timeout", $"命令 {parsed.Command} 已取消。", 4);
            await WriteErrorAsync(stdout, error, pretty).ConfigureAwait(false);
            return error.ExitCode;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = CliException.FromException(ex, $"命令 {parsed.Command} 失败");
            await WriteErrorAsync(stdout, error, pretty).ConfigureAwait(false);
            return error.ExitCode;
        }
    }

    private static async Task<object?> DispatchAsync(
        ParsedArgs parsed,
        string instance,
        TextWriter stdout,
        CancellationToken cancellationToken)
    {
        switch (parsed.Command)
        {
            case "version":
            {
                parsed.EnsureOptions();
                var version = typeof(CliApp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? typeof(CliApp).Assembly.GetName().Version?.ToString()
                    ?? "unknown";
                return new VersionInfo("eapsim", version);
            }

            case "validate":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(1, 1);
                return await ValidateAsync(parsed.Positionals[0], cancellationToken).ConfigureAwait(false);
            }

            case "start":
            {
                parsed.EnsureOptions("config", "log", "port");
                parsed.RequirePositionals(0, 0);
                var configPath = parsed.RequireOption("config");
                var logPath = parsed.Option("log");
                var port = ParsePort(parsed.Option("port"));
                return await DaemonLauncher.StartAsync(instance, configPath, logPath, port, cancellationToken).ConfigureAwait(false);
            }

            case "serve":
            case "__serve":
            {
                parsed.EnsureOptions("config", "log", "port", "token");
                parsed.RequirePositionals(0, 0);
                var detached = parsed.Command == "__serve";
                await RunServeAsync(parsed, instance, stdout, detached, cancellationToken).ConfigureAwait(false);
                return null;
            }

            case "stop":
            case "shutdown":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                return await DaemonLauncher.StopAsync(instance, cancellationToken).ConfigureAwait(false);
            }

            case "status":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                using var client = HostClient.Connect(instance);
                return await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            }

            case "ui":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(0, 0);
                using var client = HostClient.Connect(instance);
                var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                return new UiInfo(instance, status.UiUrl);
            }

            case "operator":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(1, 1);
                using var client = HostClient.Connect(instance);
                return await client.OperatorAsync(parsed.Positionals[0], cancellationToken).ConfigureAwait(false);
            }

            case "sv":
            {
                parsed.EnsureOptions();
                parsed.RequirePositionals(1, 3);
                using var client = HostClient.Connect(instance);
                var sub = parsed.Positionals[0];
                if (sub == "list")
                {
                    parsed.RequirePositionals(1, 1);
                    return new SvListResponse(await client.ListSvsAsync(cancellationToken).ConfigureAwait(false));
                }

                if (sub == "get")
                {
                    if (parsed.Positionals.Count != 2)
                    {
                        throw CliException.Usage("sv get 需要 <id>。");
                    }

                    var id = ParseSvId(parsed.Positionals[1]);
                    var list = await client.ListSvsAsync(cancellationToken).ConfigureAwait(false);
                    return list.FirstOrDefault(sv => sv.Id == id)
                        ?? throw new CliException("sv_not_found", $"未找到 SVID {id}。", 3);
                }

                if (sub == "set")
                {
                    if (parsed.Positionals.Count != 3)
                    {
                        throw CliException.Usage("sv set 需要 <id> <value>。");
                    }

                    var id = ParseSvId(parsed.Positionals[1]);
                    var valueJson = NormalizeCliValue(parsed.Positionals[2]);
                    return await client.SetSvAsync(id, valueJson, cancellationToken).ConfigureAwait(false);
                }

                if (sub == "reset")
                {
                    if (parsed.Positionals.Count != 2)
                    {
                        throw CliException.Usage("sv reset 需要 <id>。");
                    }

                    return await client.ResetSvAsync(ParseSvId(parsed.Positionals[1]), cancellationToken).ConfigureAwait(false);
                }

                throw CliException.Usage($"未知 sv 子命令 '{sub}'，支持 list/get/set/reset。");
            }

            case "scenario":
            {
                parsed.EnsureOptions("input");
                parsed.RequirePositionals(1, 3);
                using var client = HostClient.Connect(instance);
                var sub = parsed.Positionals[0];
                if (sub == "list")
                {
                    parsed.RequirePositionals(1, 1);
                    var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
                    return new ScenarioListResponse(status.Scenarios);
                }

                if (sub == "run")
                {
                    if (parsed.Positionals.Count != 2)
                    {
                        throw CliException.Usage("scenario run 需要 <id>。");
                    }

                    var inputs = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var pair in parsed.AllOptions("input"))
                    {
                        var equals = pair.IndexOf('=');
                        if (equals <= 0)
                        {
                            throw CliException.Usage($"--input 必须是 name=value：{pair}");
                        }

                        inputs[pair[..equals]] = pair[(equals + 1)..];
                    }

                    return await client.RunScenarioAsync(parsed.Positionals[1], inputs, cancellationToken).ConfigureAwait(false);
                }

                throw CliException.Usage($"未知 scenario 子命令 '{sub}'，支持 list/run。");
            }

            case "logs":
            {
                parsed.EnsureOptions("kind", "limit", "offset");
                parsed.RequirePositionals(0, 0);
                var limit = ParseOptionalInt(parsed.Option("limit"), "limit", 1, 5000) ?? 200;
                var offset = ParseOptionalInt(parsed.Option("offset"), "offset", 0, int.MaxValue) ?? 0;
                using var client = HostClient.Connect(instance);
                return await client.ReadLogsAsync(parsed.Option("kind"), limit, offset, cancellationToken).ConfigureAwait(false);
            }

            default:
                throw CliException.Usage($"未知命令：{parsed.Command}");
        }
    }

    private static async Task<ValidateResult> ValidateAsync(string path, CancellationToken cancellationToken)
    {
        var resolved = await SimulatorConfigLoader.LoadDeviceFileAsync(path, cancellationToken).ConfigureAwait(false);
        var type = resolved.Type;
        return new ValidateResult(
            resolved.InstancePath,
            resolved.TypePath,
            resolved.Instance.EqpNo,
            type.Id,
            type.Identity.Mdln,
            type.Identity.Softrev,
            new ValidateStateMachine(
                type.StateMachine.CommMode == SimCommMode.HostInitiated ? "hostInitiated" : "equipmentInitiated",
                type.StateMachine.InitialControl switch
                {
                    SimInitialControlState.EquipmentOffline => "EQUIPMENT-OFF-LINE",
                    SimInitialControlState.HostOffline => "HOST-OFF-LINE",
                    SimInitialControlState.OnlineLocal => "ON-LINE-LOCAL",
                    SimInitialControlState.OnlineRemote => "ON-LINE-REMOTE",
                    _ => type.StateMachine.InitialControl.ToString(),
                },
                type.StateMachine.OnlineSubstate == SimOnlineSubstate.Local ? "local" : "remote"),
            type.Variables.Select(variable => new ValidateVariable(
                variable.Id,
                variable.Name,
                SvTypeText.Name(variable.Type),
                variable.DefaultValue.ToJsonElement(),
                variable.Range,
                variable.Editable,
                variable.Builtin,
                variable.Group)).ToList(),
            type.Events.Values.Select(e => new ValidateEvent(
                e.Key,
                e.Ceid,
                e.Reports.Select(r => new ValidateReport(r.RptId, r.Variables)).ToList())).ToList(),
            type.Scenarios.Values.Select(s => new ValidateScenario(s.Id, s.Label, s.Group, s.Inputs, s.Steps.Count)).ToList(),
            type.Stations.Values.ToList(),
            type.Messages.Keys.ToList());
    }

    private static async Task RunServeAsync(
        ParsedArgs parsed,
        string instance,
        TextWriter stdout,
        bool detached,
        CancellationToken cancellationToken)
    {
        var configPath = parsed.RequireOption("config");
        var logPath = parsed.Option("log");
        var port = ParsePort(parsed.Option("port"));
        var token = parsed.Option("token");
        HostServer? server = null;
        try
        {
            server = await HostServer.StartAsync(
                new HostServerOptions(instance, configPath, logPath, port, token),
                cancellationToken).ConfigureAwait(false);
            await stdout.WriteLineAsync(CliJson.SerializeSuccess(server.BuildStatus(), parsed.Pretty)).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
            using var registration = cancellationToken.Register(() => { _ = server.StopAsync(); });
            await server.WaitForShutdownAsync().ConfigureAwait(false);
        }
        catch (CliException ex) when (detached)
        {
            RuntimeStore.WriteStartupError(instance, ex);
            throw;
        }
        catch (Exception ex) when (detached && ex is not CliException)
        {
            RuntimeStore.WriteStartupError(instance, CliException.FromException(ex, "启动宿主失败"));
            throw;
        }
        finally
        {
            if (server is not null)
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string ResolveInstance(ParsedArgs parsed)
    {
        var instance = parsed.Option("instance");
        if (string.IsNullOrEmpty(instance))
        {
            instance = Environment.GetEnvironmentVariable("EAPSIM_INSTANCE");
        }

        instance = string.IsNullOrEmpty(instance) ? RuntimeStore.DefaultInstance : instance;
        RuntimeStore.ValidateInstance(instance);
        return instance;
    }

    private static int ParsePort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw CliException.Usage("port 必须是 1–65535 的整数。");
        }

        return port;
    }

    private static int? ParseOptionalInt(string? value, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return parsed;
    }

    private static uint ParseSvId(string text)
    {
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            throw CliException.Usage($"SVID 必须是非负整数：{text}");
        }

        return id;
    }

    private static string NormalizeCliValue(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return CliJson.Serialize(raw);
        }
    }

    private static async Task WriteSuccessAsync(TextWriter stdout, object? data, bool pretty)
    {
        await stdout.WriteLineAsync(CliJson.SerializeSuccess(data, pretty)).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(TextWriter stdout, CliException error, bool pretty)
    {
        await stdout.WriteLineAsync(CliJson.SerializeError(error.ToApiError(), pretty)).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }
}
