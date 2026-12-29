using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCim.Gem.EquipmentSim.Cli;

namespace OpenCIM.GEM.EquipmentSim.Tests;

public sealed class CliMcpUiTests
{
    [Fact]
    public async Task HostCliMcpUiAndSseExposeTheSameSingleDevice()
    {
        using var temp = new TempDirectory();
        using var runtimeScope = new RuntimeScope(temp.File("runtime"));
        var port = TestPorts.Free();
        await File.WriteAllTextAsync(temp.File("loadport-gem.type.json"), TestConfigs.LoadPortType(includeMessageTemplate: true));
        var devicePath = temp.File("eqp001.device.json");
        await File.WriteAllTextAsync(devicePath, TestConfigs.DeviceConfig(passivePort: port));
        var instance = "sim-cli-" + Guid.NewGuid().ToString("N")[..8];
        var logPath = temp.File("device.jsonl");

        await using var server = await HostServer.StartAsync(
            new HostServerOptions(instance, devicePath, logPath, 0));
        using var client = HostClient.Connect(instance);
        var metadata = RuntimeStore.ReadMetadata(instance)!;
        using var http = new HttpClient { BaseAddress = new Uri(metadata.Url), Timeout = TimeSpan.FromSeconds(10) };

        // 静态 UI 与鉴权
        using (var index = await http.GetAsync("/"))
        {
            Assert.Equal(HttpStatusCode.OK, index.StatusCode);
            Assert.Contains("eapsim", (await index.Content.ReadAsStringAsync()).ToLowerInvariant(), StringComparison.Ordinal);
        }

        using (var script = await http.GetAsync("/app.js"))
        {
            Assert.Equal(HttpStatusCode.OK, script.StatusCode);
            var js = await script.Content.ReadAsStringAsync();
            Assert.Contains("/api/svs", js, StringComparison.Ordinal);
            Assert.Contains("/api/logs/stream", js, StringComparison.Ordinal);
            Assert.Contains("/api/operator/", js, StringComparison.Ordinal);
        }

        using (var style = await http.GetAsync("/style.css"))
        {
            Assert.Equal(HttpStatusCode.OK, style.StatusCode);
            Assert.Equal("text/css", style.Content.Headers.ContentType?.MediaType ?? string.Empty);
        }

        using (var unauthorized = await http.GetAsync("/api/status"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            var envelope = JsonAssert.ParseEnvelope(await unauthorized.Content.ReadAsStringAsync());
            Assert.Equal("unauthorized", JsonAssert.Error(envelope).GetProperty("code").GetString());
        }

        // SSE：先建立流，再改 SV，应收到 sv 事件
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", metadata.Token);
        var snapshot = await client.ReadLogsAsync(null, 200, 0);
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var sseResponse = await http.GetAsync($"api/logs/stream?afterSeq={snapshot.NextSeq}", HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResponse.StatusCode);
        Assert.Equal("text/event-stream", sseResponse.Content.Headers.ContentType?.MediaType ?? string.Empty);
        await using var sseStream = await sseResponse.Content.ReadAsStreamAsync(sseCts.Token);
        using var sseReader = new StreamReader(sseStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        var sseTask = sseReader.ReadLineAsync(sseCts.Token).AsTask();
        var edited = await client.SetSvAsync(3001, "\"FOUP-SSE\"");
        Assert.Equal("FOUP-SSE", edited.Value.GetString());
        var sawSv = false;
        while (!sseCts.IsCancellationRequested)
        {
            var line = await sseReader.ReadLineAsync(sseCts.Token);
            if (line is null)
            {
                break;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal)
                && line.Contains("\"kind\":\"sv\"", StringComparison.Ordinal)
                && line.Contains("FOUP-SSE", StringComparison.Ordinal))
            {
                sawSv = true;
                break;
            }
        }

        Assert.True(sawSv, "SSE did not push the SV change entry");
        _ = sseTask;
        await client.ResetSvAsync(3001);

        // 连接 Host peer 建立通信，便于 CLI operator 测试
        await using var hostPeer = new TestHostPeer(port);
        await hostPeer.StartAsync();
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).HsmsState == "Selected",
            "device HSMS not selected for CLI test");
        await hostPeer.SendAsync("EstablishComm");
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Communications == "COMMUNICATING",
            "device not COMMUNICATING for CLI test");

        // CLI 线程内调用
        var validateOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["validate", devicePath], validateOut, TextWriter.Null));
        var validateData = JsonAssert.Data(JsonAssert.ParseEnvelope(validateOut.ToString()));
        Assert.Equal("EQP001", validateData.GetProperty("eqpNo").GetString());
        Assert.Equal("loadport-gem", validateData.GetProperty("typeId").GetString());

        var statusOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["status", "--instance", instance], statusOut, TextWriter.Null));
        Assert.Equal("LP-SIM", JsonAssert.Data(JsonAssert.ParseEnvelope(statusOut.ToString())).GetProperty("mdln").GetString());

        var svListOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["sv", "list", "--instance", instance], svListOut, TextWriter.Null));
        var svList = JsonAssert.Data(JsonAssert.ParseEnvelope(svListOut.ToString())).GetProperty("svs");
        Assert.Equal(7, svList.GetArrayLength());

        var svSetOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["sv", "set", "3004", "3", "--instance", instance], svSetOut, TextWriter.Null));
        Assert.Equal(3u, JsonAssert.Data(JsonAssert.ParseEnvelope(svSetOut.ToString())).GetProperty("value").GetUInt32());

        var scenarioListOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["scenario", "list", "--instance", instance], scenarioListOut, TextWriter.Null));
        Assert.Equal(3, JsonAssert.Data(JsonAssert.ParseEnvelope(scenarioListOut.ToString())).GetProperty("scenarios").GetArrayLength());

        var scenarioRunOut = new StringWriter();
        Assert.Equal(
            0,
            await CliApp.RunAsync(["scenario", "run", "lp1.carrierArrived", "--input", "carrierId=FOUP-0002", "--instance", instance], scenarioRunOut, TextWriter.Null));
        Assert.Equal(5, JsonAssert.Data(JsonAssert.ParseEnvelope(scenarioRunOut.ToString())).GetProperty("stepsExecuted").GetInt32());

        var onlineOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["operator", "online", "--instance", instance], onlineOut, TextWriter.Null));
        await Wait.UntilAsync(
            async () => (await client.GetStatusAsync()).Control == "ON-LINE LOCAL",
            "CLI operator online did not reach ON-LINE LOCAL");

        var logsOut = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["logs", "--kind", "tx", "--limit", "5", "--pretty", "--instance", instance], logsOut, TextWriter.Null));
        var logsData = JsonAssert.Data(JsonAssert.ParseEnvelope(logsOut.ToString()));
        var totalTx = logsData.GetProperty("total").GetInt32();
        Assert.True(totalTx >= 1);
        Assert.Equal(Math.Min(5, totalTx), logsData.GetProperty("entries").GetArrayLength());

        var badCmd = new StringWriter();
        Assert.Equal(2, await CliApp.RunAsync(["nope"], badCmd, TextWriter.Null));
        Assert.Equal("usage_error", JsonAssert.Error(JsonAssert.ParseEnvelope(badCmd.ToString())).GetProperty("code").GetString());

        var missingSvOut = new StringWriter();
        Assert.Equal(3, await CliApp.RunAsync(["sv", "get", "9999", "--instance", instance], missingSvOut, TextWriter.Null));
        Assert.Equal("sv_not_found", JsonAssert.Error(JsonAssert.ParseEnvelope(missingSvOut.ToString())).GetProperty("code").GetString());

        var notStartedOut = new StringWriter();
        Assert.Equal(4, await CliApp.RunAsync(["status", "--instance", "missing-instance"], notStartedOut, TextWriter.Null));
        Assert.Equal("not_started", JsonAssert.Error(JsonAssert.ParseEnvelope(notStartedOut.ToString())).GetProperty("code").GetString());

        var invalidConfig = temp.File("invalid.json");
        await File.WriteAllTextAsync(invalidConfig, """{"format":"eap-sim-device","version":1,"eqpNo":"X","type":"generic-gem","connection":{"role":"passive","listenPort":0}}""");
        var invalidOut = new StringWriter();
        Assert.Equal(2, await CliApp.RunAsync(["validate", invalidConfig], invalidOut, TextWriter.Null));
        var invalidError = JsonAssert.Error(JsonAssert.ParseEnvelope(invalidOut.ToString()));
        Assert.Equal("config_invalid", invalidError.GetProperty("code").GetString());
        Assert.Contains("$.connection.listenPort", invalidError.GetProperty("path").GetString() ?? string.Empty, StringComparison.Ordinal);

        // MCP：在同一宿主上发现工具、读状态、改 SV、跑场景、读日志、停宿主
        var requests = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sim_start","arguments":{"configPath":"CONFIG_PATH"}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"sim_get_state","arguments":{}}}
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sim_list_svs","arguments":{}}}
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"sim_set_sv","arguments":{"id":3004,"value":4}}}
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"sim_run_scenario","arguments":{"id":"lp1.carrierArrived","inputs":{"carrierId":"FOUP-0001"}}}}
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"sim_read_log","arguments":{"limit":5}}}
            {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"sim_operator","arguments":{"action":"offline"}}}
            {"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"unknown_tool","arguments":{}}}
            {"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"sim_shutdown","arguments":{}}}
            """.Replace("\"CONFIG_PATH\"", JsonSerializer.Serialize(devicePath), StringComparison.Ordinal);
        using var mcpInput = new MemoryStream(Encoding.UTF8.GetBytes(requests + "\n"));
        using var mcpOutput = new MemoryStream();
        using var mcpErr = new StringWriter();
        var mcpExit = await McpStdioServer.RunAsync(instance, mcpInput, mcpOutput, mcpErr);
        Assert.Equal(0, mcpExit);
        Assert.Equal(string.Empty, mcpErr.ToString());
        mcpOutput.Position = 0;
        var mcpLines = (await new StreamReader(mcpOutput, Encoding.UTF8).ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(11, mcpLines.Length);
        var responses = mcpLines.Select(line => JsonAssert.ParseEnvelope(line)).ToDictionary(element => element.GetProperty("id").GetInt32());
        Assert.Equal("2025-03-26", responses[1].GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("eapsim", responses[1].GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal(10, responses[2].GetProperty("result").GetProperty("tools").GetArrayLength());
        Assert.Equal(instance, JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[3]))).GetProperty("instance").GetString());
        Assert.Equal("ON-LINE LOCAL", JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[4]))).GetProperty("control").GetString());
        Assert.Equal(7, JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[5]))).GetProperty("svs").GetArrayLength());
        Assert.Equal(4u, JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[6]))).GetProperty("value").GetUInt32());
        Assert.Equal(5, JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[7]))).GetProperty("stepsExecuted").GetInt32());
        Assert.Equal(5, JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[8]))).GetProperty("entries").GetArrayLength());
        Assert.Equal("EQUIPMENT OFF-LINE", JsonAssert.Data(JsonAssert.ParseEnvelope(ToolText(responses[9]))).GetProperty("control").GetString());
        Assert.Equal(-32602, responses[10].GetProperty("error").GetProperty("code").GetInt32());

        var shutdownText = responses[11].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        Assert.True(JsonAssert.Data(JsonAssert.ParseEnvelope(shutdownText)).GetProperty("stopped").GetBoolean());
        Assert.Null(RuntimeStore.ReadMetadata(instance));
        Assert.True(File.Exists(logPath));
    }

    private static string ToolText(JsonElement response)
        => response.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
}
