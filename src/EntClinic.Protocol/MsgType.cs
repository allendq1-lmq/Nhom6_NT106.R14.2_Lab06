namespace EntClinic.Protocol;

/// <summary>
/// Supported message types in the custom TCP framing header.
/// </summary>
public enum MsgType : byte
{
    /// <summary>Client command or request serialized as UTF-8 JSON.</summary>
    Command = 0x01,

    /// <summary>Server response or acknowledgment serialized as UTF-8 JSON.</summary>
    Response = 0x02,

    /// <summary>Server push or broadcast event serialized as UTF-8 JSON.</summary>
    Event = 0x03,

    /// <summary>Binary file chunk packet with JSON metadata header and raw chunk bytes.</summary>
    FileChunk = 0x04
}
