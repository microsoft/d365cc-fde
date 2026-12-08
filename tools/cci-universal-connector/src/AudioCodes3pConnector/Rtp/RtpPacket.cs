namespace AudioCodes3pConnector.Rtp;

/// <summary>
/// Minimal RTP packet parser (RFC 3550).
/// Only fields needed for audio extraction are exposed.
/// </summary>
internal sealed class RtpPacket
{
    public byte   Version       { get; }
    public bool   Padding       { get; }
    public bool   Extension     { get; }
    public byte   CsrcCount     { get; }
    public bool   Marker        { get; }
    public byte   PayloadType   { get; }
    public ushort SequenceNumber { get; }
    public uint   Timestamp     { get; }
    public uint   Ssrc          { get; }
    public byte[] Payload       { get; }

    private RtpPacket(
        byte version, bool padding, bool extension, byte csrcCount,
        bool marker, byte payloadType, ushort sequenceNumber,
        uint timestamp, uint ssrc, byte[] payload)
    {
        Version        = version;
        Padding        = padding;
        Extension      = extension;
        CsrcCount      = csrcCount;
        Marker         = marker;
        PayloadType    = payloadType;
        SequenceNumber = sequenceNumber;
        Timestamp      = timestamp;
        Ssrc           = ssrc;
        Payload        = payload;
    }

    /// <summary>
    /// Attempts to parse an RTP packet from a raw UDP datagram.
    /// Returns <see langword="null"/> if the datagram is too short or has an
    /// unsupported version.
    /// </summary>
    public static RtpPacket? TryParse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12) return null;

        byte version  = (byte)((data[0] >> 6) & 0x03);
        if (version != 2) return null;

        bool padding   = (data[0] & 0x20) != 0;
        bool extension = (data[0] & 0x10) != 0;
        byte csrc      = (byte)(data[0] & 0x0f);
        bool marker    = (data[1] & 0x80) != 0;
        byte pt        = (byte)(data[1] & 0x7f);

        ushort seq = (ushort)((data[2] << 8) | data[3]);
        uint   ts  = (uint)((data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7]);
        uint   ssrc = (uint)((data[8] << 24) | (data[9] << 16) | (data[10] << 8) | data[11]);

        int headerLen = 12 + csrc * 4;
        if (extension && data.Length >= headerLen + 4)
        {
            // Skip extension header
            int extLen = (data[headerLen + 2] << 8 | data[headerLen + 3]);
            headerLen += 4 + extLen * 4;
        }

        if (data.Length <= headerLen) return null;

        int payloadEnd = data.Length;
        if (padding && payloadEnd > headerLen)
            payloadEnd -= data[data.Length - 1];

        if (payloadEnd <= headerLen) return null;

        var payload = data[headerLen..payloadEnd].ToArray();

        return new RtpPacket(version, padding, extension, csrc,
                             marker, pt, seq, ts, ssrc, payload);
    }

    // ── RFC 2833 / RFC 4733 telephone-event helpers ───────────────────────────

    /// <summary>Standard payload type for telephone-events (PT=101 per SDP negotiation).</summary>
    public const byte TelephoneEventPayloadType = 101;

    /// <summary>
    /// Decodes an RFC 2833/4733 telephone-event payload and returns the DTMF
    /// digit character, or <see langword="null"/> if the packet is not the final
    /// event packet (end-bit not set) or the event code is unrecognised.
    ///
    /// DTMF events are sent as 3 identical RTP packets for redundancy; only the
    /// packet with the end-bit set is used to fire the digit exactly once.
    /// </summary>
    public static string? TryDecodeDtmfDigit(byte[] payload)
    {
        if (payload.Length < 4) return null;

        // Byte 1 bit 7 = End bit — final packet for this event
        bool endBit = (payload[1] & 0x80) != 0;
        if (!endBit) return null;

        return payload[0] switch   // event code
        {
            var e when e <= 9 => e.ToString(),
            10 => "*",
            11 => "#",
            12 => "A",
            13 => "B",
            14 => "C",
            15 => "D",
            _  => null   // flash, fax tones, etc. — ignore
        };
    }
}
