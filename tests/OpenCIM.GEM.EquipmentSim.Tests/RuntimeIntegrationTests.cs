using System.Text.Json;
using OpenCim.Gem.EquipmentSim.Cli;

namespace OpenCIM.GEM.EquipmentSim.Tests;

public sealed class RuntimeIntegrationTests
{
    [Fact]
    public async Task DeviceRunsStateMachineScenariosSvAndReportsOverRealConnector()
    {
        using var temp = new TempDirectory();
        using var runtimeScope = new RuntimeScope(temp.File("runtime"));
        var port = TestPorts.Free();
        var typePath = temp.File("loadport-gem.type.json");
        await File.WriteAllTextAsync(typePath, TestConfigs.LoadPortType(includeMessageTemplate: true));
        var devicePath = temp.File("eqp001.device.json");
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port));
        var instance = "sim-e2e-" + Guid.NewGuid().ToString("N")[..8];

        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, devicePath, temp.File("device.jsonl"), Port: 0));
        using var client = HostClient.Connect(instance);

        var initial = await client.GetStatusAsync();
        Assert.Equal("EQP001", initial.EqpNo);
        Assert.Equal("loadport-gem", initial.TypeId);
        Assert.Equal("LP-SIM", initial.Mdln);
        Assert.Equal("1.0.0", initial.Softrev);
        Assert.Equal("NotConnected", initial.HsmsState);
        Assert.Equal("WAIT CR FROM HOST", initial.Communications);
        Assert.Equal("EQUIPMENT OFF-LINE", initial.Control);
        Assert.Equal("IDLE", initial.Processing);
        var station = initial.Stations.Single();
        Assert.Equal("LP1", station.Id);
        Assert.False(station.Occupied);
        Assert.Equal("FOUP-0001", station.CarrierId);
        Assert.Contains(initial.Scenarios, s => s.Id == "lp1.carrierArrived");
        Assert.Contains(initial.Scenarios, s => s.Id == "lp1.customBarcode");

        await using var hostPeer = new TestHostPeer(port);
        await hostPeer.StartAsync();
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).HsmsState == "Selected",
            "device HSMS did not become Selected");

        Assert.Equal("WAIT CR FROM HOST", (await client.GetStatusAsync()).Communications);

        // 建链：主机 S1F13 -> 设备 S1F14 COMMACK=0 -> COMMUNICATING
        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("EstablishComm")).Status);
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Communications == "COMMUNICATING",
            "device did not enter COMMUNICATING");
        var tx = await client.ReadLogsAsync("tx", 500, 0);
        var s1f14 = tx.Entries.Last(e => e.Header?.Stream == 1 && e.Header?.Function == 14);
        Assert.Equal("reply", s1f14.Source);
        Assert.Equal(0, FirstBodyByte(s1f14.Body, 0));
        Assert.Equal("LP-SIM", s1f14.Body!.Value.GetProperty("list")[1].GetProperty("list")[0].GetProperty("ascii").GetString());
        Assert.Equal("1.0.0", s1f14.Body.Value.GetProperty("list")[1].GetProperty("list")[1].GetProperty("ascii").GetString());

        // 操作员上线：AttemptOnline -> 发 S1F1 -> 主机 SecsSim 自动回 S1F2 -> ON-LINE LOCAL
        var online = await client.OperatorAsync("online");
        Assert.Equal("ATTEMPT ON-LINE", online.Control);
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Control == "ON-LINE LOCAL",
            "device did not enter ON-LINE LOCAL after S1F2");
        var txOnline = await client.ReadLogsAsync("tx", 500, 0);
        Assert.Contains(txOnline.Entries, e => e.Header?.Stream == 1 && e.Header?.Function == 1 && e.Source == "operator");
        var stateLogs = await client.ReadLogsAsync("state", 500, 0);
        Assert.Contains(stateLogs.Entries, e => e.Model == "control" && e.From == "ATTEMPT ON-LINE" && e.To == "ON-LINE LOCAL" && e.Event == "controlStateLocal");
        await Wait.UntilAsync(
            async () =>
            {
                var entries = await client.ReadLogsAsync("tx", 500, 0);
                return entries.Entries.Any(e => e.Source == "event" && e.Name == "controlStateLocal" && EventCeid(e.Body) == 2);
            },
            "device did not send controlStateLocal event");
        Assert.Contains((await client.ListSvsAsync()), sv => sv.Id == 2001 && sv.Value.GetString() == "ON-LINE LOCAL");
        Assert.Contains((await client.ListSvsAsync()), sv => sv.Id == 2002 && sv.Value.GetString() == "COMMUNICATING");

        // 场景：载具到达 -> 更新 SV + 发配置化的 S6F11 条码/到达报告
        var run = await client.RunScenarioAsync("lp1.carrierArrived", new Dictionary<string, string?> { ["carrierId"] = "FOUP-0002" });
        Assert.Equal("lp1.carrierArrived", run.ScenarioId);
        Assert.Equal(5, run.StepsExecuted);
        var svs = await client.ListSvsAsync();
        Assert.True(svs.Single(sv => sv.Id == 3003).Value.GetBoolean());
        Assert.Equal("FOUP-0002", svs.Single(sv => sv.Id == 3001).Value.GetString());
        Assert.Equal("BC-FOUP-0002", svs.Single(sv => sv.Id == 3002).Value.GetString());
        var afterArrived = await client.GetStatusAsync();
        var occupied = afterArrived.Stations.Single();
        Assert.True(occupied.Occupied);
        Assert.Equal("FOUP-0002", occupied.CarrierId);
        Assert.Equal("BC-FOUP-0002", occupied.Barcode);

        await Wait.UntilAsync(
            async () =>
            {
                var page = await client.ReadLogsAsync("tx", 500, 0);
                return page.Entries.Any(e => e.Source == "event" && e.Name == "carrierArrived"
                    && e.Header?.Stream == 6 && e.Header?.Function == 11);
            },
            "device did not send carrierArrived S6F11");
        var eventEntry = (await client.ReadLogsAsync("tx", 500, 0)).Entries
            .Last(e => e.Source == "event" && e.Name == "carrierArrived");
        Assert.Equal(6001u, EventCeid(eventEntry.Body));
        var reports = eventEntry.Body!.Value.GetProperty("list")[2].GetProperty("list");
        Assert.Equal(101u, reports[0].GetProperty("list")[0].GetProperty("uint4").GetUInt32());
        var values = reports[0].GetProperty("list")[1].GetProperty("list");
        Assert.Equal("FOUP-0002", values[0].GetProperty("ascii").GetString());
        Assert.Equal("BC-FOUP-0002", values[1].GetProperty("ascii").GetString());

        // 自定义消息模板：${sv.N} 解析后按配置 SxFy/body 发送
        Assert.Equal(1, (await client.RunScenarioAsync("lp1.customBarcode", null)).StepsExecuted);
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Source == "scenario" && e.Name == "barcodeMessage"),
            "custom message template was not sent");
        var custom = (await client.ReadLogsAsync("tx", 500, 0)).Entries.Last(e => e.Source == "scenario" && e.Name == "barcodeMessage");
        var customBody = custom.Body!.Value.GetProperty("list");
        Assert.Equal("BARCODE", customBody[0].GetProperty("ascii").GetString());
        Assert.Equal("FOUP-0002", customBody[1].GetProperty("ascii").GetString());
        Assert.Equal("BC-FOUP-0002", customBody[2].GetProperty("ascii").GetString());

        // S1F3/S1F4 读 SV；S1F1/S1F2 在线识别
        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("QueryCarrierId")).Status);
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Header?.Stream == 1 && e.Header?.Function == 4),
            "device did not reply S1F4");
        var s1f4 = (await client.ReadLogsAsync("tx", 500, 0)).Entries.Last(e => e.Header?.Stream == 1 && e.Header?.Function == 4);
        Assert.Equal("FOUP-0002", s1f4.Body!.Value.GetProperty("list")[0].GetProperty("ascii").GetString());

        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("AreYouThere")).Status);
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Header?.Stream == 1 && e.Header?.Function == 2 && e.Source == "reply"),
            "device did not reply S1F2 to S1F1");
        var s1f2 = (await client.ReadLogsAsync("tx", 500, 0)).Entries.Last(e => e.Header?.Stream == 1 && e.Header?.Function == 2 && e.Source == "reply");
        Assert.Equal("LP-SIM", s1f2.Body!.Value.GetProperty("list")[0].GetProperty("ascii").GetString());

        // 操作员切 REMOTE
        var remote = await client.OperatorAsync("remote");
        Assert.Equal("ON-LINE REMOTE", remote.Control);
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Source == "event" && e.Name == "controlStateRemote"),
            "device did not send controlStateRemote event");

        // 主机 S1F15 -> HOST OFF-LINE + EquipmentOffline 事件；S1F17 -> ON-LINE 保持 REMOTE。
        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("RequestOffline")).Status);
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Control == "HOST OFF-LINE",
            "device did not enter HOST OFF-LINE");
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Header?.Stream == 1 && e.Header?.Function == 16),
            "device did not reply S1F16");
        var s1f16 = (await client.ReadLogsAsync("tx", 500, 0)).Entries.Last(e => e.Header?.Stream == 1 && e.Header?.Function == 16);
        Assert.Equal(0, FirstBodyByte(s1f16.Body, 0));
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Source == "event" && e.Name == "equipmentOffline" && EventCeid(e.Body) == 1),
            "device did not send equipmentOffline event");

        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("RequestOnline")).Status);
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Control == "ON-LINE REMOTE",
            "device did not return to ON-LINE REMOTE");
        var s1f18 = (await client.ReadLogsAsync("tx", 500, 0)).Entries.Last(e => e.Header?.Stream == 1 && e.Header?.Function == 18);
        Assert.Equal(0, FirstBodyByte(s1f18.Body, 0));

        // 重复 S1F17 已在线 -> ONLACK=2
        Assert.Equal(OpenCim.Secs.Connector.SendStatus.Queued, (await hostPeer.SendAsync("RequestOnline")).Status);
        await Wait.UntilAsync(
            async () =>
            {
                var entries = (await client.ReadLogsAsync("tx", 500, 0)).Entries
                    .Where(e => e.Header?.Stream == 1 && e.Header?.Function == 18)
                    .ToList();
                return entries.Count >= 2 && FirstBodyByte(entries[^1].Body, 0) == 2;
            },
            "device did not reply ONLACK=2 when already ON-LINE");
        Assert.Equal("ON-LINE REMOTE", (await client.GetStatusAsync()).Control);

        // SV 实时编辑/范围/只读/重置
        var edited = await client.SetSvAsync(3001, "\"EDITED-001\"");
        Assert.Equal("EDITED-001", edited.Value.GetString());
        Assert.Equal("EDITED-001", (await client.ListSvsAsync()).Single(sv => sv.Id == 3001).Value.GetString());
        var readonlyError = await Assert.ThrowsAsync<CliException>(() => client.SetSvAsync(2001, "\"X\""));
        Assert.Equal("sv_readonly", readonlyError.Code);
        var rangeError = await Assert.ThrowsAsync<CliException>(() => client.SetSvAsync(3001, "\"123456789012345678901\""));
        Assert.Equal("sv_invalid", rangeError.Code);
        var numericRangeError = await Assert.ThrowsAsync<CliException>(() => client.SetSvAsync(3004, "5"));
        Assert.Equal("sv_invalid", numericRangeError.Code);
        Assert.Equal(2u, (await client.SetSvAsync(3004, "2")).Value.GetUInt32());
        Assert.False((await client.SetSvAsync(3003, "false")).Value.GetBoolean());
        Assert.Equal("FOUP-0001", (await client.ResetSvAsync(3001)).Value.GetString());

        // 取走载具场景
        Assert.Equal(5, (await client.RunScenarioAsync("lp1.carrierRemoved", null)).StepsExecuted);
        var removedSvs = await client.ListSvsAsync();
        Assert.False(removedSvs.Single(sv => sv.Id == 3003).Value.GetBoolean());
        Assert.Equal(string.Empty, removedSvs.Single(sv => sv.Id == 3001).Value.GetString());
        var removed = await client.GetStatusAsync();
        Assert.False(removed.Stations.Single().Occupied);
        await Wait.UntilAsync(
            async () => (await client.ReadLogsAsync("tx", 500, 0)).Entries.Any(e => e.Source == "event" && e.Name == "carrierRemoved" && EventCeid(e.Body) == 6002),
            "device did not send carrierRemoved event");

        // 断开：通信进入 NOT COMMUNICATING
        await hostPeer.CloseAsync();
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).HsmsState == "NotConnected",
            "device did not observe TCP disconnect");
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Communications == "NOT COMMUNICATING",
            "device did not enter NOT COMMUNICATING after disconnect");
        Assert.Contains((await client.ListSvsAsync()), sv => sv.Id == 2002 && sv.Value.GetString() == "NOT COMMUNICATING");

        await server.StopAsync();
        Assert.Null(RuntimeStore.ReadMetadata(instance));
        Assert.True(File.Exists(temp.File("device.jsonl")));
    }

    private static uint EventCeid(JsonElement? body)
    {
        Assert.NotNull(body);
        return body!.Value.GetProperty("list")[1].GetProperty("uint4").GetUInt32();
    }

    private static byte FirstBodyByte(JsonElement? body, int index)
    {
        Assert.NotNull(body);
        var root = body!.Value;
        if (root.TryGetProperty("binary", out var direct))
        {
            return direct[index].GetByte();
        }

        return root.GetProperty("list")[0].GetProperty("binary")[index].GetByte();
    }
}
