namespace DeepSeekCHAN.Services.Apps;

public sealed record AppManagerInfo(
    string Id,
    string DisplayName,
    string Version,
    bool Enabled,
    bool Ready,
    bool Found,
    string ExecutablePath,
    string StatusText,
    bool Initializing);
