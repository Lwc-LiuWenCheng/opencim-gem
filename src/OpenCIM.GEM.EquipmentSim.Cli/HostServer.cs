using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenCim.Gem.EquipmentSim;

namespace OpenCim.Gem.EquipmentSim.Cli;

internal sealed record DeviceStatusResponse(
    string Instance,
    int Pid,
    int Port,
    string Url,
    string UiUrl,
    string EqpNo,
    string TypeId,
    string TypePath,
    string ConfigPath,
    string LogPath,
    string StartedAt,
    string Mdln,
    string Softrev,
    string HsmsState,
    string Communications,
    string Control,
    string Processing,
    IReadOnlyList<StationState> Stations,
    IReadOnlyList<ScenarioView> Scenarios);

internal sealed record SvListResponse(IReadOnlyList<SvView> Svs);

internal sealed record HostServerOptions(
    string Instance,
    string ConfigPath,
    string? LogPath,
    int Port,
    string? Token = null,
    string? UiDirectory = null);

internal sealed class HostServer : IAsyncDisposable
{
    private readonly SimulatedDeviceRuntime _runtime;
    private readonly WebApplication _app;
    private readonly string _instance;
    private readonly string _configPath;
    private readonly string _logPath;
    private readonly string _token;
    private int _port;
    private readonly string _startedAt;
    private readonly string? _uiDirectory;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _shutdownRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _disposeGate = new();
    private Task? _disposeTask;

    private HostServer(
        SimulatedDeviceRuntime runtime,
        WebApplication app,
        string instance,
        string configPath,
        string logPath,
        string token,
        int port,
        string startedAt,
        string? uiDirectory)
    {
        _runtime = runtime;
        _app = app;
        _instance = instance;
        _configPath = configPath;
        _logPath = logPath;
        _token = token;
        _port = port;
        _startedAt = startedAt;
        _uiDirectory = uiDirectory;
    }

    public HostMetadata Metadata => new(_instance, Environment.ProcessId, _port, _token, _configPath, _logPath, _startedAt);

    private void SetPort(int port) => _port = port;

