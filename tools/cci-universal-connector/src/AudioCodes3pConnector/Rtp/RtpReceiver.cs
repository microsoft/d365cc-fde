using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AudioCodes3pConnector.Rtp;

/// <summary>
/// Listens on a single UDP port for RTP packets from the SBC.
/// Fires <see cref="PacketReceived"/> for each valid RTP packet decoded.
/// </summary>
internal sealed class RtpReceiver : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly ILogger   _logger;
    private readonly int       _port;
    private readonly CancellationTokenSource _cts = new();
    private Task? _receiveLoop;

    /// <param name="streamIndex">0 = caller, 1 = agent – passed back in the event.</param>
    public int StreamIndex { get; }

    public event Action<int, RtpPacket>? PacketReceived;
    public event Action<int>?            StreamEnded;

    /// <summary>Timestamp of the most recent RTP packet received (UTC).</summary>
    public DateTimeOffset LastPacketAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>
    /// The underlying UDP socket.  Shared with <see cref="RtpSender"/> in active
    /// mode so both use the same local port, which is required for symmetric RTP:
    /// the SBC sends its audio back to whichever port it first receives packets from.
    /// </summary>
    public UdpClient UdpSocket => _udp;

    public RtpReceiver(int port, int streamIndex, ILogger logger)
    {
        _port        = port;
        StreamIndex  = streamIndex;
        _logger      = logger;

        _udp = new UdpClient(new IPEndPoint(IPAddress.Any, port))
        {
            Client = { ReceiveBufferSize = 65536 }
        };
    }

    public void Start()
    {
        _receiveLoop = ReceiveLoopAsync(_cts.Token);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        _logger.LogInformation("RTP receiver started on UDP port {Port} (stream {Stream})",
            _port, StreamIndex);

        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException ex)
            {
                _logger.LogWarning(ex, "UDP receive error on port {Port}", _port);
                break;
            }

            var packet = RtpPacket.TryParse(result.Buffer);
            if (packet == null) continue;

            LastPacketAt = DateTimeOffset.UtcNow;
            try { PacketReceived?.Invoke(StreamIndex, packet); }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unhandled exception in PacketReceived handler");
            }
        }

        _logger.LogInformation("RTP receiver stopped on port {Port}", _port);
        StreamEnded?.Invoke(StreamIndex);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _udp.Dispose();
        if (_receiveLoop != null)
        {
            try { await _receiveLoop.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { /* ignore */ }
        }
        _cts.Dispose();
    }
}
