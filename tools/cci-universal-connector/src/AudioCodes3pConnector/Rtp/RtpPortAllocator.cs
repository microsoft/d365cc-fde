using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AudioCodes3pConnector.Rtp;

/// <summary>
/// Thread-safe pool of even-numbered UDP ports (RFC 3550 requires RTP on an
/// even port and RTCP on the next odd port).
/// </summary>
internal sealed class RtpPortAllocator
{
    private readonly Queue<int> _available = new();
    private readonly HashSet<int> _inUse   = [];
    private readonly object _lock           = new();
    private readonly ILogger<RtpPortAllocator> _logger;

    public RtpPortAllocator(IOptions<ConnectorOptions> opts, ILogger<RtpPortAllocator> logger)
    {
        _logger = logger;
        var o = opts.Value;

        // Pre-populate pool with even ports in the configured range
        int start = o.RtpPortRangeStart % 2 == 0
            ? o.RtpPortRangeStart
            : o.RtpPortRangeStart + 1;

        for (int p = start; p <= o.RtpPortRangeEnd - 1; p += 2)
            _available.Enqueue(p);

        _logger.LogInformation("RTP port pool initialised with {Count} ports ({Start}–{End})",
            _available.Count, start, o.RtpPortRangeEnd);
    }

    /// <summary>
    /// Allocates a pair of consecutive even UDP ports for one RTP stream.
    /// Returns the even RTP port; the odd port+1 is reserved for RTCP.
    /// Throws <see cref="InvalidOperationException"/> when the pool is exhausted.
    /// </summary>
    public int Allocate()
    {
        lock (_lock)
        {
            if (_available.Count == 0)
                throw new InvalidOperationException("RTP port pool exhausted.");

            int port = _available.Dequeue();
            _inUse.Add(port);
            return port;
        }
    }

    /// <summary>Returns a port back to the pool.</summary>
    public void Release(int port)
    {
        lock (_lock)
        {
            if (_inUse.Remove(port))
                _available.Enqueue(port);
        }
    }

    public int Available { get { lock (_lock) return _available.Count; } }
    public int InUse     { get { lock (_lock) return _inUse.Count; } }
}
