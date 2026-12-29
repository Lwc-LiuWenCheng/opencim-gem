using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenCim.Gem.EquipmentSim;

namespace OpenCim.Gem.EquipmentSim.Cli;

internal sealed record ShutdownResponse(bool Stopped, string Instance);

internal sealed class HostClient : IDisposable
{
    private readonly HttpClient _http;

    private HostClient(HostMetadata metadata)
    {
        Metadata = metadata;
        _http = new HttpClient
        {
            BaseAddress = new Uri(metadata.Url),
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", metadata.Token);
    }

    public HostMetadata Metadata { get; }

    public static HostClient Connect(string instance, bool cleanupStale = true)
    {
        RuntimeStore.ValidateInstance(instance);
        var metadata = RuntimeStore.ReadLiveMetadata(instance, cleanupStale)
            ?? throw new CliException("not_started", $"实例 '{instance}' 未运行。先执行 eapsim start --config <设备配置>。", 4);
        return new HostClient(metadata);
    }

    public async Task<DeviceStatusResponse> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Get, "api/status", null, cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<DeviceStatusResponse>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的 status。", 1);
    }

    public async Task<DeviceStatusResponse> OperatorAsync(string action, CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Post,
            "api/operator/" + Uri.EscapeDataString(action),
            "{}",
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<DeviceStatusResponse>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的状态。", 1);
    }

    public async Task<IReadOnlyList<SvView>> ListSvsAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Get, "api/svs", null, cancellationToken).ConfigureAwait(false);
        var list = CliJson.Deserialize<SvListResponse>(data);
        return list?.Svs ?? [];
    }

    public async Task<SvView> SetSvAsync(uint id, JsonElement value, CancellationToken cancellationToken = default)
    {
        var body = CliJson.Serialize(new SetSvRequest(value));
        var data = await RequestAsync(
            HttpMethod.Post,
            "api/svs/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            body,
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<SvView>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的 SV。", 1);
    }

    public Task<SvView> SetSvAsync(uint id, string valueJson, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(valueJson);
        return SetSvAsync(id, document.RootElement.Clone(), cancellationToken);
    }

    public async Task<SvView> ResetSvAsync(uint id, CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(
            HttpMethod.Post,
            $"api/svs/{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}/reset",
            "{}",
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<SvView>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的 SV。", 1);
    }

    public async Task<ScenarioRunResult> RunScenarioAsync(
        string scenarioId,
        IReadOnlyDictionary<string, string?>? inputs,
        CancellationToken cancellationToken = default)
    {
        string body;
        if (inputs is null || inputs.Count == 0)
        {
            body = "{}";
        }
        else
        {
            var nonNull = inputs
                .Where(pair => pair.Value is not null)
                .ToDictionary(pair => pair.Key, pair => pair.Value!, StringComparer.Ordinal);
            body = CliJson.Serialize(new ScenarioRequest(nonNull));
        }

        var data = await RequestAsync(
            HttpMethod.Post,
            "api/scenarios/" + Uri.EscapeDataString(scenarioId) + "/run",
            body,
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<ScenarioRunResult>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的场景结果。", 1);
    }

    public async Task<TimelinePage> ReadLogsAsync(
        string? kind,
        int limit,
        int offset,
        CancellationToken cancellationToken = default)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(kind))
        {
            query.Add("kind=" + Uri.EscapeDataString(kind));
        }

        query.Add("limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture));
        query.Add("offset=" + offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var data = await RequestAsync(
            HttpMethod.Get,
            "api/logs?" + string.Join('&', query),
            null,
            cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<TimelinePage>(data)
            ?? throw new CliException("internal_error", "宿主返回了空的时间线。", 1);
    }

    public async Task<ShutdownResponse> ShutdownAsync(CancellationToken cancellationToken = default)
    {
        var data = await RequestAsync(HttpMethod.Post, "api/shutdown", "{}", cancellationToken).ConfigureAwait(false);
        return CliJson.Deserialize<ShutdownResponse>(data)
            ?? new ShutdownResponse(true, Metadata.Instance);
    }

    public void Dispose() => _http.Dispose();

    private async Task<JsonElement> RequestAsync(
        HttpMethod method,
        string path,
        string? body,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new CliException("daemon_unavailable", $"无法连接宿主 {Metadata.Url}：{ex.Message}", 4);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CliException("timeout", $"请求宿主超时：{ex.Message}", 4);
        }

        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new CliException("daemon_unavailable", $"读取宿主响应失败：{ex.Message}", 4);
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(text);
                root = document.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new CliException(
                    "daemon_unavailable",
                    $"宿主响应不是合法 JSON（HTTP {(int)response.StatusCode}）：{ex.Message}",
                    4);
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True
                && root.TryGetProperty("data", out var data))
            {
                return data;
            }

            if (root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind == JsonValueKind.Object)
            {
                var error = CliJson.Deserialize<ApiError>(errorElement);
                if (error is not null)
                {
                    throw CliException.FromApi(error);
                }
            }

            throw new CliException(
                "daemon_unavailable",
                $"宿主返回了无法识别的响应（HTTP {(int)response.StatusCode}）。",
                4);
        }
    }
}
