using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenCim.Secs.Connector;
using OpenCim.Secs.Contracts;
using OpenCim.Secs.Parser;

namespace OpenCim.Gem.EquipmentSim;

/// <summary>
/// 一台虚拟设备的运行时：单会话 HSMS + E30 通信/控制状态机 + SV 存储 + 配置场景 + 时间线。
/// </summary>
public sealed class SimulatedDeviceRuntime : IConnectorEventSink, IConnectorFrameSink, IAsyncDisposable
{
    private const int MaxTimelineEntries = 5000;

    private readonly ResolvedSimulatorConfig _config;
    private readonly SimulatorRuntimeOptions _options;
    private readonly TimeProvider _clock;
    private readonly Dictionary<uint, SvDefinition> _variablesById;
    private readonly GemStateMachine _stateMachine;
    private readonly SvStore _sv;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly Channel<WorkItem> _work = Channel.CreateUnbounded<WorkItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly object _timelineGate = new();
    private readonly List<TimelineEntry> _timeline = [];
    private readonly List<TimelineSubscription> _subscribers = [];
    private readonly CancellationTokenSource _cts = new();
    private HsmsStandaloneConnector? _connector;
    private Task? _workTask;
    private StreamWriter? _logFile;
    private long _nextSeq;
    private int _hsmsStateCode;
    private int _started;
    private int _disposed;
    private ushort _lastSessionId;

    private SimulatedDeviceRuntime(ResolvedSimulatorConfig config, SimulatorRuntimeOptions options)
    {
        _config = config;
        _options = options;
        _clock = options.Clock ?? TimeProvider.System;
        _variablesById = config.Type.Variables.ToDictionary(v => v.Id);
        _sv = new SvStore(config.Type.Variables, config.Instance.Overrides);
        _stateMachine = new GemStateMachine(config.Type.StateMachine);
        _lastSessionId = config.Instance.Connection.DeviceId;
        UpdateBuiltinVariables();
    }

    public ResolvedSimulatorConfig Config => _config;

    public SimDeviceType Type => _config.Type;

    public SimDeviceInstance Instance => _config.Instance;

    public SvStore Variables => _sv;

    public GemStateMachine StateMachine => _stateMachine;

    public string LogPath => string.IsNullOrWhiteSpace(_options.LogPath) ? string.Empty : Path.GetFullPath(_options.LogPath);

    public static async Task<SimulatedDeviceRuntime> CreateAsync(
        string configPath,
        SimulatorRuntimeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var config = await SimulatorConfigLoader.LoadDeviceFileAsync(configPath, cancellationToken).ConfigureAwait(false);
        return new SimulatedDeviceRuntime(config, options ?? new SimulatorRuntimeOptions());
    }

