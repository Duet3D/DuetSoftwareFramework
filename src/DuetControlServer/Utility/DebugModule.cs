namespace DuetControlServer.Utility;

/// <summary>
/// A module whose debugging <c>M111 P</c> turns on and off
/// </summary>
/// <remarks>
/// Numbered and named as RepRapFirmware's <c>Module</c> enum (<c>RepRapFirmware.h</c>), because the
/// number is what <c>M111 P</c> takes and the name is what the <c>M111</c> report prints. The native
/// library's <c>Module</c> (<c>Platform/Log.h</c>) has the same numbering, so the number crosses the C
/// ABI unchanged
/// </remarks>
public enum DebugModule
{
    /// <summary>Platform</summary>
    Platform = 0,

    /// <summary>Network</summary>
    Network = 1,

    /// <summary>Webserver</summary>
    Webserver = 2,

    /// <summary>G-code interpretation</summary>
    Gcodes = 3,

    /// <summary>Motion: move planning, homing and endstops (<see cref="MoveDebugFlag"/>)</summary>
    Move = 4,

    /// <summary>Heat</summary>
    Heat = 5,

    /// <summary>Kinematics</summary>
    Kinematics = 6,

    /// <summary>Input shaping</summary>
    InputShaping = 7,

    /// <summary>Debug</summary>
    Debug = 8,

    /// <summary>Print monitor</summary>
    PrintMonitor = 9,

    /// <summary>Storage</summary>
    Storage = 10,

    /// <summary>Port control</summary>
    PortControl = 11,

    /// <summary>Duet expansion</summary>
    DuetExpansion = 12,

    /// <summary>Filament sensors</summary>
    FilamentSensors = 13,

    /// <summary>WiFi</summary>
    WiFi = 14,

    /// <summary>Display</summary>
    Display = 15,

    /// <summary>SBC interface</summary>
    SbcInterface = 16,

    /// <summary>CAN</summary>
    CAN = 17,

    /// <summary>Expansion</summary>
    Expansion = 18
}