    public static async Task<HostServer> StartAsync(HostServerOptions options, CancellationToken cancellationToken = default)
    {
        RuntimeStore.ValidateInstance(options.Instance);
        var configPath = Path.GetFullPath(options.ConfigPath);
        var logPath = string.IsNullOrWhiteSpace(options.LogPath) ? null : Path.GetFullPath(options.LogPath);
        var uiDirectory = string.IsNullOrWhiteSpace(options.UiDirectory) ? null : Path.GetFullPath(options.UiDirectory);
        var token = options.Token ?? RuntimeStore.GenerateToken();
        var startedAt = RuntimeStore.FormatNow();

        SimulatedDeviceRuntime runtime;
        try
        {
            runtime = await SimulatedDeviceRuntime.CreateAsync(
                configPath,
                new SimulatorRuntimeOptions { LogPath = logPath },
                cancellationToken).ConfigureAwait(false);
            await runtime.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw CliException.FromException(ex, "加载设备配置或启动模拟器失败");
        }

        WebApplication? app = null;
        HostServer? server = null;
        var port = options.Port;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                ApplicationName = typeof(HostServer).Assembly.GetName().Name ?? "eapsim",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Listen(IPAddress.Loopback, options.Port);
            });

            app = builder.Build();
            server = new HostServer(
                runtime,
                app,
                options.Instance,
                configPath,
                runtime.LogPath,
                token,
                port,
                startedAt,
                uiDirectory);
            app.Run(server.HandleRequestAsync);
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var bound) || bound.Port <= 0)
            {
                throw new InvalidOperationException($"Kestrel 未返回监听地址（{address ?? "空"}）。");
            }

            port = bound.Port;
            server.SetPort(port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (app is not null)
            {
                try
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            await runtime.DisposeAsync().ConfigureAwait(false);
            throw new CliException("bind_failed", $"无法监听 127.0.0.1:{options.Port}：{ex.Message}", 4);
        }
        catch (OperationCanceledException)
        {
            if (app is not null)
            {
                try
                {
                    await app.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception disposeError) when (disposeError is IOException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            await runtime.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (server is null)
        {
            throw new InvalidOperationException("宿主未初始化。");
        }

        try
        {
            RuntimeStore.WriteMetadata(server.Metadata);
        }
        catch
        {
            await server.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return server;
    }

    public Task WaitForShutdownAsync() => _shutdownRequested.Task;

    public async Task StopAsync()
    {
        _shutdownRequested.TrySetResult();
        await DisposeAsync().ConfigureAwait(false);
    }

    public DeviceStatusResponse BuildStatus()
    {
        var state = _runtime.GetState();
        var metadata = Metadata;
        return new DeviceStatusResponse(
            _instance,
            Environment.ProcessId,
            _port,
            metadata.Url,
            metadata.UiUrl,
            state.EqpNo,
            state.TypeId,
            _runtime.Config.TypePath,
            _configPath,
            _logPath,
            _startedAt,
            state.Mdln,
            state.Softrev,
            state.HsmsState,
            state.Communications,
            state.Control,
            state.Processing,
            state.Stations,
            _runtime.GetScenarios());
    }

    public async ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_disposeGate)
        {
            _disposeTask ??= DisposeCoreAsync();
            disposeTask = _disposeTask;
        }

        await disposeTask.ConfigureAwait(false);
    }

    private async Task DisposeCoreAsync()
    {
        _lifetime.Cancel();
        RuntimeStore.DeleteMetadata(_instance);

        using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _app.StopAsync(stopTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
        }

        try
        {
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
        }

        await _runtime.DisposeAsync().ConfigureAwait(false);
        _opLock.Dispose();
    }

    private async Task HandleRequestAsync(HttpContext context)
    {
        try
        {
            var request = context.Request;
            var path = request.Path.Value ?? "/";
            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                await ServeStaticAsync(context, path).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(request))
            {
                await WriteErrorAsync(context, new CliException("unauthorized", "缺少或错误的访问令牌。", 4)).ConfigureAwait(false);
                return;
            }

            if (path == "/api/status" && request.Method == "GET")
            {
                await WriteSuccessAsync(context, 200, BuildStatus()).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/operator/", StringComparison.Ordinal) && request.Method == "POST")
            {
                var action = Uri.UnescapeDataString(path["/api/operator/".Length..]);
                await _opLock.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    await _runtime.PerformOperatorAsync(action, _lifetime.Token).ConfigureAwait(false);
                }
                catch (SimulatorOperationException ex)
                {
                    throw CliException.FromException(ex, "操作员动作失败");
                }
                finally
                {
                    _opLock.Release();
                }

                await WriteSuccessAsync(context, 200, BuildStatus()).ConfigureAwait(false);
                return;
            }

            if (path == "/api/svs" && request.Method == "GET")
            {
                await WriteSuccessAsync(context, 200, new SvListResponse(_runtime.Variables.List())).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/svs/", StringComparison.Ordinal))
            {
                await HandleSvRouteAsync(context, path["/api/svs/".Length..]).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/api/scenarios/", StringComparison.Ordinal) && request.Method == "POST")
            {
                await HandleScenarioAsync(context, path["/api/scenarios/".Length..]).ConfigureAwait(false);
                return;
            }

            if (path == "/api/logs" && request.Method == "GET")
            {
                var query = request.Query;
                var kind = NullIfEmpty(QueryValue(query, "kind"));
                var limit = ParseInt(QueryValue(query, "limit"), "limit", 200, 1, 5000);
                var offset = ParseInt(QueryValue(query, "offset"), "offset", 0, 0, int.MaxValue);
                var page = _runtime.GetTimeline(kind, limit, offset);
                await WriteSuccessAsync(context, 200, page).ConfigureAwait(false);
                return;
            }

            if (path == "/api/logs/stream" && request.Method == "GET")
            {
                await HandleLogStreamAsync(context).ConfigureAwait(false);
                return;
            }

            if (path == "/api/shutdown" && request.Method == "POST")
            {
                await HandleShutdownAsync(context).ConfigureAwait(false);
                return;
            }

            await WriteErrorAsync(context, new CliException("not_found", $"未找到接口：{request.Method} {path}", 3)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var error = CliException.FromException(ex, "宿主处理请求失败");
            try
            {
                await WriteErrorAsync(context, error).ConfigureAwait(false);
            }
            catch (Exception writeError) when (writeError is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleSvRouteAsync(HttpContext context, string remainder)
    {
        var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Length > 2)
        {
            throw new CliException("not_found", "未找到 SV 接口。", 3);
        }

        if (!uint.TryParse(segments[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            throw CliException.Usage($"SVID 必须是非负整数：{segments[0]}");
        }

        if (segments.Length == 2 && segments[1] == "reset" && context.Request.Method == "POST")
        {
            try
            {
                var view = await _runtime.ResetSvAsync(id, _lifetime.Token).ConfigureAwait(false);
                await WriteSuccessAsync(context, 200, view).ConfigureAwait(false);
            }
            catch (SimulatorOperationException ex)
            {
                throw CliException.FromException(ex, "重置 SV 失败");
            }

            return;
        }

        if (segments.Length == 1 && context.Request.Method == "POST")
        {
            var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
            JsonElement value;
            try
            {
                using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("value", out value))
                {
                    throw CliException.Usage("SV 设置请求体必须为 {\"value\": ...}。");
                }

                value = value.Clone();
            }
            catch (JsonException)
            {
                throw CliException.Usage("SV 设置请求体不是合法 JSON。");
            }

            try
            {
                var view = await _runtime.SetSvAsync(id, value, _lifetime.Token).ConfigureAwait(false);
                await WriteSuccessAsync(context, 200, view).ConfigureAwait(false);
            }
            catch (SimulatorOperationException ex)
            {
                throw CliException.FromException(ex, "设置 SV 失败");
            }

            return;
        }

        throw new CliException("not_found", "未找到 SV 接口。", 3);
    }

    private async Task HandleScenarioAsync(HttpContext context, string remainder)
    {
        var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || segments[1] != "run")
        {
            throw new CliException("not_found", "未找到场景接口。", 3);
        }

        var scenarioId = Uri.UnescapeDataString(segments[0]);
        var body = await ReadBodyAsync(context.Request).ConfigureAwait(false);
        Dictionary<string, string?>? inputs = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw CliException.Usage("场景请求体必须是 JSON 对象。");
                }

                inputs = new Dictionary<string, string?>(StringComparer.Ordinal);
                if (document.RootElement.TryGetProperty("inputs", out var inputsElement) && inputsElement.ValueKind != JsonValueKind.Null)
                {
                    if (inputsElement.ValueKind != JsonValueKind.Object)
                    {
                        throw CliException.Usage("inputs 必须是对象。");
                    }

                    foreach (var property in inputsElement.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.String)
                        {
                            inputs[property.Name] = property.Value.GetString();
                        }
                        else if (property.Value.ValueKind == JsonValueKind.Null)
                        {
                            inputs[property.Name] = null;
                        }
                        else
                        {
                            throw CliException.Usage($"输入 {property.Name} 必须是字符串。");
                        }
                    }
                }
            }
            catch (JsonException)
            {
                throw CliException.Usage("场景请求体不是合法 JSON。");
            }
        }

        try
        {
            var result = await _runtime.RunScenarioAsync(scenarioId, inputs, _lifetime.Token).ConfigureAwait(false);
            await WriteSuccessAsync(context, 200, result).ConfigureAwait(false);
        }
        catch (SimulatorOperationException ex)
        {
            throw CliException.FromException(ex, "执行场景失败");
        }
    }

    private async Task HandleLogStreamAsync(HttpContext context)
    {
        var query = context.Request.Query;
        var kind = NullIfEmpty(QueryValue(query, "kind"));
        long afterSeq = -1;
        if (!string.IsNullOrWhiteSpace(QueryValue(query, "afterSeq"))
            && (!long.TryParse(QueryValue(query, "afterSeq"), NumberStyles.None, CultureInfo.InvariantCulture, out afterSeq) || afterSeq < 0))
        {
            throw CliException.Usage("afterSeq 必须是非负整数。");
        }

        var subscription = _runtime.Subscribe();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, context.RequestAborted);
        var token = linked.Token;
        var response = context.Response;
        var output = response.Body;
        try
        {
            response.StatusCode = 200;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers["Cache-Control"] = "no-cache";
            response.Headers["X-Accel-Buffering"] = "no";

            await WriteSseAsync(output, "retry: 1000\n\n", token).ConfigureAwait(false);
            var lastSeq = afterSeq >= 0
                ? afterSeq
                : _runtime.GetTimeline(null, 0, 0).NextSeq;
            if (afterSeq >= 0)
            {
                var backlogPage = _runtime.GetTimeline(kind, 5000, 0);
                foreach (var entry in backlogPage.Entries)
                {
                    if (entry.Seq <= lastSeq)
                    {
                        continue;
                    }

                    lastSeq = entry.Seq;
                    await WriteSseAsync(output, $"data: {SimulatorJson.SerializeTimeline(entry)}\n\n", token).ConfigureAwait(false);
                }
            }

            var reader = subscription.Reader;
            while (!token.IsCancellationRequested)
            {
                bool hasData;
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    timeoutCts.CancelAfter(5000);
                    try
                    {
                        hasData = await reader.WaitToReadAsync(timeoutCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        await WriteSseAsync(output, ": ping\n\n", token).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!hasData)
                {
                    break;
                }

                while (reader.TryRead(out var entry))
                {
                    if (entry.Seq <= lastSeq)
                    {
                        continue;
                    }

                    lastSeq = entry.Seq;
                    if (kind is not null && !string.Equals(entry.Kind, kind, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    await WriteSseAsync(output, $"data: {SimulatorJson.SerializeTimeline(entry)}\n\n", token).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            subscription.Dispose();
        }
    }

    private async Task HandleShutdownAsync(HttpContext context)
    {
        await WriteSuccessAsync(context, 200, new ShutdownResponse(true, _instance)).ConfigureAwait(false);
        _shutdownRequested.TrySetResult();
        _ = DisposeAsync();
    }

    private async Task ServeStaticAsync(HttpContext context, string path)
    {
        if (context.Request.Method != "GET")
        {
            context.Response.StatusCode = 405;
            return;
        }

        var (fileName, contentType) = path switch
        {
            "/" or "/index.html" => ("index.html", "text/html; charset=utf-8"),
            "/app.js" => ("app.js", "text/javascript; charset=utf-8"),
            "/style.css" => ("style.css", "text/css; charset=utf-8"),
            _ => (string.Empty, string.Empty),
        };

        if (fileName.Length == 0)
        {
            context.Response.StatusCode = 404;
            return;
        }

        var bytes = await ReadUiAsync(fileName, _lifetime.Token).ConfigureAwait(false);
        if (bytes is null)
        {
            context.Response.StatusCode = 404;
            return;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = contentType;
        context.Response.ContentLength = bytes.Length;
        context.Response.Headers["Cache-Control"] = "no-store";
        await context.Response.Body.WriteAsync(bytes, _lifetime.Token).ConfigureAwait(false);
    }

    private async Task<byte[]?> ReadUiAsync(string fileName, CancellationToken cancellationToken)
    {
        if (_uiDirectory is not null)
        {
            var file = Path.Combine(_uiDirectory, fileName);
            if (File.Exists(file))
            {
                return await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            }
        }

        var resource = "OpenCIM.GemUi." + fileName;
        await using var stream = typeof(HostServer).Assembly.GetManifestResourceStream(resource);
        if (stream is null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken).ConfigureAwait(false);
        return memory.ToArray();
    }

    private static async Task<string> ReadBodyAsync(HttpRequest request)
    {
        if (request.ContentLength is > 1024 * 1024)
        {
            throw CliException.Usage("请求体过大。");
        }

        if (request.ContentLength == 0)
        {
            return string.Empty;
        }

        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static string? QueryValue(IQueryCollection query, string name)
        => query.TryGetValue(name, out var value) ? value.ToString() : null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static int ParseInt(string? value, string name, int defaultValue, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
        {
            throw CliException.Usage($"{name} 必须是 {min}–{max} 的整数。");
        }

        return parsed;
    }

    private static async Task WriteSseAsync(Stream output, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool IsAuthorized(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var supplied = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
        var expected = Encoding.UTF8.GetBytes(_token);
        return CryptographicOperations.FixedTimeEquals(supplied, expected);
    }

    private static async Task WriteSuccessAsync(HttpContext context, int statusCode, object data)
    {
        await WriteJsonAsync(context, statusCode, CliJson.SerializeSuccess(data)).ConfigureAwait(false);
    }

    private static async Task WriteErrorAsync(HttpContext context, CliException error)
    {
        var statusCode = error.Code switch
        {
            "usage_error" or "config_invalid" or "config_not_found" or "sv_invalid" or "scenario_input_invalid" => 400,
            "sv_not_found" or "scenario_not_found" or "not_found" => 404,
            "unauthorized" => 401,
            "timeout" => 408,
            "sv_readonly" or "operator_not_allowed" or "invalid_action" or "connect_failed" or "already_started" => 409,
            _ => 500,
        };
        var json = CliJson.SerializeError(error.ToApiError());
        await WriteJsonAsync(context, statusCode, json).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpContext context, int statusCode, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var response = context.Response;
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength = bytes.Length;
        response.Headers["Cache-Control"] = "no-store";
        await response.Body.WriteAsync(bytes).ConfigureAwait(false);
    }
}
