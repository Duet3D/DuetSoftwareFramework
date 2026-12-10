namespace DuetControlServer.Utility;

/// <summary>
/// Bit numbers of the <see cref="DebugModule.Move"/> debug flags
/// </summary>
/// <remarks>
/// RepRapFirmware's <c>MoveDebugFlags</c>, which the native motion engine reads as well
/// (<c>Motion/MoveDebugFlags.h</c>). <c>M111 P4 S1</c> sets the lowest eight
/// </remarks>
public enum MoveDebugFlag
{
    /// <summary>Moves that went wrong</summary>
    PrintBadMoves = 0,

    /// <summary>Every move: as it is submitted, as it is prepared, and the endstop and probe events of the moves that watch them</summary>
    PrintAllMoves = 1,

    /// <summary>Collision avoidance between motion systems</summary>
    CollisionData = 2,

    /// <summary>The lookahead</summary>
    Lookahead = 8,

    /// <summary>Bed probing results: in RepRapFirmware, the probe offsets of a <c>G30 S</c> calibration and a scanning probe's calibration</summary>
    ZProbing = 9,

    /// <summary>Axis and drive allocation between motion systems</summary>
    AxisAllocation = 10,

    /// <summary>Simulated stepping drivers</summary>
    SimulateSteppingDrivers = 11,

    /// <summary>Move segments</summary>
    Segments = 12,

    /// <summary>Phase stepping</summary>
    PhaseStep = 13,

    /// <summary>Coordinate transforms</summary>
    PrintTransforms = 14,

    /// <summary>Halt when <see cref="PrintBadMoves"/> finds motion that was lost</summary>
    HaltOnBadMotion = 15
}
