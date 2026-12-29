using System.Net;
using System.Threading.Channels;
using OpenCim.Secs.Connector;
using OpenCim.Secs.Contracts;
using OpenCim.Secs.Parser;

namespace OpenCIM.GEM.EquipmentSim.Tests;

/// <summary>
/// 测试用主机端（ACTIVE HSMS）：替原先的 Eap.SecsSim 主机，只实现 GEM 设备测试所需的
/// S1F13/S1F1/S1F15/S1F17/S1F3 发送，以及 S1F1 → S1F2、S6F11 → S6F12 自动应答。
/// </summary>
internal sealed class TestHostPeer : IAsyncDisposable
{
    private readonly HsmsStandaloneConnector _connector;
    private readonly ConnectorFrameQueue _queue = new(64);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private int _disposed;

    public TestHostPeer(int passivePort)
    {
        _connector = new HsmsStandaloneConnector(new StandaloneConnectorOptions
        {
            Role = ConnectorRole.Active,
            RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, passivePort),
            DeviceId = 0,
            FrameSink = _queue,
        });
        _pump = Task.Run(PumpAsync);
    }

    public HsmsState ConnectionState => _connector.State;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _connector.StartAsync(cancellationToken).ConfigureAwait(false);
        await Wait.UntilAsync(
            () => Task.FromResult(_connector.State == HsmsState.Selected),
            "test host peer did not become Selected").ConfigureAwait(false);
    }

    public ValueTask<SendResult> SendAsync(string name, CancellationToken cancellationToken = default)
        => name switch
        {
            "EstablishComm" => _connector.SendAsync(1, 13, true, Encode(SecsItem.List()), cancellationToken: cancellationToken),
            "AreYouThere" => _connector.SendAsync(1, 1, true, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken),
            "RequestOffline" => _connector.SendAsync(1, 15, true, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken),
            "RequestOnline" => _connector.SendAsync(1, 17, true, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken),
            "QueryCarrierId" => _connector.SendAsync(
                1,
                3,
                true,
                Encode(SecsItem.List(new SecsItem(SecsItemFormat.U4, 3001u))),
                cancellationToken: cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "未知主机动作。"),
        };

    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cts.Cancel();
        _queue.Complete();
        _connector.Close();
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        await _connector.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await CloseAsync().ConfigureAwait(false);
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var frame in _queue.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await HandleFrameAsync(frame, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
    }

    private async Task HandleFrameAsync(QueuedFrame frame, CancellationToken cancellationToken)
    {
        if (frame.Header.SType != 0 || frame.Header.Function % 2 == 0)
        {
            return;
        }

        if (frame.Header.Stream == 1 && frame.Header.Function == 1)
        {
            var body = SecsItem.List(
                new SecsItem(SecsItemFormat.A, "LP-SIM"),
                new SecsItem(SecsItemFormat.A, "1.0.0"));
            await _connector.SendAsync(1, 2, false, Encode(body), frame.Header.SystemBytes, cancellationToken).ConfigureAwait(false);
        }
        else if (frame.Header.Stream == 6 && frame.Header.Function == 11)
        {
            var body = SecsItem.List(new SecsItem(SecsItemFormat.B, new byte[] { 0 }));
            await _connector.SendAsync(6, 12, false, Encode(body), frame.Header.SystemBytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private static byte[] Encode(SecsItem item) => E5ItemCodec.Encode(item);
}