    public static SimulatedDeviceRuntime Create(ResolvedSimulatorConfig config, SimulatorRuntimeOptions? options = null)
        => new(config, options ?? new SimulatorRuntimeOptions());

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("模拟器运行时已经启动。");
        }

        if (!string.IsNullOrWhiteSpace(_options.LogPath))
        {
            var path = Path.GetFullPath(_options.LogPath);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _logFile = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 8192, useAsync: true),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
        }

        _workTask = Task.Run(() => ProcessLoopAsync(_cts.Token));
        AddTimeline("session", ev: "open", message: $"设备 {_config.Instance.EqpNo} 启动");

        var connection = _config.Instance.Connection;
        EndPoint? local = null;
        EndPoint? remote = null;
        if (connection.Role == "passive")
        {
            local = new IPEndPoint(ResolveHost(connection.ListenHost!), connection.ListenPort!.Value);
        }
        else
        {
            remote = new IPEndPoint(ResolveHost(connection.RemoteHost!), connection.RemotePort!.Value);
        }

        var connector = new HsmsStandaloneConnector(new StandaloneConnectorOptions
        {
            Role = connection.Role == "active" ? ConnectorRole.Active : ConnectorRole.Passive,
            LocalEndPoint = local,
            RemoteEndPoint = remote,
            DeviceId = connection.Role == "active" ? connection.DeviceId : null,
            Transport = _options.Transport,
            Clock = _clock,
            EventSink = this,
            FrameSink = this,
        });
        _connector = connector;
        try
        {
            await connector.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AddTimeline("error", code: "connect_failed", message: $"启动 HSMS 连接失败：{ex.Message}");
            _connector = null;
            await connector.DisposeAsync().ConfigureAwait(false);
            await DisposeAsync().ConfigureAwait(false);
            throw new SimulatorOperationException("connect_failed", $"启动 HSMS 连接失败：{ex.Message}");
        }
    }

    public DeviceState GetState()
    {
        var hsms = Volatile.Read(ref _hsmsStateCode) switch
        {
            2 => "Selected",
            1 => "NotSelected",
            _ => "NotConnected",
        };
        var stations = _config.Type.Stations.Values.Select(BuildStationState).ToList();
        return new DeviceState(
            _config.Instance.EqpNo,
            _config.Type.Id,
            _config.Type.Identity.Mdln,
            _config.Type.Identity.Softrev,
            hsms,
            _stateMachine.Communications.ToDisplay(),
            _stateMachine.Control.ToDisplay(),
            _stateMachine.ProcessingDisplay,
            stations);
    }

    public IReadOnlyList<ScenarioView> GetScenarios()
        => _config.Type.Scenarios.Values
            .Select(scenario => new ScenarioView(
                scenario.Id,
                scenario.Label,
                scenario.Group,
                scenario.Inputs.Select(input => new ScenarioInputView(input.Name, input.Label, input.Kind, input.DefaultValue, input.Options)).ToList()))
            .ToList();

    public TimelinePage GetTimeline(string? kind = null, int limit = 200, int offset = 0)
    {
        lock (_timelineGate)
        {
            IEnumerable<TimelineEntry> query = _timeline;
            if (!string.IsNullOrWhiteSpace(kind))
            {
                query = query.Where(entry => string.Equals(entry.Kind, kind, StringComparison.Ordinal));
            }

            var filtered = query.ToList();
            var page = filtered.Skip(offset).Take(limit).ToList();
            return new TimelinePage(page, filtered.Count, _nextSeq);
        }
    }

    public TimelineSubscription Subscribe()
    {
        TimelineSubscription subscription = null!;
        subscription = new TimelineSubscription(Unsubscribe);
        lock (_timelineGate)
        {
            _subscribers.Add(subscription);
        }

        return subscription;
    }

    public async Task<SvView> SetSvAsync(uint id, JsonElement valueJson, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_variablesById.TryGetValue(id, out var definition))
            {
                throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。");
            }

            SvValue value;
            try
            {
                value = SvValue.Parse(definition.Type, valueJson, $"sv.{id}");
            }
            catch (SimulatorConfigException ex)
            {
                throw new SimulatorOperationException("sv_invalid", ex.Message);
            }

            var view = _sv.Set(id, value);
            AddTimeline("sv", name: definition.Name, message: "set", svId: id, value: value.ToDisplayString(), source: "api");
            return view;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<SvView> ResetSvAsync(uint id, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_variablesById.TryGetValue(id, out var definition))
            {
                throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。");
            }

            var view = _sv.Reset(id);
            AddTimeline("sv", name: definition.Name, message: "reset", svId: id, value: _sv.GetValue(id).ToDisplayString(), source: "api");
            return view;
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<DeviceState> PerformOperatorAsync(string action, CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            switch (action)
            {
                case "online":
                {
                    if (_stateMachine.Communications != CommunicationsState.Communicating)
                    {
                        throw new SimulatorOperationException(
                            "operator_not_allowed",
                            $"当前通信状态为 {_stateMachine.Communications.ToDisplay()}，需 COMMUNICATING 才能尝试上线。");
                    }

                    var changes = _stateMachine.OnOperatorOnline(out var accepted);
                    if (!accepted)
                    {
                        throw new SimulatorOperationException(
                            "operator_not_allowed",
                            $"当前 CONTROL 状态为 {_stateMachine.Control.ToDisplay()}，只有 EQUIPMENT OFF-LINE 可以操作员上线。");
                    }

                    await ApplyStateChangesAsync(changes, cancellationToken).ConfigureAwait(false);
                    await SendCoreAsync(1, 1, true, null, null, "operator", null, cancellationToken).ConfigureAwait(false);
                    break;
                }
                case "offline":
                {
                    var changes = _stateMachine.OnOperatorOffline();
                    await ApplyStateChangesAsync(changes, cancellationToken).ConfigureAwait(false);
                    break;
                }
                case "local":
                {
                    var changes = _stateMachine.OnOperatorSetOnlineSubstate(SimOnlineSubstate.Local, out var accepted);
                    if (!accepted)
                    {
                        throw new SimulatorOperationException(
                            "operator_not_allowed",
                            $"当前 CONTROL 状态为 {_stateMachine.Control.ToDisplay()}，LOCAL/REMOTE 只能在 ON-LINE 下切换。");
                    }

                    await ApplyStateChangesAsync(changes, cancellationToken).ConfigureAwait(false);
                    break;
                }
                case "remote":
                {
                    var changes = _stateMachine.OnOperatorSetOnlineSubstate(SimOnlineSubstate.Remote, out var accepted);
                    if (!accepted)
                    {
                        throw new SimulatorOperationException(
                            "operator_not_allowed",
                            $"当前 CONTROL 状态为 {_stateMachine.Control.ToDisplay()}，LOCAL/REMOTE 只能在 ON-LINE 下切换。");
                    }

                    await ApplyStateChangesAsync(changes, cancellationToken).ConfigureAwait(false);
                    break;
                }
                default:
                    throw new SimulatorOperationException("invalid_action", $"未知操作员动作 '{action}'，支持 online/offline/local/remote。");
            }

            return GetState();
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async Task<ScenarioRunResult> RunScenarioAsync(
        string scenarioId,
        IReadOnlyDictionary<string, string?>? suppliedInputs = null,
        CancellationToken cancellationToken = default)
    {
        await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_config.Type.Scenarios.TryGetValue(scenarioId, out var scenario))
            {
                throw new SimulatorOperationException("scenario_not_found", $"未找到场景 '{scenarioId}'。");
            }

            var supplied = suppliedInputs ?? new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var key in supplied.Keys)
            {
                if (!scenario.Inputs.Any(input => string.Equals(input.Name, key, StringComparison.Ordinal)))
                {
                    throw new SimulatorOperationException("scenario_input_invalid", $"场景 '{scenarioId}' 没有输入 '{key}'。");
                }
            }

            var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var input in scenario.Inputs)
            {
                string? value = supplied.TryGetValue(input.Name, out var suppliedValue) ? suppliedValue : null;
                inputs[input.Name] = input.ResolveValue(value);
            }

            AddTimeline("scenario", ev: "start", scenarioId: scenario.Id, name: scenario.Label, message: "开始执行");
            var steps = 0;
            try
            {
                foreach (var step in scenario.Steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    switch (step.Action)
                    {
                        case "setSv":
                            await ExecuteSetSvStepAsync(step, inputs, scenario.Id).ConfigureAwait(false);
                            break;
                        case "report":
                            await SendEventAsync(step.Event!, cancellationToken).ConfigureAwait(false);
                            break;
                        case "send":
                            await ExecuteSendStepAsync(step, inputs, scenario.Id, cancellationToken).ConfigureAwait(false);
                            break;
                        case "log":
                            AddTimeline(
                                "scenario",
                                scenarioId: scenario.Id,
                                name: scenario.Label,
                                message: ReplacePlaceholders(step.Text!, inputs));
                            break;
                    }

                    steps++;
                }
            }
            catch (SimulatorOperationException ex)
            {
                AddTimeline("error", code: ex.Code, message: ex.Message, scenarioId: scenario.Id);
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AddTimeline("error", code: "scenario_failed", message: ex.Message, scenarioId: scenario.Id);
                throw new SimulatorOperationException("scenario_failed", $"场景 '{scenarioId}' 执行失败：{ex.Message}");
            }

            AddTimeline("scenario", ev: "complete", scenarioId: scenario.Id, name: scenario.Label, message: $"完成（{steps} 步）");
            return new ScenarioRunResult(scenario.Id, steps);
        }
        finally
        {
            _opLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        var connector = _connector;
        _connector = null;
        if (connector is not null)
        {
            try
            {
                connector.Close();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                await connector.DisposeAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _work.Writer.TryComplete();
        if (_workTask is not null)
        {
            try
            {
                await _workTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        lock (_timelineGate)
        {
            if (_logFile is not null)
            {
                _logFile.Flush();
                _logFile.Dispose();
                _logFile = null;
            }

            foreach (var subscriber in _subscribers.ToList())
            {
                subscriber.Dispose();
            }
        }

        _cts.Dispose();
    }

    private async Task ProcessLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var item in _work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await _opLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (item.Event.HasValue)
                    {
                        await HandleConnectorEventAsync(item.Event.Value, cancellationToken).ConfigureAwait(false);
                    }
                    else if (item.Header.HasValue)
                    {
                        await HandleInboundAsync(item.Header.Value, item.Body ?? [], cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    AddTimeline("error", code: "session_error", message: ex.Message);
                }
                finally
                {
                    _opLock.Release();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task HandleConnectorEventAsync(ConnectorEvent connectorEvent, CancellationToken cancellationToken)
    {
        switch (connectorEvent.EventType)
        {
            case ConnectorEventType.TcpConnected:
                Volatile.Write(ref _hsmsStateCode, 1);
                AddTimeline("session", ev: "connected", message: connectorEvent.Remote);
                break;
            case ConnectorEventType.HsmsSelected:
                Volatile.Write(ref _hsmsStateCode, 2);
                if (connectorEvent.SessionId != 0)
                {
                    _lastSessionId = connectorEvent.SessionId;
                }

                AddTimeline("session", ev: "selected", message: connectorEvent.Remote);
                await ApplyStateChangesAsync(_stateMachine.OnSessionSelected(), cancellationToken).ConfigureAwait(false);
                if (_stateMachine.Communications == CommunicationsState.WaitCra
                    && _config.Type.StateMachine.CommMode == SimCommMode.EquipmentInitiated)
                {
                    await SendEstablishCommunicationsAsync(cancellationToken).ConfigureAwait(false);
                }

                break;
            case ConnectorEventType.HsmsDeselected:
                Volatile.Write(ref _hsmsStateCode, 1);
                AddTimeline("session", ev: "deselected", message: connectorEvent.Reason.ToString());
                break;
            case ConnectorEventType.TcpDisconnected:
                Volatile.Write(ref _hsmsStateCode, 0);
                AddTimeline("session", ev: "disconnected", message: connectorEvent.Reason.ToString());
                await ApplyStateChangesAsync(_stateMachine.OnSessionDisconnected(), cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task HandleInboundAsync(HsmsHeader header, byte[] body, CancellationToken cancellationToken)
    {
        if (header.SType != 0)
        {
            return;
        }

        SecsItem? item = null;
        if (body.Length > 0)
        {
            try
            {
                item = E5ItemCodec.Decode(body);
            }
            catch (Exception ex) when (ex is E5CodecException or SecsValidationException)
            {
                AddTimeline(
                    "error",
                    code: "decode_failed",
                    message: $"E5 item 解码失败：{ex.Message}",
                    header: ToTimelineHeader(header),
                    value: Convert.ToHexString(body));
                return;
            }
        }

        AddTimeline("rx", header: ToTimelineHeader(header), body: item is null ? null : ItemTreeJson.ToJsonElement(item));

        var changes = new List<SimStateChange>();
        if (_stateMachine.TryRecoverFromWaitDelay(header.Stream, header.Function, changes))
        {
            await ApplyStateChangesAsync(changes, cancellationToken).ConfigureAwait(false);
            if (_config.Type.StateMachine.CommMode == SimCommMode.EquipmentInitiated)
            {
                await SendEstablishCommunicationsAsync(cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (_stateMachine.ShouldDropInbound(header.Stream, header.Function))
        {
            return;
        }

        if (header.Stream == 1 && header.Function == 14)
        {
            var accepted = ExtractAckByte(item) == 0;
            await ApplyStateChangesAsync(
                _stateMachine.OnEstablishCommunicationsAck(accepted),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (header.Stream == 1 && header.Function == 13)
        {
            await SendReplyAsync(header, BuildS1F14(0), cancellationToken).ConfigureAwait(false);
            await ApplyStateChangesAsync(
                _stateMachine.OnHostEstablishCommunications(),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        if (header.Function % 2 == 0)
        {
            if (header.Stream == 1 && header.Function == 2)
            {
                await ApplyStateChangesAsync(_stateMachine.OnS1F2Received(), cancellationToken).ConfigureAwait(false);
            }
            else if (header.Stream == 1 && header.Function == 0)
            {
                await ApplyStateChangesAsync(_stateMachine.OnS1F0Received(), cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        switch (header.Stream, header.Function)
        {
            case (1, 1):
                await SendReplyAsync(header, BuildS1F2(), cancellationToken).ConfigureAwait(false);
                break;
            case (1, 3):
                await SendReplyAsync(header, BuildS1F4(item), cancellationToken).ConfigureAwait(false);
                break;
            case (1, 15):
            {
                var changesForOffline = new List<SimStateChange>();
                var ack = _stateMachine.OnHostRequestOffline(changesForOffline);
                await SendReplyAsync(header, new SecsItem(SecsItemFormat.B, new[] { ack }), cancellationToken).ConfigureAwait(false);
                await ApplyStateChangesAsync(changesForOffline, cancellationToken).ConfigureAwait(false);
                break;
            }
            case (1, 17):
            {
                var changesForOnline = new List<SimStateChange>();
                var ack = _stateMachine.OnHostRequestOnline(changesForOnline);
                await SendReplyAsync(header, new SecsItem(SecsItemFormat.B, new[] { ack }), cancellationToken).ConfigureAwait(false);
                await ApplyStateChangesAsync(changesForOnline, cancellationToken).ConfigureAwait(false);
                break;
            }
            case (2, 17):
                await SendReplyAsync(
                    header,
                    new SecsItem(
                        SecsItemFormat.A,
                        _clock.GetLocalNow().ToString("yyyyMMddHHmmssff", CultureInfo.InvariantCulture)),
                    cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    private async Task ApplyStateChangesAsync(IReadOnlyList<SimStateChange> changes, CancellationToken cancellationToken)
    {
        UpdateBuiltinVariables();
        if (changes.Count == 0)
        {
            return;
        }

        foreach (var change in changes)
        {
            AddTimeline(
                "state",
                ev: change.EventKey,
                model: change.Model,
                from: change.From,
                to: change.To);
        }

        foreach (var change in changes)
        {
            if (change.EventKey is not null)
            {
                await SendEventAsync(change.EventKey, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void UpdateBuiltinVariables()
    {
        _sv.SetBuiltin("communicationsState", _stateMachine.Communications.ToDisplay());
        _sv.SetBuiltin("controlState", _stateMachine.Control.ToDisplay());
        _sv.SetBuiltin("processingState", _stateMachine.ProcessingDisplay);
    }

    private async Task SendEventAsync(string eventKey, CancellationToken cancellationToken)
    {
        if (!_config.Type.Events.TryGetValue(eventKey, out var eventConfig))
        {
            AddTimeline("error", code: "event_not_found", message: $"未配置事件 '{eventKey}'。");
            return;
        }

        var reports = new List<SecsItem>();
        foreach (var report in eventConfig.Reports)
        {
            var values = new List<SecsItem>();
            foreach (var variableId in report.Variables)
            {
                values.Add(_sv.GetValue(variableId).ToSecsItem());
            }

            reports.Add(SecsItem.List(
                new SecsItem(SecsItemFormat.U4, report.RptId),
                SecsItem.List([.. values])));
        }

        var body = SecsItem.List(
            new SecsItem(SecsItemFormat.U4, 0u),
            new SecsItem(SecsItemFormat.U4, eventConfig.Ceid),
            SecsItem.List([.. reports]));
        await SendCoreAsync(6, 11, true, body, null, "event", eventKey, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendEstablishCommunicationsAsync(CancellationToken cancellationToken)
    {
        var body = SecsItem.List(
            new SecsItem(SecsItemFormat.A, _config.Type.Identity.Mdln),
            new SecsItem(SecsItemFormat.A, _config.Type.Identity.Softrev));
        await SendCoreAsync(1, 13, true, body, null, "establish", null, cancellationToken).ConfigureAwait(false);
    }

    private SecsItem BuildS1F2() => SecsItem.List(
        new SecsItem(SecsItemFormat.A, _config.Type.Identity.Mdln),
        new SecsItem(SecsItemFormat.A, _config.Type.Identity.Softrev));

    private SecsItem BuildS1F14(byte commack) => SecsItem.List(
        new SecsItem(SecsItemFormat.B, new[] { commack }),
        SecsItem.List(
            new SecsItem(SecsItemFormat.A, _config.Type.Identity.Mdln),
            new SecsItem(SecsItemFormat.A, _config.Type.Identity.Softrev)));

    private SecsItem BuildS1F4(SecsItem? request)
    {
        var values = new List<SecsItem>();
        if (request is not null && request.IsList)
        {
            foreach (var child in request.Children)
            {
                if (TryGetUInt(child, out var id) && _sv.TryGetValue(id, out var value))
                {
                    values.Add(value.ToSecsItem());
                }
            }
        }

        return SecsItem.List([.. values]);
    }

    private async Task SendReplyAsync(HsmsHeader request, SecsItem body, CancellationToken cancellationToken)
    {
        if ((request.Function & 1) == 0)
        {
            return;
        }

        await SendCoreAsync(
            request.Stream,
            (byte)(request.Function + 1),
            false,
            body,
            request.SystemBytes,
            "reply",
            null,
            cancellationToken,
            request.SessionId == 0 ? _lastSessionId : request.SessionId).ConfigureAwait(false);
    }

    private async Task SendCoreAsync(
        byte stream,
        byte function,
        bool w,
        SecsItem? body,
        uint? systemBytes,
        string source,
        string? eventKey,
        CancellationToken cancellationToken,
        ushort? headerSessionId = null)
    {
        var connector = _connector;
        if (connector is null)
        {
            AddTimeline("error", code: "send_failed", message: "连接器尚未启动。");
            return;
        }

        byte[] encoded;
        try
        {
            encoded = body is null ? [] : E5ItemCodec.Encode(body);
        }
        catch (Exception ex) when (ex is E5CodecException or SecsValidationException)
        {
            AddTimeline("error", code: "encode_failed", message: ex.Message);
            return;
        }

        var result = await connector.SendAsync(stream, function, w, encoded, systemBytes, cancellationToken).ConfigureAwait(false);
        var logHeader = new TimelineHeader(
            headerSessionId ?? _lastSessionId,
            stream,
            function,
            w,
            result.SystemBytes);
        if (result.Status == SendStatus.Queued)
        {
            AddTimeline(
                "tx",
                source: source,
                header: logHeader,
                body: body is null ? null : ItemTreeJson.ToJsonElement(body),
                name: eventKey);
        }
        else
        {
            AddTimeline(
                "error",
                code: "send_failed",
                message: $"发送未入队：{result.Status}",
                header: logHeader,
                source: source,
                name: eventKey);
        }
    }

    private async Task ExecuteSetSvStepAsync(ScenarioStepConfig step, IReadOnlyDictionary<string, string> inputs, string scenarioId)
    {
        var id = step.SvId!.Value;
        if (!_variablesById.TryGetValue(id, out var definition))
        {
            throw new SimulatorOperationException("sv_not_found", $"未找到 SVID {id}。");
        }

        var value = ResolveStepValue(step.Value!.Value, definition, inputs);
        var view = _sv.Set(id, value);
        AddTimeline("sv", name: definition.Name, message: "scenario", svId: id, value: value.ToDisplayString(), scenarioId: scenarioId);
        _ = view;
    }

    private SvValue ResolveStepValue(JsonElement template, SvDefinition definition, IReadOnlyDictionary<string, string> inputs)
    {
        SvValue value;
        if (template.ValueKind == JsonValueKind.String)
        {
            var raw = template.GetString()!;
            var replaced = ReplacePlaceholders(raw, inputs);
            if (definition.Type == SvType.Ascii)
            {
                value = new SvValue(SvType.Ascii, replaced);
            }
            else
            {
                try
                {
                    using var document = JsonDocument.Parse(replaced);
                    value = SvValue.Parse(definition.Type, document.RootElement, $"scenario.sv.{definition.Id}");
                }
                catch (JsonException)
                {
                    throw new SimulatorOperationException(
                        "scenario_failed",
                        $"场景 setSv 值 '{replaced}' 无法解析为 {SvTypeText.Name(definition.Type)}。");
                }
                catch (SimulatorConfigException ex)
                {
                    throw new SimulatorOperationException("sv_invalid", ex.Message);
                }
            }
        }
        else
        {
            try
            {
                value = SvValue.Parse(definition.Type, template, $"scenario.sv.{definition.Id}");
            }
            catch (SimulatorConfigException ex)
            {
                throw new SimulatorOperationException("sv_invalid", ex.Message);
            }
        }

        try
        {
            definition.ValidateValue(value, $"scenario.sv.{definition.Id}");
        }
        catch (SimulatorConfigException ex)
        {
            throw new SimulatorOperationException("sv_invalid", ex.Message);
        }

        return value;
    }

    private async Task ExecuteSendStepAsync(
        ScenarioStepConfig step,
        IReadOnlyDictionary<string, string> inputs,
        string scenarioId,
        CancellationToken cancellationToken)
    {
        var template = _config.Type.Messages[step.Message!];
        SecsItem? body = null;
        if (template.Body is { } bodyTemplate)
        {
            var substituted = ItemTreeJson.Substitute(bodyTemplate, text => ReplacePlaceholders(text, inputs));
            try
            {
                body = ItemTreeJson.Parse(substituted, $"scenario.{scenarioId}.message.{template.Id}");
            }
            catch (SimulatorConfigException ex)
            {
                throw new SimulatorOperationException("scenario_failed", ex.Message);
            }
        }

        await SendCoreAsync(
            template.Stream,
            template.Function,
            template.W,
            body,
            null,
            "scenario",
            template.Id,
            cancellationToken).ConfigureAwait(false);
    }

    private string ReplacePlaceholders(string text, IReadOnlyDictionary<string, string> inputs)
    {
        var result = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var start = text.IndexOf("${", index, StringComparison.Ordinal);
            if (start < 0)
            {
                result.Append(text, index, text.Length - index);
                break;
            }

            result.Append(text, index, start - index);
            var end = text.IndexOf('}', start + 2);
            if (end < 0)
            {
                throw new SimulatorOperationException("scenario_failed", $"占位符未闭合：{text}");
            }

            var token = text[(start + 2)..end].Trim();
            if (token.StartsWith("input.", StringComparison.Ordinal))
            {
                var name = token["input.".Length..];
                if (!inputs.TryGetValue(name, out var inputValue))
                {
                    throw new SimulatorOperationException("scenario_failed", $"未提供输入 '{name}'。");
                }

                result.Append(inputValue);
            }
            else if (token.StartsWith("sv.", StringComparison.Ordinal))
            {
                var idText = token["sv.".Length..];
                if (!uint.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || !_sv.TryGetValue(id, out var value))
                {
                    throw new SimulatorOperationException("scenario_failed", $"占位符引用了未定义的 SV '{idText}'。");
                }

                result.Append(value.ToDisplayString());
            }
            else
            {
                throw new SimulatorOperationException("scenario_failed", $"未知占位符 '{token}'。");
            }

            index = end + 1;
        }

        return result.ToString();
    }

    private StationState BuildStationState(StationConfig station)
    {
        var occupied = _sv.TryGetValue(station.OccupiedSv, out var occupiedValue) && IsTruthy(occupiedValue);
        string? carrierId = null;
        if (station.CarrierIdSv is { } carrierSv && _sv.TryGetValue(carrierSv, out var carrierValue))
        {
            carrierId = carrierValue.ToDisplayString();
        }

        string? barcode = null;
        if (station.BarcodeSv is { } barcodeSv && _sv.TryGetValue(barcodeSv, out var barcodeValue))
        {
            barcode = barcodeValue.ToDisplayString();
        }

        return new StationState(station.Id, station.Name, station.Kind, occupied, carrierId, barcode, station.Scenarios);
    }

    private static bool IsTruthy(SvValue value)
    {
        if (value.Type == SvType.Boolean)
        {
            return (bool)value.Value;
        }

        if (value.Type == SvType.Binary)
        {
            return ((byte[])value.Value).Any(b => b != 0);
        }

        if (value.Type == SvType.Ascii)
        {
            return !string.IsNullOrEmpty((string)value.Value);
        }

        return value.ToDouble() != 0;
    }

    private TimelineEntry AddTimeline(
        string kind,
        string? ev = null,
        string? source = null,
        TimelineHeader? header = null,
        JsonElement? body = null,
        string? model = null,
        string? from = null,
        string? to = null,
        string? name = null,
        string? message = null,
        string? code = null,
        uint? svId = null,
        string? scenarioId = null,
        string? value = null)
    {
        lock (_timelineGate)
        {
            var seq = ++_nextSeq;
            var entry = new TimelineEntry(
                seq,
                _clock.GetLocalNow().ToString("O", CultureInfo.InvariantCulture),
                kind,
                ev,
                source,
                header,
                body,
                model,
                from,
                to,
                name,
                message,
                code,
                svId,
                scenarioId,
                value);
            _timeline.Add(entry);
            if (_timeline.Count > MaxTimelineEntries)
            {
                _timeline.RemoveAt(0);
            }

            foreach (var subscriber in _subscribers)
            {
                subscriber.Publish(entry);
            }

            if (_logFile is not null)
            {
                _logFile.WriteLine(SimulatorJson.SerializeTimeline(entry));
            }

            return entry;
        }
    }

    private void Unsubscribe(TimelineSubscription subscription)
    {
        lock (_timelineGate)
        {
            _subscribers.Remove(subscription);
        }
    }

    private static TimelineHeader ToTimelineHeader(HsmsHeader header)
        => new(header.SessionId, header.Stream, header.Function, header.WBit, header.SystemBytes);

    private static bool TryGetUInt(SecsItem item, out uint value)
    {
        value = 0;
        if (item.IsList)
        {
            return false;
        }

        try
        {
            value = item.Format switch
            {
                SecsItemFormat.U1 => (byte)item.Value!,
                SecsItemFormat.U2 => (ushort)item.Value!,
                SecsItemFormat.U4 => (uint)item.Value!,
                SecsItemFormat.U8 => checked((uint)(ulong)item.Value!),
                SecsItemFormat.I1 => checked((uint)(sbyte)item.Value!),
                SecsItemFormat.I2 => checked((uint)(short)item.Value!),
                SecsItemFormat.I4 => checked((uint)(int)item.Value!),
                _ => throw new InvalidCastException(),
            };
            return true;
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    private static byte ExtractAckByte(SecsItem? item)
    {
        if (item is null)
        {
            return 1;
        }

        if (item.IsList)
        {
            if (item.Children.Count == 0)
            {
                return 1;
            }

            return ExtractAckByte(item.Children[0]);
        }

        try
        {
            return item.Format switch
            {
                SecsItemFormat.B => ((byte[])item.Value!).Length > 0 ? ((byte[])item.Value!)[0] : (byte)0,
                SecsItemFormat.U1 => (byte)item.Value!,
                SecsItemFormat.U2 => (byte)(ushort)item.Value!,
                SecsItemFormat.U4 => (byte)(uint)item.Value!,
                SecsItemFormat.I1 => (byte)(sbyte)item.Value!,
                SecsItemFormat.I2 => (byte)(short)item.Value!,
                SecsItemFormat.I4 => (byte)(int)item.Value!,
                _ => 1,
            };
        }
        catch (InvalidCastException)
        {
            return 1;
        }
    }

    private static IPAddress ResolveHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return IPAddress.Loopback;
        }

        if (host == "*")
        {
            return IPAddress.Any;
        }

        if (IPAddress.TryParse(host, out var address))
        {
            return address;
        }

        var addresses = Dns.GetHostAddresses(host);
        if (addresses.Length == 0)
        {
            throw new SimulatorOperationException("connect_failed", $"无法解析主机 '{host}'。");
        }

        return addresses[0];
    }

    void IConnectorEventSink.OnEvent(in ConnectorEvent connectorEvent)
    {
        var connector = _connector;
        if (connector is not null && connector.ConnId >= 0 && connectorEvent.ConnId != connector.ConnId)
        {
            return;
        }

        var copy = connectorEvent;
        _work.Writer.TryWrite(new WorkItem(copy, default, null));
    }

    bool IConnectorFrameSink.OnFrame(in InboundFrame frame)
    {
        var connector = _connector;
        if (connector is not null && connector.ConnId >= 0 && frame.ConnId != connector.ConnId)
        {
            return true;
        }

        var header = frame.Header;
        var body = frame.Body.IsEmpty ? [] : System.Buffers.BuffersExtensions.ToArray(frame.Body);
        _work.Writer.TryWrite(new WorkItem(null, header, body));
        return true;
    }

    private readonly record struct WorkItem(ConnectorEvent? Event, HsmsHeader? Header, byte[]? Body);
}
