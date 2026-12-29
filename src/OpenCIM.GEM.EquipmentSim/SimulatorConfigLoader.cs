using System.Text;
using System.Text.Json;

namespace OpenCim.Gem.EquipmentSim;

public static class SimulatorConfigLoader
{
    public const string DeviceFormat = "eap-sim-device";
    public const string TypeFormat = "eap-sim-device-type";
    public const int FormatVersion = 1;
    public const string GenericGemType = "generic-gem";

    public static Task<ResolvedSimulatorConfig> LoadDeviceFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var instancePath = Path.GetFullPath(path);
        if (!File.Exists(instancePath))
        {
            throw new FileNotFoundException($"设备实例配置不存在：{instancePath}", instancePath);
        }

        var json = File.ReadAllText(instancePath, Encoding.UTF8);
        cancellationToken.ThrowIfCancellationRequested();
        var config = LoadDeviceCore(json, instancePath);
        return Task.FromResult(config);
    }

    public static ResolvedSimulatorConfig LoadDeviceFile(string path) => LoadDeviceFileAsync(path).GetAwaiter().GetResult();

    public static SimDeviceType LoadTypeFile(string path) => LoadTypeFileCore(Path.GetFullPath(path), []);

    private static ResolvedSimulatorConfig LoadDeviceCore(string json, string instancePath)
    {
        using var document = ParseJson(json, "$");
        var root = document.RootElement;
        EnsureObject(root, "$");
        EnsureOnly(root, "$", "format", "version", "eqpNo", "type", "connection", "overrides");
        EnsureString(root, "$.format", DeviceFormat);
        EnsureVersion(root);
        var eqpNo = RequireNonEmptyString(root, "$.eqpNo");
        var typeRef = RequireNonEmptyString(root, "$.type");
        var connection = ParseConnection(RequireObject(root, "$.connection"), "$.connection");

        SimDeviceType type;
        string typePath;
        if (string.Equals(typeRef, GenericGemType, StringComparison.Ordinal))
        {
            type = CreateBaseType();
            typePath = "<builtin:generic-gem>";
        }
        else
        {
            typePath = Path.IsPathRooted(typeRef)
                ? Path.GetFullPath(typeRef)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(instancePath)!, typeRef));
            type = LoadTypeFileCore(typePath, []);
        }

        var overrides = new Dictionary<uint, SvValue>();
        if (root.TryGetProperty("overrides", out var overridesElement) && overridesElement.ValueKind != JsonValueKind.Null)
        {
            EnsureObject(overridesElement, "$.overrides");
            EnsureOnly(overridesElement, "$.overrides", "variables");
            if (overridesElement.TryGetProperty("variables", out var varsElement))
            {
                EnsureObject(varsElement, "$.overrides.variables");
                var definitionById = type.Variables.ToDictionary(v => v.Id);
                foreach (var property in varsElement.EnumerateObject())
                {
                    var path = $"$.overrides.variables.{property.Name}";
                    if (!uint.TryParse(property.Name, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                    {
                        throw new SimulatorConfigException(path, $"SVID 必须是非负整数：{property.Name}");
                    }

                    if (!definitionById.TryGetValue(id, out var definition))
                    {
                        throw new SimulatorConfigException(path, $"覆盖了未定义的 SVID {id}。");
                    }

                    if (definition.Builtin is not null)
                    {
                        throw new SimulatorConfigException(path, $"内置状态变量 SVID {id} 不允许覆盖。");
                    }

                    var value = SvValue.Parse(definition.Type, property.Value, path);
                    try
                    {
                        definition.ValidateValue(value, path);
                    }
                    catch (SimulatorConfigException)
                    {
                        throw;
                    }

                    overrides[id] = value;
                }
            }
        }

        var instance = new SimDeviceInstance(eqpNo, typeRef, connection, overrides);
        return new ResolvedSimulatorConfig(instancePath, typePath, type, instance);
    }

    private static SimDeviceType LoadTypeFileCore(string path, HashSet<string> stack)
    {
        if (!stack.Add(path))
        {
            throw new SimulatorConfigException("$.extends", $"设备类型 extends 出现循环引用：{path}");
        }

        try
        {
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"设备类型配置不存在：{path}", path);
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            using var document = ParseJson(json, "$");
            var root = document.RootElement;
            EnsureObject(root, "$");
            EnsureOnly(root, "$", "format", "version", "id", "extends", "identity", "stateMachine", "variables", "events", "scenarios", "messages", "stations");
            EnsureString(root, "$.format", TypeFormat);
            EnsureVersion(root);

            SimDeviceType parent;
            if (root.TryGetProperty("extends", out var extendsElement))
            {
                if (extendsElement.ValueKind != JsonValueKind.String)
                {
                    throw new SimulatorConfigException("$.extends", "extends 必须是字符串。");
                }

                var parentRef = extendsElement.GetString();
                if (string.IsNullOrWhiteSpace(parentRef))
                {
                    throw new SimulatorConfigException("$.extends", "extends 不能为空。");
                }

                if (string.Equals(parentRef, GenericGemType, StringComparison.Ordinal))
                {
                    parent = CreateBaseType();
                }
                else
                {
                    var parentPath = Path.IsPathRooted(parentRef)
                        ? Path.GetFullPath(parentRef)
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, parentRef));
                    parent = LoadTypeFileCore(parentPath, stack);
                }
            }
            else
            {
                parent = CreateBaseType();
            }

            var id = root.TryGetProperty("id", out var idElement)
                ? RequireNonEmptyString(root, "$.id")
                : throw new SimulatorConfigException("$.id", "设备类型缺少 id。");
            var identity = root.TryGetProperty("identity", out var identityElement)
                ? ParseIdentity(identityElement, "$.identity", parent.Identity)
                : parent.Identity;
            var stateMachine = root.TryGetProperty("stateMachine", out var stateMachineElement)
                ? ParseStateMachine(stateMachineElement, "$.stateMachine", parent.StateMachine)
                : parent.StateMachine;
            IReadOnlyList<SvDefinition> variables = root.TryGetProperty("variables", out var variablesElement)
                ? MergeVariables(parent.Variables, ParseVariables(variablesElement, "$.variables"))
                : [.. parent.Variables];
            EnsureBuiltinVariables(ref variables);
            var variablesById = variables.ToDictionary(v => v.Id);
            var events = root.TryGetProperty("events", out var eventsElement)
                ? MergeEvents(parent.Events, ParseEvents(eventsElement, "$.events", variablesById))
                : new Dictionary<string, EventConfig>(parent.Events, StringComparer.Ordinal);
            ValidateEvents(events, variablesById);
            var messages = root.TryGetProperty("messages", out var messagesElement)
                ? MergeMessages(parent.Messages, ParseMessages(messagesElement, "$.messages"))
                : new Dictionary<string, MessageTemplateConfig>(parent.Messages, StringComparer.Ordinal);
            var scenarios = root.TryGetProperty("scenarios", out var scenariosElement)
                ? MergeScenarios(parent.Scenarios, ParseScenarios(scenariosElement, "$.scenarios", variablesById, events, messages))
                : new Dictionary<string, ScenarioConfig>(parent.Scenarios, StringComparer.Ordinal);
            var stations = root.TryGetProperty("stations", out var stationsElement)
                ? MergeStations(parent.Stations, ParseStations(stationsElement, "$.stations", variablesById, scenarios))
                : new Dictionary<string, StationConfig>(parent.Stations, StringComparer.Ordinal);

            ValidateScenarioPlaceholders(scenarios, variablesById, events, messages);
            return new SimDeviceType(
                id,
                root.TryGetProperty("extends", out var ext) ? ext.GetString() : parent.Extends,
                identity,
                stateMachine,
                variables,
                events,
                scenarios,
                messages,
                stations);
        }
        finally
        {
            stack.Remove(path);
        }
    }

    public static SimDeviceType CreateBaseType()
    {
        var variables = new List<SvDefinition>
        {
            BuiltinVariable(2001, "ControlState", "controlState", "OFF-LINE"),
            BuiltinVariable(2002, "CommunicationsState", "communicationsState", "WAIT CR FROM HOST"),
            BuiltinVariable(2003, "ProcessingState", "processingState", "IDLE"),
        };
        var events = new Dictionary<string, EventConfig>(StringComparer.Ordinal)
        {
            ["equipmentOffline"] = new EventConfig("equipmentOffline", 1, []),
            ["controlStateLocal"] = new EventConfig("controlStateLocal", 2, []),
            ["controlStateRemote"] = new EventConfig("controlStateRemote", 3, []),
        };
        return new SimDeviceType(
            GenericGemType,
            null,
            new IdentityConfig("GEM-SIM", "1.0.0"),
            new StateMachineConfig(
                SimCommMode.HostInitiated,
                SimInitialControlState.EquipmentOffline,
                SimOnlineSubstate.Local,
                SimInitialControlState.EquipmentOffline),
            variables,
            events,
            new Dictionary<string, ScenarioConfig>(StringComparer.Ordinal),
            new Dictionary<string, MessageTemplateConfig>(StringComparer.Ordinal),
            new Dictionary<string, StationConfig>(StringComparer.Ordinal));
    }

    private static SvDefinition BuiltinVariable(uint id, string name, string builtin, string defaultValue)
    {
        var value = new SvValue(SvType.Ascii, defaultValue);
        return new SvDefinition(id, name, SvType.Ascii, value, null, false, builtin, "State");
    }

    private static IdentityConfig ParseIdentity(JsonElement element, string path, IdentityConfig parent)
    {
        EnsureObject(element, path);
        EnsureOnly(element, path, "mdln", "softrev");
        var mdln = element.TryGetProperty("mdln", out _) ? RequireNonEmptyString(element, $"{path}.mdln") : parent.Mdln;
        var softrev = element.TryGetProperty("softrev", out _) ? RequireNonEmptyString(element, $"{path}.softrev") : parent.Softrev;
        ValidateIdentityLength(mdln, $"{path}.mdln");
        ValidateIdentityLength(softrev, $"{path}.softrev");
        return new IdentityConfig(mdln, softrev);
    }

    private static void ValidateIdentityLength(string value, string path)
    {
        if (Encoding.UTF8.GetByteCount(value) > 6)
        {
            throw new SimulatorConfigException(path, "MDLN/SOFTREV 最多 6 字节（E5）。");
        }
    }

    private static StateMachineConfig ParseStateMachine(JsonElement element, string path, StateMachineConfig parent)
    {
        EnsureObject(element, path);
        EnsureOnly(element, path, "commMode", "initialControl", "onlineSubstate", "attemptOnlineFailure");
        var commMode = parent.CommMode;
        if (element.TryGetProperty("commMode", out var commModeElement))
        {
            commMode = RequireString(element, $"{path}.commMode") switch
            {
                "hostInitiated" => SimCommMode.HostInitiated,
                "equipmentInitiated" => SimCommMode.EquipmentInitiated,
                var other => throw new SimulatorConfigException($"{path}.commMode", $"未知 commMode '{other}'。"),
            };
        }

        var initialControl = parent.InitialControl;
        if (element.TryGetProperty("initialControl", out _))
        {
            initialControl = ParseInitialControl(RequireString(element, $"{path}.initialControl"), $"{path}.initialControl");
        }

        var onlineSubstate = parent.OnlineSubstate;
        if (element.TryGetProperty("onlineSubstate", out _))
        {
            onlineSubstate = RequireString(element, $"{path}.onlineSubstate") switch
            {
                "local" => SimOnlineSubstate.Local,
                "remote" => SimOnlineSubstate.Remote,
                var other => throw new SimulatorConfigException($"{path}.onlineSubstate", $"未知 onlineSubstate '{other}'，只允许 local/remote。"),
            };
        }

        var attemptFailure = parent.AttemptOnlineFailure;
        if (element.TryGetProperty("attemptOnlineFailure", out _))
        {
            attemptFailure = RequireString(element, $"{path}.attemptOnlineFailure") switch
            {
                "EQUIPMENT-OFF-LINE" => SimInitialControlState.EquipmentOffline,
                "HOST-OFF-LINE" => SimInitialControlState.HostOffline,
                var other => throw new SimulatorConfigException($"{path}.attemptOnlineFailure", $"未知 attemptOnlineFailure '{other}'。"),
            };
        }

        return new StateMachineConfig(commMode, initialControl, onlineSubstate, attemptFailure);
    }

    private static SimInitialControlState ParseInitialControl(string text, string path) => text switch
    {
        "EQUIPMENT-OFF-LINE" => SimInitialControlState.EquipmentOffline,
        "HOST-OFF-LINE" => SimInitialControlState.HostOffline,
        "ON-LINE-LOCAL" => SimInitialControlState.OnlineLocal,
        "ON-LINE-REMOTE" => SimInitialControlState.OnlineRemote,
        _ => throw new SimulatorConfigException(path, $"未知 initialControl '{text}'。"),
    };

    private static List<SvDefinition> ParseVariables(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "variables 必须是数组。");
        }

        var result = new List<SvDefinition>();
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var itemPath = $"{path}[{index}]";
            EnsureObject(item, itemPath);
            EnsureOnly(item, itemPath, "id", "name", "type", "default", "range", "editable", "builtin", "group");
            var id = RequireUInt(item, $"{itemPath}.id");
            var name = RequireNonEmptyString(item, $"{itemPath}.name");
            var typeText = RequireNonEmptyString(item, $"{itemPath}.type");
            SvType type;
            try
            {
                type = SvTypeText.Parse(typeText);
            }
            catch (ArgumentException ex)
            {
                throw new SimulatorConfigException($"{itemPath}.type", ex.Message);
            }

            if (!item.TryGetProperty("default", out var defaultElement))
            {
                throw new SimulatorConfigException($"{itemPath}.default", "SV 缺少 default。");
            }

            var defaultValue = SvValue.Parse(type, defaultElement, $"{itemPath}.default");
            var range = item.TryGetProperty("range", out var rangeElement) && rangeElement.ValueKind != JsonValueKind.Null
                ? ParseRange(rangeElement, $"{itemPath}.range", type)
                : null;
            var editable = !item.TryGetProperty("editable", out var editableElement) || RequireBool(editableElement, $"{itemPath}.editable");
            string? builtin = null;
            if (item.TryGetProperty("builtin", out var builtinElement))
            {
                if (builtinElement.ValueKind != JsonValueKind.String)
                {
                    throw new SimulatorConfigException($"{itemPath}.builtin", "builtin 必须是字符串。");
                }

                builtin = RequireString(item, $"{itemPath}.builtin");
                if (builtin is not ("controlState" or "communicationsState" or "processingState"))
                {
                    throw new SimulatorConfigException($"{itemPath}.builtin", $"未知内置变量类型 '{builtin}'。");
                }

                if (type != SvType.Ascii)
                {
                    throw new SimulatorConfigException($"{itemPath}.type", "内置状态变量必须是 ascii。");
                }

                if (editable)
                {
                    throw new SimulatorConfigException($"{itemPath}.editable", "内置状态变量必须 editable=false。");
                }
            }

            var group = item.TryGetProperty("group", out var groupElement) && groupElement.ValueKind != JsonValueKind.Null
                ? RequireString(item, $"{itemPath}.group")
                : null;
            var definition = new SvDefinition(id, name, type, defaultValue, range, editable, builtin, group);
            definition.ValidateValue(defaultValue, $"{itemPath}.default");
            result.Add(definition);
            index++;
        }

        return result;
    }

    private static SvRange ParseRange(JsonElement element, string path, SvType type)
    {
        EnsureObject(element, path);
        EnsureOnly(element, path, "min", "max", "minLength", "maxLength");
        double? min = element.TryGetProperty("min", out var minElement) ? RequireDouble(minElement, $"{path}.min") : null;
        double? max = element.TryGetProperty("max", out var maxElement) ? RequireDouble(maxElement, $"{path}.max") : null;
        int? minLength = element.TryGetProperty("minLength", out var minLenElement) ? RequireInt(minLenElement, $"{path}.minLength", 0, int.MaxValue) : null;
        int? maxLength = element.TryGetProperty("maxLength", out var maxLenElement) ? RequireInt(maxLenElement, $"{path}.maxLength", 0, int.MaxValue) : null;
        if (min > max && min is not null && max is not null)
        {
            throw new SimulatorConfigException(path, "range.min 不能大于 range.max。");
        }

        if (minLength > maxLength && minLength is not null && maxLength is not null)
        {
            throw new SimulatorConfigException(path, "range.minLength 不能大于 range.maxLength。");
        }

        if ((min is not null || max is not null) && !SvTypeText.IsNumeric(type))
        {
            throw new SimulatorConfigException(path, $"类型 {SvTypeText.Name(type)} 不支持 min/max 数值范围。");
        }

        if ((minLength is not null || maxLength is not null) && type is not (SvType.Ascii or SvType.Binary))
        {
            throw new SimulatorConfigException(path, $"类型 {SvTypeText.Name(type)} 不支持 minLength/maxLength。");
        }

        var range = new SvRange(min, max, minLength, maxLength);
        return range.IsEmpty ? throw new SimulatorConfigException(path, "range 不能为空对象。") : range;
    }

    private static List<SvDefinition> MergeVariables(IReadOnlyList<SvDefinition> parent, List<SvDefinition> child)
    {
        var duplicateId = child.GroupBy(v => v.Id).FirstOrDefault(group => group.Count() > 1);
        if (duplicateId is not null)
        {
            throw new SimulatorConfigException("$.variables", $"重复的 SVID {duplicateId.Key}。");
        }

        var duplicateName = child.GroupBy(v => v.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicateName is not null)
        {
            throw new SimulatorConfigException("$.variables", $"重复的变量名 '{duplicateName.Key}'。");
        }

        var result = parent.ToList();
        foreach (var item in child)
        {
            var existing = result.FindIndex(candidate => candidate.Id == item.Id);
            var nameConflict = result.FindIndex(candidate => string.Equals(candidate.Name, item.Name, StringComparison.Ordinal) && candidate.Id != item.Id);
            if (nameConflict >= 0)
            {
                throw new SimulatorConfigException("$.variables", $"变量名 '{item.Name}' 与已存在的 SVID {result[nameConflict].Id} 冲突。");
            }

            if (existing >= 0)
            {
                result[existing] = item;
            }
            else
            {
                result.Add(item);
            }
        }

        return result;
    }

    private static void EnsureBuiltinVariables(ref IReadOnlyList<SvDefinition> variables)
    {
        var list = variables.ToList();
        var usedIds = list.Select(v => v.Id).ToHashSet();
        void Ensure(string name, string builtin, string defaultValue)
        {
            var existing = list.FirstOrDefault(v => v.Builtin == builtin);
            if (existing is not null)
            {
                return;
            }

            var id = 2001u;
            while (usedIds.Contains(id))
            {
                id++;
            }

            list.Add(BuiltinVariable(id, name, builtin, defaultValue));
            usedIds.Add(id);
        }

        Ensure("ControlState", "controlState", "OFF-LINE");
        Ensure("CommunicationsState", "communicationsState", "WAIT CR FROM HOST");
        Ensure("ProcessingState", "processingState", "IDLE");
        var ids = new HashSet<uint>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var builtins = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (!ids.Add(item.Id))
            {
                throw new SimulatorConfigException("$.variables", $"重复的 SVID {item.Id}。");
            }

            if (!names.Add(item.Name))
            {
                throw new SimulatorConfigException("$.variables", $"重复的变量名 '{item.Name}'。");
            }

            if (item.Builtin is not null && !builtins.Add(item.Builtin))
            {
                throw new SimulatorConfigException("$.variables", $"重复的内置状态变量类型 '{item.Builtin}'。");
            }
        }

        variables = list;
    }

    private static Dictionary<string, EventConfig> ParseEvents(
        JsonElement element,
        string path,
        IReadOnlyDictionary<uint, SvDefinition> variables)
    {
        EnsureObject(element, path);
        var result = new Dictionary<string, EventConfig>(StringComparer.Ordinal);
        var index = 0;
        foreach (var property in element.EnumerateObject())
        {
            var eventPath = $"{path}.{property.Name}";
            if (string.IsNullOrWhiteSpace(property.Name))
            {
                throw new SimulatorConfigException($"{path}[{index}]", "事件 key 不能为空。");
            }

            EnsureObject(property.Value, eventPath);
            EnsureOnly(property.Value, eventPath, "ceid", "reports");
            var ceid = RequireUInt(property.Value, $"{eventPath}.ceid");
            var reports = new List<ReportConfig>();
            if (property.Value.TryGetProperty("reports", out var reportsElement) && reportsElement.ValueKind != JsonValueKind.Null)
            {
                if (reportsElement.ValueKind != JsonValueKind.Array)
                {
                    throw new SimulatorConfigException($"{eventPath}.reports", "reports 必须是数组。");
                }

                var reportIndex = 0;
                foreach (var reportElement in reportsElement.EnumerateArray())
                {
                    var reportPath = $"{eventPath}.reports[{reportIndex}]";
                    EnsureObject(reportElement, reportPath);
                    EnsureOnly(reportElement, reportPath, "rptid", "variables");
                    var rptId = RequireUInt(reportElement, $"{reportPath}.rptid");
                    var variableIds = new List<uint>();
                    if (reportElement.TryGetProperty("variables", out var varsElement))
                    {
                        if (varsElement.ValueKind != JsonValueKind.Array)
                        {
                            throw new SimulatorConfigException($"{reportPath}.variables", "variables 必须是数组。");
                        }

                        var varIndex = 0;
                        foreach (var varElement in varsElement.EnumerateArray())
                        {
                            if (!varElement.TryGetUInt32(out var varId))
                            {
                                throw new SimulatorConfigException($"{reportPath}.variables[{varIndex}]", "变量必须是 SVID 数字。");
                            }

                            if (!variables.ContainsKey(varId))
                            {
                                throw new SimulatorConfigException($"{reportPath}.variables[{varIndex}]", $"引用了未定义的 SVID {varId}。");
                            }

                            variableIds.Add(varId);
                            varIndex++;
                        }
                    }

                    reports.Add(new ReportConfig(rptId, variableIds));
                    reportIndex++;
                }
            }

            result[property.Name] = new EventConfig(property.Name, ceid, reports);
            index++;
        }

        return result;
    }

    private static Dictionary<string, EventConfig> MergeEvents(
        IReadOnlyDictionary<string, EventConfig> parent,
        Dictionary<string, EventConfig> child)
    {
        var result = new Dictionary<string, EventConfig>(parent, StringComparer.Ordinal);
        foreach (var (key, value) in child)
        {
            result[key] = value;
        }

        return result;
    }

    private static void ValidateEvents(IReadOnlyDictionary<string, EventConfig> events, IReadOnlyDictionary<uint, SvDefinition> variables)
    {
        var ceids = new HashSet<uint>();
        var reportVariables = new Dictionary<uint, IReadOnlyList<uint>>();
        foreach (var (key, eventConfig) in events)
        {
            if (!ceids.Add(eventConfig.Ceid))
            {
                throw new SimulatorConfigException($"$.events.{key}.ceid", $"CEID {eventConfig.Ceid} 重复。");
            }

            foreach (var report in eventConfig.Reports)
            {
                foreach (var varId in report.Variables)
                {
                    if (!variables.ContainsKey(varId))
                    {
                        throw new SimulatorConfigException($"$.events.{key}.reports", $"引用了未定义的 SVID {varId}。");
                    }
                }

                if (reportVariables.TryGetValue(report.RptId, out var existing))
                {
                    if (!existing.SequenceEqual(report.Variables))
                    {
                        throw new SimulatorConfigException($"$.events.{key}.reports", $"RPTID {report.RptId} 被不同变量列表重复定义。");
                    }
                }
                else
                {
                    reportVariables[report.RptId] = report.Variables;
                }
            }
        }
    }

    private static Dictionary<string, MessageTemplateConfig> ParseMessages(JsonElement element, string path)
    {
        EnsureObject(element, path);
        var result = new Dictionary<string, MessageTemplateConfig>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            var itemPath = $"{path}.{property.Name}";
            EnsureObject(property.Value, itemPath);
            EnsureOnly(property.Value, itemPath, "stream", "function", "w", "body");
            if (!property.Value.TryGetProperty("stream", out var streamElement))
            {
                throw new SimulatorConfigException($"{itemPath}.stream", "缺少必填字段 stream。");
            }

            if (!property.Value.TryGetProperty("function", out var functionElement))
            {
                throw new SimulatorConfigException($"{itemPath}.function", "缺少必填字段 function。");
            }

            var stream = RequireInt(streamElement, $"{itemPath}.stream", 0, 127);
            var function = RequireInt(functionElement, $"{itemPath}.function", 1, 255);
            var w = !property.Value.TryGetProperty("w", out var wElement) || RequireBool(wElement, $"{itemPath}.w");
            JsonElement? body = null;
            if (property.Value.TryGetProperty("body", out var bodyElement) && bodyElement.ValueKind != JsonValueKind.Null)
            {
                ItemTreeJson.ParseTemplate(bodyElement, $"{itemPath}.body");
                body = bodyElement.Clone();
            }

            result[property.Name] = new MessageTemplateConfig(property.Name, (byte)stream, (byte)function, w, body);
        }

        return result;
    }

    private static Dictionary<string, MessageTemplateConfig> MergeMessages(
        IReadOnlyDictionary<string, MessageTemplateConfig> parent,
        Dictionary<string, MessageTemplateConfig> child)
    {
        var result = new Dictionary<string, MessageTemplateConfig>(parent, StringComparer.Ordinal);
        foreach (var (key, value) in child)
        {
            result[key] = value;
        }

        return result;
    }

    private static Dictionary<string, ScenarioConfig> ParseScenarios(
        JsonElement element,
        string path,
        IReadOnlyDictionary<uint, SvDefinition> variables,
        IReadOnlyDictionary<string, EventConfig> events,
        IReadOnlyDictionary<string, MessageTemplateConfig> messages)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "scenarios 必须是数组。");
        }

        var result = new Dictionary<string, ScenarioConfig>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var itemPath = $"{path}[{index}]";
            EnsureObject(item, itemPath);
            EnsureOnly(item, itemPath, "id", "label", "group", "inputs", "steps");
            var id = RequireNonEmptyString(item, $"{itemPath}.id");
            if (result.ContainsKey(id))
            {
                throw new SimulatorConfigException($"{itemPath}.id", $"场景 id '{id}' 重复。");
            }

            var label = item.TryGetProperty("label", out _) ? RequireNonEmptyString(item, $"{itemPath}.label") : id;
            var group = item.TryGetProperty("group", out var groupElement) && groupElement.ValueKind != JsonValueKind.Null
                ? RequireString(item, $"{itemPath}.group")
                : null;
            var inputs = ParseScenarioInputs(item, itemPath);
            var steps = ParseScenarioSteps(item, itemPath, variables, events, messages);
            result[id] = new ScenarioConfig(id, label, group, inputs, steps);
            index++;
        }

        return result;
    }

    private static List<ScenarioInputConfig> ParseScenarioInputs(JsonElement item, string itemPath)
    {
        var inputs = new List<ScenarioInputConfig>();
        if (!item.TryGetProperty("inputs", out var inputsElement))
        {
            return inputs;
        }

        if (inputsElement.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException($"{itemPath}.inputs", "inputs 必须是数组。");
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var inputElement in inputsElement.EnumerateArray())
        {
            var inputPath = $"{itemPath}.inputs[{index}]";
            EnsureObject(inputElement, inputPath);
            EnsureOnly(inputElement, inputPath, "name", "label", "type", "default", "options");
            var name = RequireNonEmptyString(inputElement, $"{inputPath}.name");
            if (!names.Add(name))
            {
                throw new SimulatorConfigException($"{inputPath}.name", $"输入名 '{name}' 重复。");
            }

            var label = inputElement.TryGetProperty("label", out _) ? RequireNonEmptyString(inputElement, $"{inputPath}.label") : name;
            var kind = inputElement.TryGetProperty("type", out _) ? RequireString(inputElement, $"{inputPath}.type") : "text";
            if (kind is not ("text" or "select"))
            {
                throw new SimulatorConfigException($"{inputPath}.type", $"输入类型只允许 text/select，实际 '{kind}'。");
            }

            var defaultValue = inputElement.TryGetProperty("default", out var defaultElement) && defaultElement.ValueKind != JsonValueKind.Null
                ? RequireStringValue(defaultElement, $"{inputPath}.default")
                : null;
            List<string>? options = null;
            if (inputElement.TryGetProperty("options", out var optionsElement) && optionsElement.ValueKind != JsonValueKind.Null)
            {
                if (optionsElement.ValueKind != JsonValueKind.Array)
                {
                    throw new SimulatorConfigException($"{inputPath}.options", "options 必须是字符串数组。");
                }

                options = [];
                var optionIndex = 0;
                foreach (var option in optionsElement.EnumerateArray())
                {
                    if (option.ValueKind != JsonValueKind.String)
                    {
                        throw new SimulatorConfigException($"{inputPath}.options[{optionIndex}]", "选项必须是字符串。");
                    }

                    options.Add(option.GetString()!);
                    optionIndex++;
                }
            }

            if (kind == "select")
            {
                if (options is null || options.Count == 0)
                {
                    throw new SimulatorConfigException($"{inputPath}.options", "select 输入必须提供非空 options。");
                }

                if (defaultValue is not null && !options.Contains(defaultValue, StringComparer.Ordinal))
                {
                    throw new SimulatorConfigException($"{inputPath}.default", $"默认值 '{defaultValue}' 不在 options 中。");
                }
            }
            else if (options is not null)
            {
                throw new SimulatorConfigException($"{inputPath}.options", "text 输入不能配置 options。");
            }

            inputs.Add(new ScenarioInputConfig(name, label, kind, defaultValue, options));
            index++;
        }

        return inputs;
    }

    private static List<ScenarioStepConfig> ParseScenarioSteps(
        JsonElement item,
        string itemPath,
        IReadOnlyDictionary<uint, SvDefinition> variables,
        IReadOnlyDictionary<string, EventConfig> events,
        IReadOnlyDictionary<string, MessageTemplateConfig> messages)
    {
        if (!item.TryGetProperty("steps", out var stepsElement) || stepsElement.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException($"{itemPath}.steps", "scenarios 条目必须包含 steps 数组。");
        }

        var steps = new List<ScenarioStepConfig>();
        var index = 0;
        foreach (var stepElement in stepsElement.EnumerateArray())
        {
            var stepPath = $"{itemPath}.steps[{index}]";
            EnsureObject(stepElement, stepPath);
            if (!stepElement.TryGetProperty("action", out _))
            {
                throw new SimulatorConfigException(stepPath, "step 缺少 action。");
            }

            var action = RequireString(stepElement, $"{stepPath}.action");
            ScenarioStepConfig step = action switch
            {
                "setSv" => ParseSetSvStep(stepElement, stepPath, variables),
                "report" => ParseReportStep(stepElement, stepPath, events),
                "send" => ParseSendStep(stepElement, stepPath, messages),
                "log" => ParseLogStep(stepElement, stepPath),
                _ => throw new SimulatorConfigException($"{stepPath}.action", $"未知 action '{action}'。"),
            };
            steps.Add(step);
            index++;
        }

        if (steps.Count == 0)
        {
            throw new SimulatorConfigException($"{itemPath}.steps", "steps 不能为空。");
        }

        return steps;
    }

    private static ScenarioStepConfig ParseSetSvStep(JsonElement step, string path, IReadOnlyDictionary<uint, SvDefinition> variables)
    {
        EnsureOnly(step, path, "action", "id", "value");
        var id = RequireUInt(step, $"{path}.id");
        if (!variables.ContainsKey(id))
        {
            throw new SimulatorConfigException($"{path}.id", $"引用了未定义的 SVID {id}。");
        }

        if (!variables[id].Editable)
        {
            throw new SimulatorConfigException($"{path}.id", $"SVID {id} 是只读内置变量，场景不能直接 setSv。");
        }

        if (!step.TryGetProperty("value", out var value))
        {
            throw new SimulatorConfigException($"{path}.value", "setSv 缺少 value。");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            var definition = variables[id];
            var parsed = SvValue.Parse(definition.Type, value, $"{path}.value");
            definition.ValidateValue(parsed, $"{path}.value");
        }

        return new ScenarioStepConfig("setSv", SvId: id, Value: value.Clone());
    }

    private static ScenarioStepConfig ParseReportStep(JsonElement step, string path, IReadOnlyDictionary<string, EventConfig> events)
    {
        EnsureOnly(step, path, "action", "event");
        var eventKey = RequireNonEmptyString(step, $"{path}.event");
        if (!events.ContainsKey(eventKey))
        {
            throw new SimulatorConfigException($"{path}.event", $"引用了未定义的事件 '{eventKey}'。");
        }

        return new ScenarioStepConfig("report", Event: eventKey);
    }

    private static ScenarioStepConfig ParseSendStep(JsonElement step, string path, IReadOnlyDictionary<string, MessageTemplateConfig> messages)
    {
        EnsureOnly(step, path, "action", "message");
        var messageKey = RequireNonEmptyString(step, $"{path}.message");
        if (!messages.ContainsKey(messageKey))
        {
            throw new SimulatorConfigException($"{path}.message", $"引用了未定义的消息模板 '{messageKey}'。");
        }

        return new ScenarioStepConfig("send", Message: messageKey);
    }

    private static ScenarioStepConfig ParseLogStep(JsonElement step, string path)
    {
        EnsureOnly(step, path, "action", "message");
        var message = RequireNonEmptyString(step, $"{path}.message");
        return new ScenarioStepConfig("log", Text: message);
    }

    private static Dictionary<string, ScenarioConfig> MergeScenarios(
        IReadOnlyDictionary<string, ScenarioConfig> parent,
        Dictionary<string, ScenarioConfig> child)
    {
        var result = new Dictionary<string, ScenarioConfig>(parent, StringComparer.Ordinal);
        foreach (var (key, value) in child)
        {
            result[key] = value;
        }

        return result;
    }

    private static Dictionary<string, StationConfig> ParseStations(
        JsonElement element,
        string path,
        IReadOnlyDictionary<uint, SvDefinition> variables,
        IReadOnlyDictionary<string, ScenarioConfig> scenarios)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            throw new SimulatorConfigException(path, "stations 必须是数组。");
        }

        var result = new Dictionary<string, StationConfig>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in element.EnumerateArray())
        {
            var itemPath = $"{path}[{index}]";
            EnsureObject(item, itemPath);
            EnsureOnly(item, itemPath, "id", "name", "kind", "occupiedSv", "carrierIdSv", "barcodeSv", "scenarios");
            var id = RequireNonEmptyString(item, $"{itemPath}.id");
            if (result.ContainsKey(id))
            {
                throw new SimulatorConfigException($"{itemPath}.id", $"station id '{id}' 重复。");
            }

            var name = item.TryGetProperty("name", out _) ? RequireNonEmptyString(item, $"{itemPath}.name") : id;
            var kind = item.TryGetProperty("kind", out _) ? RequireString(item, $"{itemPath}.kind") : "loadport";
            if (kind != "loadport")
            {
                throw new SimulatorConfigException($"{itemPath}.kind", $"V1 仅支持 kind=loadport，实际 '{kind}'。");
            }

            var occupiedSv = RequireUInt(item, $"{itemPath}.occupiedSv");
            EnsureSvExists(occupiedSv, variables, $"{itemPath}.occupiedSv");
            uint? carrierIdSv = item.TryGetProperty("carrierIdSv", out var carrierElement) ? RequireUIntElement(carrierElement, $"{itemPath}.carrierIdSv") : null;
            uint? barcodeSv = item.TryGetProperty("barcodeSv", out var barcodeElement) ? RequireUIntElement(barcodeElement, $"{itemPath}.barcodeSv") : null;
            if (carrierIdSv is { } carrierId)
            {
                EnsureSvExists(carrierId, variables, $"{itemPath}.carrierIdSv");
            }

            if (barcodeSv is { } barcodeId)
            {
                EnsureSvExists(barcodeId, variables, $"{itemPath}.barcodeSv");
            }

            var scenarioMap = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!item.TryGetProperty("scenarios", out var scenariosElement) || scenariosElement.ValueKind != JsonValueKind.Object)
            {
                throw new SimulatorConfigException($"{itemPath}.scenarios", "station 必须提供 scenarios 映射对象。");
            }

            foreach (var property in scenariosElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    throw new SimulatorConfigException($"{itemPath}.scenarios.{property.Name}", "场景引用必须是字符串。");
                }

                var scenarioId = property.Value.GetString()!;
                if (!scenarios.ContainsKey(scenarioId))
                {
                    throw new SimulatorConfigException($"{itemPath}.scenarios.{property.Name}", $"引用了未定义的场景 '{scenarioId}'。");
                }

                scenarioMap[property.Name] = scenarioId;
            }

            result[id] = new StationConfig(id, name, kind, occupiedSv, carrierIdSv, barcodeSv, scenarioMap);
            index++;
        }

        return result;
    }

    private static Dictionary<string, StationConfig> MergeStations(
        IReadOnlyDictionary<string, StationConfig> parent,
        Dictionary<string, StationConfig> child)
    {
        var result = new Dictionary<string, StationConfig>(parent, StringComparer.Ordinal);
        foreach (var (key, value) in child)
        {
            result[key] = value;
        }

        return result;
    }

    private static void ValidateScenarioPlaceholders(
        IReadOnlyDictionary<string, ScenarioConfig> scenarios,
        IReadOnlyDictionary<uint, SvDefinition> variables,
        IReadOnlyDictionary<string, EventConfig> events,
        IReadOnlyDictionary<string, MessageTemplateConfig> messages)
    {
        foreach (var (scenarioId, scenario) in scenarios)
        {
            var inputNames = scenario.Inputs.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var step in scenario.Steps)
            {
                if (step.Action == "setSv" && step.Value is { ValueKind: JsonValueKind.String } value)
                {
                    ValidatePlaceholders(value.GetString()!, $"$.scenarios.{scenarioId}", inputNames, variables);
                }
                else if (step.Action == "log" && step.Text is not null)
                {
                    ValidatePlaceholders(step.Text, $"$.scenarios.{scenarioId}", inputNames, variables);
                }
            }

            _ = events;
        }

        foreach (var (messageId, template) in messages)
        {
            if (template.Body is { } body)
            {
                ValidatePlaceholdersInElement(body, $"$.messages.{messageId}.body", null, variables);
            }
        }
    }

    private static void ValidatePlaceholdersInElement(
        JsonElement element,
        string path,
        IReadOnlySet<string>? inputs,
        IReadOnlyDictionary<uint, SvDefinition> variables)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            ValidatePlaceholders(element.GetString()!, path, inputs, variables);
            return;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                ValidatePlaceholdersInElement(child, path, inputs, variables);
            }

            return;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                ValidatePlaceholdersInElement(property.Value, path, inputs, variables);
            }
        }
    }

    private static void ValidatePlaceholders(
        string text,
        string path,
        IReadOnlySet<string>? inputs,
        IReadOnlyDictionary<uint, SvDefinition> variables)
    {
        var index = 0;
        while ((index = text.IndexOf("${", index, StringComparison.Ordinal)) >= 0)
        {
            var end = text.IndexOf('}', index + 2);
            if (end < 0)
            {
                throw new SimulatorConfigException(path, $"占位符未闭合：{text}");
            }

            var token = text[(index + 2)..end].Trim();
            if (token.StartsWith("input.", StringComparison.Ordinal))
            {
                var name = token["input.".Length..];
                if (inputs is null)
                {
                    throw new SimulatorConfigException(path, "消息模板不能引用 input 占位符，只能引用 sv 占位符。");
                }

                if (!inputs.Contains(name))
                {
                    throw new SimulatorConfigException(path, $"占位符引用了未定义的输入 '{name}'。");
                }
            }
            else if (token.StartsWith("sv.", StringComparison.Ordinal))
            {
                var reference = token["sv.".Length..];
                if (!uint.TryParse(reference, out var id) || !variables.ContainsKey(id))
                {
                    throw new SimulatorConfigException(path, $"占位符引用了未定义的 SV '{reference}'。");
                }
            }
            else
            {
                throw new SimulatorConfigException(path, $"未知占位符 '{token}'。");
            }

            index = end + 1;
        }
    }

    private static ConnectionConfig ParseConnection(JsonElement element, string path)
    {
        EnsureOnly(element, path, "role", "listenHost", "listenPort", "remoteHost", "remotePort", "deviceId");
        var role = RequireNonEmptyString(element, $"{path}.role");
        int deviceId = 1;
        if (element.TryGetProperty("deviceId", out var deviceIdElement))
        {
            deviceId = RequireInt(deviceIdElement, $"{path}.deviceId", 0, 65535);
        }

        if (role == "passive")
        {
            if (element.TryGetProperty("remoteHost", out _) || element.TryGetProperty("remotePort", out _))
            {
                throw new SimulatorConfigException(path, "passive 连接不允许 remoteHost/remotePort。");
            }

            var host = element.TryGetProperty("listenHost", out _) ? RequireNonEmptyString(element, $"{path}.listenHost") : "127.0.0.1";
            if (!element.TryGetProperty("listenPort", out var portElement))
            {
                throw new SimulatorConfigException($"{path}.listenPort", "passive 连接必须提供 listenPort。");
            }

            var port = RequireInt(portElement, $"{path}.listenPort", 1, 65535);
            return new ConnectionConfig(role, host, port, null, null, (ushort)deviceId);
        }

        if (role == "active")
        {
            if (element.TryGetProperty("listenHost", out _) || element.TryGetProperty("listenPort", out _))
            {
                throw new SimulatorConfigException(path, "active 连接不允许 listenHost/listenPort。");
            }

            var host = RequireNonEmptyString(element, $"{path}.remoteHost");
            if (!element.TryGetProperty("remotePort", out var portElement))
            {
                throw new SimulatorConfigException($"{path}.remotePort", "active 连接必须提供 remotePort。");
            }

            var port = RequireInt(portElement, $"{path}.remotePort", 1, 65535);
            return new ConnectionConfig(role, null, null, host, port, (ushort)deviceId);
        }

        throw new SimulatorConfigException($"{path}.role", $"role 只允许 passive/active，实际 '{role}'。");
    }

    private static void EnsureSvExists(uint id, IReadOnlyDictionary<uint, SvDefinition> variables, string path)
    {
        if (!variables.ContainsKey(id))
        {
            throw new SimulatorConfigException(path, $"引用了未定义的 SVID {id}。");
        }
    }

    private static JsonDocument ParseJson(string json, string path)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new SimulatorConfigException(path, $"JSON 解析失败：{ex.Message}");
        }
    }

    private static void EnsureObject(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new SimulatorConfigException(path, "必须是 JSON 对象。");
        }
    }

    private static void EnsureOnly(JsonElement element, string path, params string[] allowed)
    {
        var set = allowed.ToHashSet(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!set.Contains(property.Name))
            {
                throw new SimulatorConfigException($"{path}.{property.Name}", $"未知字段 '{property.Name}'。");
            }
        }
    }

    private static void EnsureString(JsonElement root, string path, string expected)
    {
        var actual = root.TryGetProperty(path[(path.LastIndexOf('.') + 1)..], out var element)
            ? element.ValueKind == JsonValueKind.String ? element.GetString()! : throw new SimulatorConfigException(path, $"必须是字符串 '{expected}'。")
            : throw new SimulatorConfigException(path, $"缺少必填字段，必须为 '{expected}'。");
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new SimulatorConfigException(path, $"必须为 '{expected}'，实际 '{actual}'。");
        }
    }

    private static void EnsureVersion(JsonElement root)
    {
        if (!root.TryGetProperty("version", out var versionElement) || versionElement.ValueKind != JsonValueKind.Number || !versionElement.TryGetInt32(out var version) || version != FormatVersion)
        {
            throw new SimulatorConfigException("$.version", $"version 必须为 {FormatVersion}。");
        }
    }

    private static string RequireNonEmptyString(JsonElement root, string path)
    {
        var name = path[(path.LastIndexOf('.') + 1)..];
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new SimulatorConfigException(path, "必须是字符串。");
        }

        var value = element.GetString()!;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new SimulatorConfigException(path, "不能为空。");
        }

        return value;
    }

    private static string RequireString(JsonElement root, string path)
    {
        var name = path[(path.LastIndexOf('.') + 1)..];
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
        {
            throw new SimulatorConfigException(path, "必须是字符串。");
        }

        return element.GetString()!;
    }

    private static string RequireStringValue(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            throw new SimulatorConfigException(path, "必须是字符串。");
        }

        return element.GetString()!;
    }

    private static JsonElement RequireObject(JsonElement root, string path)
    {
        var name = path[(path.LastIndexOf('.') + 1)..];
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            throw new SimulatorConfigException(path, "必须是 JSON 对象。");
        }

        return element;
    }

    private static bool RequireBool(JsonElement element, string path)
    {
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new SimulatorConfigException(path, "必须是 true/false。");
        }

        return element.GetBoolean();
    }

    private static int RequireInt(JsonElement element, string path, int min, int max)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value) || value < min || value > max)
        {
            throw new SimulatorConfigException(path, $"必须是 {min}–{max} 的整数。");
        }

        return value;
    }

    private static uint RequireUIntElement(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetUInt32(out var value))
        {
            throw new SimulatorConfigException(path, "必须是非负整数。");
        }

        return value;
    }

    private static uint RequireUInt(JsonElement root, string path)
    {
        var name = path[(path.LastIndexOf('.') + 1)..];
        if (!root.TryGetProperty(name, out var element))
        {
            throw new SimulatorConfigException(path, "缺少必填字段。");
        }

        return RequireUIntElement(element, path);
    }

    private static double RequireDouble(JsonElement element, string path)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var value) || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new SimulatorConfigException(path, "必须是有限数字。");
        }

        return value;
    }
}
