using System.Net;
using System.Net.Sockets;

namespace AudioCodes3pConnector.Rtp;

/// <summary>
/// Sends RTP packets to a remote UDP endpoint (the SBC).
/// Used in active mode to push AI agent TTS audio and silence back to the caller.
/// A SemaphoreSlim ensures the sequence-number/timestamp state is updated
/// atomically even when the silence loop and TTS handler call concurrently.
/// </summary>
internal sealed class RtpSender : IAsyncDisposable
{
    private readonly UdpClient       _udp;
    private readonly bool            _ownsSocket;
    private IPEndPoint               _target;
    private readonly SemaphoreSlim   _lock = new(1, 1);
    private ushort                   _sequenceNumber;
    private uint                     _timestamp;
    private readonly uint            _ssrc;

    public string TargetIp   { get; private set; }
    public int    TargetPort { get; private set; }

    public RtpSender(string targetIp, int targetPort)
    {
        TargetIp    = targetIp;
        TargetPort  = targetPort;
        _target     = new IPEndPoint(IPAddress.Parse(targetIp), targetPort);
        _udp        = new UdpClient();
        _ownsSocket = true;
        _ssrc       = (uint)Random.Shared.NextInt64(0, uint.MaxValue);
    }

    /// <summary>
    /// Creates a sender that shares <paramref name="sharedSocket"/> with an
    /// <see cref="RtpReceiver"/>.  Sending from the same socket means the SBC
    /// sees our packets arriving on the receiver's port and uses symmetric RTP
    /// to send its own audio back to that same port.
    /// </summary>
    public RtpSender(UdpClient sharedSocket, string targetIp, int targetPort)
    {
        TargetIp    = targetIp;
        TargetPort  = targetPort;
        _target     = new IPEndPoint(IPAddress.Parse(targetIp), targetPort);
        _udp        = sharedSocket;
        _ownsSocket = false;   // caller owns the socket lifetime
        _ssrc       = (uint)Random.Shared.NextInt64(0, uint.MaxValue);
    }

    /// <summary>
    /// Sends one RTP packet.  For PCMU (8 kHz, 20 ms frame) the payload is
    /// 160 bytes and the timestamp increments by 160 per call.
    /// Thread-safe: the send lock serialises concurrent callers so the
    /// sequence number and timestamp remain consistent.
    /// </summary>
    /// <summary>Updates the RTP target endpoint (e.g. after a SIP re-INVITE changes the caller's RTP address).</summary>
    public async Task UpdateTargetAsync(string ip, int port)
    {
        await _lock.WaitAsync();
        try { _target = new IPEndPoint(IPAddress.Parse(ip), port); }
        finally { _lock.Release(); }
        TargetIp   = ip;
        TargetPort = port;
    }

    public async Task SendAsync(byte[] payload, byte payloadType = 0,
                                CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var packet = BuildPacket(payload, payloadType);
            await _udp.SendAsync(packet, _target, ct);
            unchecked
            {
                _sequenceNumber++;
                _timestamp += (uint)payload.Length;   // 160 per 20 ms PCMU frame
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private byte[] BuildPacket(byte[] payload, byte payloadType)
    {
        var pkt = new byte[12 + payload.Length];
        pkt[0] = 0x80;          // V=2, P=0, X=0, CC=0
        pkt[1] = payloadType;   // M=0, PT
        pkt[2] = (byte)(_sequenceNumber >> 8);
        pkt[3] = (byte)_sequenceNumber;
        pkt[4] = (byte)(_timestamp >> 24);
        pkt[5] = (byte)(_timestamp >> 16);
        pkt[6] = (byte)(_timestamp >> 8);
        pkt[7] = (byte)_timestamp;
        pkt[8]  = (byte)(_ssrc >> 24);
        pkt[9]  = (byte)(_ssrc >> 16);
        pkt[10] = (byte)(_ssrc >> 8);
        pkt[11] = (byte)_ssrc;
        Buffer.BlockCopy(payload, 0, pkt, 12, payload.Length);
        return pkt;
    }

    public ValueTask DisposeAsync()
    {
        _lock.Dispose();
        if (_ownsSocket) _udp.Dispose();
        return ValueTask.CompletedTask;
    }
}
