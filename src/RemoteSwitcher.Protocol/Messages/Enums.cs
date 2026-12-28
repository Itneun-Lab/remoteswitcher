namespace RemoteSwitcher.Protocol.Messages;

/// <remarks>
/// Hello, HelloReply, Auth, AuthResult, Disconnect, Ping/Pong and the AgentUpdate* messages are the
/// version-independent bootstrap: their numbers and layouts must never change, so any app can still
/// update any agent.
/// </remarks>
public enum MessageType : byte
{
    Hello = 1,
    HelloReply = 2,
    Auth = 3,
    AuthResult = 4,
    Ping = 5,
    Pong = 6,
    Disconnect = 7,
    Status = 8,
    ClientInfo = 9,

    MonitorList = 20,
    SelectMonitor = 21,
    SetQuality = 22,
    Frame = 23,
    FrameAck = 24,
    CursorShape = 25,
    RequestKeyFrame = 26,
    SetCodec = 27,

    MouseInput = 40,
    KeyInput = 41,
    SendSas = 42,

    ClipboardText = 60,
    ClipboardImage = 61,

    SetAudio = 65,
    AudioFrame = 66,

    DirListRequest = 70,
    DirListReply = 71,
    FileOffer = 72,
    FileDownloadRequest = 73,
    FileAccept = 74,
    FileChunk = 75,
    FileComplete = 76,
    FileCancel = 77,

    ClipboardUploadEntry = 80,
    ClipboardUploadCommit = 81,
    ClipboardUploadDone = 82,
    ClipboardFileList = 83,

    AgentUpdateBegin = 90,
    AgentUpdateChunk = 91,
    AgentUpdateCommit = 92,
    AgentUpdateStatus = 93,
}

public enum AuthFailure : byte
{
    None = 0,
    InvalidCredentials = 1,
    NotAdministrator = 2,
    LockedOut = 3,
}

public enum DisconnectReason : byte
{
    Normal = 0,
    VersionMismatch = 1,
    Replaced = 2,
    AuthFailed = 3,
    Error = 4,
    ServerShutdown = 5,
    Timeout = 6,
}

public enum AgentStatus : byte
{
    Ready = 0,
    HelperStarting = 1,
    /// <summary>The console user's session moved to an RDP connection, so the physical screen is locked.</summary>
    ConsoleLocked = 2,
    SecureDesktop = 3,
    /// <summary>A one-off message for the user (e.g. an action that is unavailable).</summary>
    Notice = 4,
}

public enum QualityPreset : byte
{
    High = 0,
    Normal = 1,
    Low = 2,
}

public enum TileCodec : byte
{
    Jpeg = 1,

    /// <summary>One tile covering the whole frame; frames depend on earlier ones until the next key frame.</summary>
    H264 = 2,
}

public enum MouseAction : byte
{
    Move = 0,
    Down = 1,
    Up = 2,
    Wheel = 3,
    HorizontalWheel = 4,
}

public enum MouseButton : byte
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 3,
    X1 = 4,
    X2 = 5,
}

[Flags]
public enum KeyFlags : byte
{
    None = 0,
    KeyUp = 1,
    Extended = 2,
}
