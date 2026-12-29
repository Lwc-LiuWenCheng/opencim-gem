using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace OpenCIM.GEM.EquipmentSim.Tests;

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "eap-simulator-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal sealed class RuntimeScope : IDisposable
{
    private readonly string? _previous;

    public RuntimeScope(string directory)
    {
        _previous = Environment.GetEnvironmentVariable("EAPSIM_HOME");
        Environment.SetEnvironmentVariable("EAPSIM_HOME", directory);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("EAPSIM_HOME", _previous);
}

internal static class TestPorts
{
    public static int Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

internal static class TestConfigs
{
    public static string LoadPortType(bool includeMessageTemplate = false)
    {
        var messages = includeMessageTemplate
            ? """
              ,
              "messages": {
                "barcodeMessage": {
                  "stream": 6,
                  "function": 11,
                  "w": true,
                  "body": { "list": [ { "ascii": "BARCODE" }, { "ascii": "${sv.3001}" }, { "ascii": "${sv.3002}" } ] }
                }
              }
              """
            : string.Empty;
        var extraScenario = includeMessageTemplate
            ? """
              ,
              {
                "id": "lp1.customBarcode",
                "label": "条码自定义消息",
                "group": "LoadPort",
                "steps": [
                  { "action": "send", "message": "barcodeMessage" }
                ]
              }
              """
            : string.Empty;
        return $$"""
        {
          "format": "eap-sim-device-type",
          "version": 1,
          "id": "loadport-gem",
          "extends": "generic-gem",
          "identity": { "mdln": "LP-SIM", "softrev": "1.0.0" },
          "stateMachine": {
            "commMode": "hostInitiated",
            "initialControl": "EQUIPMENT-OFF-LINE",
            "onlineSubstate": "local",
            "attemptOnlineFailure": "EQUIPMENT-OFF-LINE"
          },
          "variables": [
            { "id": 2001, "name": "ControlState", "type": "ascii", "default": "OFF-LINE", "editable": false, "builtin": "controlState", "group": "State" },
            { "id": 2002, "name": "CommunicationsState", "type": "ascii", "default": "WAIT CR FROM HOST", "editable": false, "builtin": "communicationsState", "group": "State" },
            { "id": 2003, "name": "ProcessingState", "type": "ascii", "default": "IDLE", "editable": false, "builtin": "processingState", "group": "State" },
            { "id": 3001, "name": "LP1.CarrierId", "type": "ascii", "default": "FOUP-0001", "range": { "maxLength": 20 }, "editable": true, "group": "LoadPort" },
            { "id": 3002, "name": "LP1.Barcode", "type": "ascii", "default": "BC-FOUP-0001", "range": { "maxLength": 32 }, "editable": true, "group": "LoadPort" },
            { "id": 3003, "name": "LP1.Occupied", "type": "bool", "default": false, "editable": true, "group": "LoadPort" },
            { "id": 3004, "name": "LP1.PortNo", "type": "uint4", "default": 1, "range": { "min": 1, "max": 4 }, "editable": true, "group": "LoadPort" }
          ],
          "events": {
            "equipmentOffline": { "ceid": 1, "reports": [] },
            "controlStateLocal": { "ceid": 2, "reports": [] },
            "controlStateRemote": { "ceid": 3, "reports": [] },
            "carrierArrived": {
              "ceid": 6001,
              "reports": [ { "rptid": 101, "variables": [3001, 3002] } ]
            },
            "carrierRemoved": { "ceid": 6002, "reports": [] }
          },
          "stations": [
            {
              "id": "LP1",
              "name": "Load Port 1",
              "kind": "loadport",
              "occupiedSv": 3003,
              "carrierIdSv": 3001,
              "barcodeSv": 3002,
              "scenarios": {
                "carrierArrived": "lp1.carrierArrived",
                "carrierRemoved": "lp1.carrierRemoved"
              }
            }
          ],
          "scenarios": [
            {
              "id": "lp1.carrierArrived",
              "label": "载具到达 LP1",
              "group": "LoadPort",
              "inputs": [
                { "name": "carrierId", "label": "载具ID", "type": "select", "default": "FOUP-0001", "options": ["FOUP-0001", "FOUP-0002"] }
              ],
              "steps": [
                { "action": "setSv", "id": 3003, "value": true },
                { "action": "setSv", "id": 3001, "value": "${input.carrierId}" },
                { "action": "setSv", "id": 3002, "value": "BC-${input.carrierId}" },
                { "action": "report", "event": "carrierArrived" },
                { "action": "log", "message": "载具 ${input.carrierId} 到达 LP1，已按配置上报载具ID与条码" }
              ]
            },
            {
              "id": "lp1.carrierRemoved",
              "label": "载具离开 LP1",
              "group": "LoadPort",
              "steps": [
                { "action": "setSv", "id": 3003, "value": false },
                { "action": "setSv", "id": 3001, "value": "" },
                { "action": "setSv", "id": 3002, "value": "" },
                { "action": "report", "event": "carrierRemoved" },
                { "action": "log", "message": "载具离开 LP1" }
              ]
            }
            {{extraScenario}}
          ]{{messages}}
        }
        """;
    }

    public static string DeviceConfig(string typeFile = "loadport-gem.type.json", int passivePort = 5000, string eqpNo = "EQP001", string? carrierOverride = null)
    {
        var overrides = carrierOverride is null
            ? string.Empty
            : $$"""
              ,
              "overrides": {
                "variables": {
                  "3001": "{{carrierOverride}}"
                }
              }
              """;
        return $$"""
        {
          "format": "eap-sim-device",
          "version": 1,
          "eqpNo": "{{eqpNo}}",
          "type": "{{typeFile}}",
          "connection": {
            "role": "passive",
            "listenHost": "127.0.0.1",
            "listenPort": {{passivePort}},
            "deviceId": 1
          }{{overrides}}
        }
        """;
    }

}

internal static class JsonAssert
{
    public static JsonElement ParseEnvelope(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public static JsonElement Data(JsonElement envelope)
    {
        Assert.True(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return envelope.GetProperty("data");
    }

    public static JsonElement Error(JsonElement envelope)
    {
        Assert.False(envelope.GetProperty("ok").GetBoolean(), envelope.GetRawText());
        return envelope.GetProperty("error");
    }
}

internal static class Wait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, string message, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition().ConfigureAwait(false))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException(message);
            }

            await Task.Delay(25);
        }
    }
}
