// Public API shared by the engine, the Claude bridge and the UI. Keep these stable.
namespace CardputerRemote;

public sealed class EngineSettings
{
    public bool UnicodeTyping { get; set; }
    public bool AllowShell { get; set; }
    public int MaxFPS { get; set; } = 24;
    public int MaxQuality { get; set; } = 85;
    public int PacingMicros { get; set; } = 150;
    public AspectMode DefaultAspect { get; set; } = AspectMode.Fit;
    public EngineSettings Clone() => (EngineSettings)MemberwiseClone();
}

public sealed record DeviceRow(string Id, string Name, string IP, bool Paired, bool Online, bool ShowingCode);

/// Everything the UI shows, captured on the engine thread.
public sealed record EngineSnapshot(
    string? ConnectedName, string ConnectedIP, bool ClaudeOnly, string Stats, string DisplayName,
    IReadOnlyList<DeviceRow> Nearby, IReadOnlyList<DeviceRow> Paired,
    string? PairStatus, bool? PairStatusOK, IReadOnlyList<string> WaitingCodes,
    IRenderedFrame? Preview, string? ListenError, IReadOnlyList<string> LocalIPs,
    ClaudeStatus Claude, IReadOnlyList<ClaudeLiveRow> ClaudeLive);

// ---------------------------------------------------------------- Claude bridge

public sealed class ClaudeSettings
{
    public string ClaudePath { get; set; } = "";        // empty = auto-detect
    public bool AllowBypass { get; set; }
    public string DefaultModel { get; set; } = "default";
    public List<string> PinnedFolders { get; set; } = new();
    public ClaudeSettings Clone() => new() { ClaudePath = ClaudePath, AllowBypass = AllowBypass, DefaultModel = DefaultModel, PinnedFolders = new(PinnedFolders) };
}

/// Found = CLI located; LoggedIn: -1 unknown/checking, 0 no, 1 yes.
public sealed record ClaudeStatus(bool Found, string Version, int LoggedIn, string? Path);

public sealed record ClaudeLiveRow(string Id, string Title, string Kind, string Folder, string State);

/// The Claude Code bridge (see the Mac's ClaudeBridge.swift). All calls happen on the engine queue
/// unless noted; implementations must be safe to call from there and post their own async work to it.
public interface IClaudeBridge
{
    ClaudeSettings Settings { get; set; }
    Action<string>? OnLog { get; set; }
    Action? OnChange { get; set; }
    /// Handles one "CC <rid> <VERB> <args>" request; returns the payload ("ok ..." / "err ...").
    string Handle(string verb, string args);
    void Housekeeping();                       // once a second
    void RefreshLoginState(bool force = false);
    ClaudeStatus Status { get; }
    IReadOnlyList<ClaudeLiveRow> LiveRows();
    void EndSession(string id);
    void EndAll();                             // app quitting: stop every claude process
}
