using System.Text.Json;
using OpenCim.Gem.EquipmentSim;

namespace OpenCIM.GEM.EquipmentSim.Tests;

public sealed class ConfigAndSvTests
{
    [Fact]
    public async Task LoadDeviceResolvesTypeVariablesEventsScenariosAndOverrides()
    {
        using var temp = new TempDirectory();
        var typePath = temp.File("loadport-gem.type.json");
        await File.WriteAllTextAsync(typePath, TestConfigs.LoadPortType());
        var devicePath = temp.File("eqp001.device.json");
        var port = TestPorts.Free();
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port, carrierOverride: "FOUP-0009"));

        var resolved = await SimulatorConfigLoader.LoadDeviceFileAsync(devicePath);
        Assert.Equal("loadport-gem", resolved.Type.Id);
        Assert.Equal("LP-SIM", resolved.Type.Identity.Mdln);
        Assert.Equal("1.0.0", resolved.Type.Identity.Softrev);
        Assert.Equal("EQP001", resolved.Instance.EqpNo);
        Assert.Equal("passive", resolved.Instance.Connection.Role);
        Assert.Equal(port, resolved.Instance.Connection.ListenPort);
        Assert.Equal(7, resolved.Type.Variables.Count);

        var controlState = resolved.Type.Variables.Single(v => v.Name == "ControlState");
        Assert.Equal("controlState", controlState.Builtin);
        Assert.False(controlState.Editable);
        Assert.Equal(2001u, controlState.Id);

        var carrierId = resolved.Type.Variables.Single(v => v.Id == 3001);
        Assert.Equal(SvType.Ascii, carrierId.Type);
        Assert.Equal(20, carrierId.Range!.MaxLength);
        Assert.Equal("LoadPort", carrierId.Group);
        Assert.Equal("FOUP-0001", carrierId.DefaultValue.Value);

        var portNo = resolved.Type.Variables.Single(v => v.Id == 3004);
        Assert.Equal(SvType.UInt4, portNo.Type);
        Assert.Equal(1, portNo.Range?.Min);
        Assert.Equal(4, portNo.Range?.Max);

        Assert.Equal(6001u, resolved.Type.Events["carrierArrived"].Ceid);
        Assert.Equal(101u, resolved.Type.Events["carrierArrived"].Reports.Single().RptId);
        Assert.Equal([3001u, 3002u], resolved.Type.Events["carrierArrived"].Reports.Single().Variables);

        var station = resolved.Type.Stations["LP1"];
        Assert.Equal("loadport", station.Kind);
        Assert.Equal(3003u, station.OccupiedSv);
        Assert.Equal("lp1.carrierArrived", station.Scenarios["carrierArrived"]);

        var scenario = resolved.Type.Scenarios["lp1.carrierArrived"];
        Assert.Equal("select", scenario.Inputs.Single().Kind);
        Assert.Equal(new[] { "FOUP-0001", "FOUP-0002" }, scenario.Inputs.Single().Options!);
        Assert.Equal(5, scenario.Steps.Count);

        var svStore = new SvStore(resolved.Type.Variables, resolved.Instance.Overrides);
        var view = svStore.Get(3001);
        Assert.Equal("FOUP-0009", view.Value.GetString());
        Assert.Equal("FOUP-0009", view.DefaultValue.GetString());

    }

    [Fact]
    public async Task InvalidConfigsAreRejectedWithJsonPath()
    {
        using var temp = new TempDirectory();
        var port = TestPorts.Free();
        var devicePath = temp.File("eqp.device.json");
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port));

        async Task<string> LoadWithType(string typeJson)
        {
            await File.WriteAllTextAsync(temp.File("loadport-gem.type.json"), typeJson);
            try
            {
                await SimulatorConfigLoader.LoadDeviceFileAsync(devicePath);
                return string.Empty;
            }
            catch (SimulatorConfigException ex)
            {
                return ex.Path;
            }
        }

        var baseType = TestConfigs.LoadPortType();
        Assert.Equal("$.unexpected", await LoadWithType(baseType.Replace("\"format\": \"eap-sim-device-type\",", "\"format\": \"eap-sim-device-type\", \"unexpected\": 1,", StringComparison.Ordinal)));
        Assert.Equal("$.variables", await LoadWithType(baseType.Replace(
            """{ "id": 3004, "name": "LP1.PortNo", "type": "uint4", "default": 1, "range": { "min": 1, "max": 4 }, "editable": true, "group": "LoadPort" }""",
            """{ "id": 3004, "name": "LP1.PortNo", "type": "uint4", "default": 1, "range": { "min": 1, "max": 4 }, "editable": true, "group": "LoadPort" }, { "id": 3004, "name": "Dup", "type": "uint4", "default": 1, "editable": true }""",
            StringComparison.Ordinal)));
        Assert.Equal("$.variables[6].default", await LoadWithType(baseType.Replace("\"default\": 1, \"range\"", "\"default\": 9, \"range\"", StringComparison.Ordinal)));
        Assert.Equal("$.events.dup.ceid", await LoadWithType(baseType.Replace(
            "\"equipmentOffline\": { \"ceid\": 1, \"reports\": [] },",
            "\"equipmentOffline\": { \"ceid\": 1, \"reports\": [] }, \"dup\": { \"ceid\": 1, \"reports\": [] },",
            StringComparison.Ordinal)));
        Assert.Equal("$.events.carrierArrived.reports[0].variables[0]", await LoadWithType(baseType.Replace(
            "\"variables\": [3001, 3002]",
            "\"variables\": [9999, 3002]",
            StringComparison.Ordinal)));
        Assert.Equal("$.scenarios[0].steps[3].event", await LoadWithType(baseType.Replace(
            "{ \"action\": \"report\", \"event\": \"carrierArrived\" }",
            "{ \"action\": \"report\", \"event\": \"missingEvent\" }",
            StringComparison.Ordinal)));
        Assert.Equal("$.scenarios[0].inputs[0].default", await LoadWithType(baseType.Replace(
            "\"default\": \"FOUP-0001\", \"options\"",
            "\"default\": \"FOUP-9999\", \"options\"",
            StringComparison.Ordinal)));
        Assert.Equal("$.messages.bad.body.list[0].unknownType", await LoadWithType(baseType.Replace(
            "\"stations\": [",
            "\"messages\": { \"bad\": { \"stream\": 6, \"function\": 11, \"body\": { \"list\": [ { \"unknownType\": 1 } ] } } }, \"stations\": [",
            StringComparison.Ordinal)));

        await File.WriteAllTextAsync(temp.File("loadport-gem.type.json"), baseType);
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port, carrierOverride: "TOO-LONG-CARRIER-ID-12345"));
        var ex = await Assert.ThrowsAsync<SimulatorConfigException>(() => SimulatorConfigLoader.LoadDeviceFileAsync(devicePath));
        Assert.Contains("overrides.variables.3001", ex.Path, StringComparison.Ordinal);

        File.Delete(temp.File("loadport-gem.type.json"));
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port));
        var missing = await Assert.ThrowsAsync<FileNotFoundException>(() => SimulatorConfigLoader.LoadDeviceFileAsync(devicePath));
        Assert.Contains("loadport-gem.type.json", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExtendsMergesParentAndChildAndRejectsCycles()
    {
        using var temp = new TempDirectory();
        var basePath = temp.File("base.type.json");
        await File.WriteAllTextAsync(basePath, """
        {
          "format": "eap-sim-device-type",
          "version": 1,
          "id": "base",
          "identity": { "mdln": "BASE-1", "softrev": "1.0.0" },
          "variables": [
            { "id": 3100, "name": "BaseVar", "type": "uint4", "default": 7, "editable": true }
          ],
          "scenarios": [
            {
              "id": "base.scenario",
              "label": "基础场景",
              "steps": [ { "action": "log", "message": "base" } ]
            }
          ]
        }
        """);
        var childPath = temp.File("child.type.json");
        await File.WriteAllTextAsync(childPath, """
        {
          "format": "eap-sim-device-type",
          "version": 1,
          "id": "child",
          "extends": "base.type.json",
          "identity": { "softrev": "2.0.0" },
          "variables": [
            { "id": 3101, "name": "ChildVar", "type": "bool", "default": true, "editable": true }
          ],
          "scenarios": [
            {
              "id": "child.scenario",
              "label": "子场景",
              "steps": [ { "action": "log", "message": "child" } ]
            }
          ]
        }
        """);
        var devicePath = temp.File("device.json");
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig("child.type.json", TestPorts.Free()));

        var resolved = await SimulatorConfigLoader.LoadDeviceFileAsync(devicePath);
        Assert.Equal("child", resolved.Type.Id);
        Assert.Equal("BASE-1", resolved.Type.Identity.Mdln);
        Assert.Equal("2.0.0", resolved.Type.Identity.Softrev);
        Assert.Contains(resolved.Type.Variables, v => v.Id == 3100 && v.Name == "BaseVar");
        Assert.Contains(resolved.Type.Variables, v => v.Id == 3101 && v.Name == "ChildVar");
        Assert.Contains("base.scenario", resolved.Type.Scenarios.Keys);
        Assert.Contains("child.scenario", resolved.Type.Scenarios.Keys);
        Assert.Contains("equipmentOffline", resolved.Type.Events.Keys);

        await File.WriteAllTextAsync(basePath, """
        {
          "format": "eap-sim-device-type",
          "version": 1,
          "id": "base",
          "extends": "child.type.json"
        }
        """);
        var cycle = await Assert.ThrowsAsync<SimulatorConfigException>(() => SimulatorConfigLoader.LoadDeviceFileAsync(devicePath));
        Assert.Equal("$.extends", cycle.Path);
    }

    [Fact]
    public void SvStoreValidatesTypeOptionalRangeReadonlyAndReset()
    {
        var definitions = new List<SvDefinition>
        {
            new(1, "Count", SvType.UInt4, new SvValue(SvType.UInt4, 2u), new SvRange(1, 10, null, null), true, null, "Numeric"),
            new(2, "FreeNumber", SvType.Int4, new SvValue(SvType.Int4, 100), null, true, null, "Numeric"),
            new(3, "Name", SvType.Ascii, new SvValue(SvType.Ascii, "AB"), new SvRange(null, null, 1, 4), true, null, "Text"),
            new(4, "Mode", SvType.Ascii, new SvValue(SvType.Ascii, "AUTO"), null, true, null, "Text"),
            new(5, "Flag", SvType.Boolean, new SvValue(SvType.Boolean, false), null, true, null, null),
            new(6, "Blob", SvType.Binary, new SvValue(SvType.Binary, new byte[] { 1, 2 }), new SvRange(null, null, 1, 3), true, null, null),
            new(7, "State", SvType.Ascii, new SvValue(SvType.Ascii, "OFF-LINE"), null, false, "controlState", "State"),
        };
        var store = new SvStore(definitions, new Dictionary<uint, SvValue> { [4] = new SvValue(SvType.Ascii, "OVER") });
        Assert.Equal("OVER", store.Get(4).Value.GetString());
        Assert.Equal("OVER", store.Get(4).DefaultValue.GetString());

        store.Set(1, new SvValue(SvType.UInt4, 10u));
        Assert.Equal(10u, store.Get(1).Value.GetUInt32());
        Assert.Equal("sv_invalid", Assert.Throws<SimulatorOperationException>(() => store.Set(1, new SvValue(SvType.UInt4, 11u))).Code);
        Assert.Equal("sv_invalid", Assert.Throws<SimulatorOperationException>(() => store.Set(1, new SvValue(SvType.UInt4, 0u))).Code);
        Assert.Equal("sv_invalid", Assert.Throws<SimulatorOperationException>(() => store.Set(3, new SvValue(SvType.Ascii, "ABCDE"))).Code);
        Assert.Equal("sv_invalid", Assert.Throws<SimulatorOperationException>(() => store.Set(3, new SvValue(SvType.Ascii, ""))).Code);
        store.Set(2, new SvValue(SvType.Int4, int.MaxValue));
        Assert.Equal(int.MaxValue, store.Get(2).Value.GetInt32());
        Assert.Equal("sv_readonly", Assert.Throws<SimulatorOperationException>(() => store.Set(7, new SvValue(SvType.Ascii, "X"))).Code);
        Assert.Equal("sv_readonly", Assert.Throws<SimulatorOperationException>(() => store.Reset(7)).Code);
        Assert.Equal("sv_not_found", Assert.Throws<SimulatorOperationException>(() => store.Get(99)).Code);

        store.Set(1, new SvValue(SvType.UInt4, 5u));
        Assert.Equal(2u, store.Reset(1).Value.GetUInt32());
        store.SetBuiltin("controlState", "ON-LINE LOCAL");
        Assert.Equal("ON-LINE LOCAL", store.Get(7).Value.GetString());

        Assert.Throws<SimulatorConfigException>(() => SvValue.Parse(SvType.UInt4, JsonDocument.Parse("4294967296").RootElement, "$.x"));
        Assert.Throws<SimulatorConfigException>(() => SvValue.Parse(SvType.Ascii, JsonDocument.Parse("123").RootElement, "$.x"));
        Assert.Throws<SimulatorConfigException>(() => SvValue.Parse(SvType.Binary, JsonDocument.Parse("[0,256]").RootElement, "$.x"));
    }
}
