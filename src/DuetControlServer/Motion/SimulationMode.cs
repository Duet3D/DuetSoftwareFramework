namespace DuetControlServer.Motion;

/// <summary>
/// What M37 S makes of the moves, numbered as RepRapFirmware's <c>SimulationMode</c>
/// </summary>
internal enum SimulationMode
{
    /// <summary>Not simulating</summary>
    Off = 0,

    /// <summary>Simulating step generation</summary>
    Debug = 1,

    /// <summary>Timing the moves without generating steps</summary>
    Normal = 2,

    /// <summary>Planning the moves and doing nothing with them</summary>
    Partial = 3
}
