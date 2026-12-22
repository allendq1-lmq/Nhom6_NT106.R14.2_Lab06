namespace EntClinic.Protocol;

/// <summary>
/// Represents a single framed TCP packet: [4-byte BE Length][1-byte MsgType][Payload].
/// </summary>
public sealed record PacketFrame(MsgType MsgType, byte[] Payload);
