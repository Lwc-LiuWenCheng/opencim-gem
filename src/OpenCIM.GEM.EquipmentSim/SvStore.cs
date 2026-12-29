using System.Text.Json;

namespace OpenCim.Gem.EquipmentSim;

public sealed record SvView(
    uint Id,
    string Name,
    string Type,
    JsonElement Value,
    JsonElement DefaultValue,
    SvRange? Range,
    bool Editable,
    string? Builtin,
    string? Group);

/// <summary>SV 运行时存储：类型/范围校验、默认值重置、内置状态 SV 只读维护。</summary>
public sealed class SvStore
{
    private readonly object _gate = new();
    private readonly Dictionary<uint, SvEntry> _entries = [];
    private readonly Dictionary<string, uint> _byName = new(StringComparer.Ordinal);

    public SvStore(IReadOnlyList<SvDefinition> definitions, IReadOnlyDictionary<uint, SvValue>? overrides = null)
    {
        foreach (var definition in definitions)
        {
            if (_entries.ContainsKey(definition.Id))
            {
                throw new SimulatorConfigException("$.variables", $"重复的 SVID {definition.Id}。");
            }

            if (_byName.ContainsKey(definition.Name))
            {
                throw new SimulatorConfigException("$.variables", $"重复的变量名 '{definition.Name}'。");
            }

            var effectiveDefault = overrides is not null && overrides.TryGetValue(definition.Id, out var overriddenValue)
                ? overriddenValue
                : definition.DefaultValue;
            definition.ValidateValue(effectiveDefault, $"$.variables[{definition.Name}]");
            _entries[definition.Id] = new SvEntry(definition, effectiveDefault);
            _byName[definition.Name] = definition.Id;
        }

        if (overrides is not null)
        {
            foreach (var (id, _) in overrides)
            {
                if (!_entries.ContainsKey(id))
                {
                    throw new SimulatorConfigException("$.overrides.variables", $"覆盖了不存在的 SVID {id}。");
                }
            }
        }
    }

    public IReadOnlyList<SvView> List()
    {
        lock (_gate)
        {
            return _entries.Values
                .OrderBy(entry => entry.Definition.Id)
                .Select(entry => entry.ToView())
                .ToList();
        }
    }

    public SvView Get(uint id)
    {
        lock (_gate)
        {
            return (TryGetEntry(id) ?? throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。")).ToView();
        }
    }

    public SvView Set(uint id, SvValue value)
    {
        lock (_gate)
        {
            var entry = TryGetEntry(id) ?? throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。");
            if (!entry.Definition.Editable)
            {
                throw new SimulatorOperationException("sv_readonly", $"SVID {id}（{entry.Definition.Name}）为只读变量。");
            }

            try
            {
                entry.Definition.ValidateValue(value, $"sv.{id}");
            }
            catch (SimulatorConfigException ex)
            {
                throw new SimulatorOperationException("sv_invalid", ex.Message);
            }

            entry.Current = value;
            return entry.ToView();
        }
    }

    public SvView Reset(uint id)
    {
        lock (_gate)
        {
            var entry = TryGetEntry(id) ?? throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。");
            if (!entry.Definition.Editable)
            {
                throw new SimulatorOperationException("sv_readonly", $"SVID {id}（{entry.Definition.Name}）为只读变量。");
            }

            entry.Current = entry.EffectiveDefault;
            return entry.ToView();
        }
    }

    public SvValue GetValue(uint id)
    {
        lock (_gate)
        {
            return (TryGetEntry(id) ?? throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。")).Current;
        }
    }

    public void SetBuiltin(string builtinKind, string value)
    {
        lock (_gate)
        {
            var entry = _entries.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.Definition.Builtin, builtinKind, StringComparison.Ordinal));
            if (entry is not null)
            {
                entry.Current = new SvValue(SvType.Ascii, value);
            }
        }
    }

    internal bool TryGetValue(uint id, out SvValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(id, out var entry))
            {
                value = entry.Current;
                return true;
            }

            value = null!;
            return false;
        }
    }

    private SvEntry? TryGetEntry(uint id) => _entries.GetValueOrDefault(id);

    private sealed class SvEntry(SvDefinition definition, SvValue effectiveDefault)
    {
        public SvDefinition Definition { get; } = definition;

        public SvValue EffectiveDefault { get; } = effectiveDefault;

        public SvValue Current { get; set; } = effectiveDefault;

        public SvView ToView() => new(
            Definition.Id,
            Definition.Name,
            SvTypeText.Name(Definition.Type),
            Current.ToJsonElement(),
            EffectiveDefault.ToJsonElement(),
            Definition.Range,
            Definition.Editable,
            Definition.Builtin,
            Definition.Group);
    }
}
