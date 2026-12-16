using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetAPI.Utility;
using DuetAPI;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Link;
using DuetControlServer.Link.Expansion;
using DuetControlServer.Motion.Kinematics;
using DuetControlServer.Motion;
using DuetControlServer.Model;
using DuetControlServer.Ports;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// The machine configuration M-codes, ported from RepRapFirmware's <c>GCodes::HandleMcode</c>
/// </summary>
/// <remarks>
/// <para>
/// These are dispatched from the one switch in <see cref="ProcessAsync"/> like every other M-code;
/// only their bodies live here, to keep that switch readable as it grows.
/// </para>
/// <para>
/// Most of these write the object model and nothing else: <c>move.axes[]</c>,
/// <c>move.extruders[]</c> and <c>move.motionSystems[]</c> are the configuration, and
/// <see cref="Motion.MotionParameters"/> is rebuilt from them. A setting that every move carries
/// with it is written through <see cref="UpdateMoveTuningAsync"/>, which rebuilds the snapshot even
/// when the code is refused part-way; one that changes what a microstep means, or the engine's
/// shape, goes through <see cref="Motion.MovePlanner.ReconfigureAsync"/> at standstill. There is
/// deliberately no second copy of a setting anywhere in this file.
/// </para>
/// <para>
/// The geometry is the exception, and is being made the rule: M665, M666 and M669 configure
/// <see cref="Motion.MovePlanner.Geometry"/> and write <c>move.kinematics</c> from it, rather than
/// writing the object model and having the geometry derived back out of it.
/// </para>
/// <para>
/// RepRapFirmware supports drivers on the main board and drivers on CAN-connected expansion boards,
/// and most of these codes carry two implementations because of it. Here there is only the second
/// kind, so the local-hardware half of each code is not ported and every driver is addressed over CAN.
/// </para>
/// <para>
/// Codes that change what a microstep means - steps per mm, microstepping, driver mapping - wait for
/// the machine to stop first. See <see cref="Motion.MovePlanner.StandstillAsync"/> for why
/// flushing the code pipeline is not sufficient on its own.
/// </para>
/// </remarks>
internal partial class MCodeHandler
{

    /// <summary>Absolute floor for the minimum movement speed, in mm/s (RepRapFirmware's AbsoluteMinFeedrate)</summary>
    private const float AbsoluteMinFeedrateMmPerSec = 0.001f;

    /// <summary>Seconds per minute, for the object model's mm/min speeds</summary>
    private const float SecondsPerMinute = 60.0f;

    /// <summary>Step timings M569 T carries: the pulse widths and the setup and hold times</summary>
    /// <remarks>RepRapFirmware reads four of them and lets one stand for all (<c>Move::ConfigureDriver</c>,
    /// <c>numTimings = ARRAY_SIZE(timings)</c> with padding)</remarks>
    private const int DriverStepTimings = 4;

    /// <summary>Smallest speed or extrusion factor M220 and M221 accept, as a fraction</summary>
    private const float MinOverrideFactor = 0.01f;

    /// <summary>How far one relative M290 may babystep, in mm</summary>
    private const float MaxRelativeBabystep = 1.0f;

    /// <summary>
    /// Shortest interval in ms between an endstop reporting twice (RepRapFirmware's <c>SwitchEndstop::MinimumSwitchReportInterval</c>)
    /// </summary>
    private const ushort EndstopMinReportInterval = 30;

    /// <summary>
    /// The reply when the motion engine would not take the new machine description
    /// </summary>
    /// <remarks>
    /// The engine refuses a description it cannot plan for, and a code that changed the configuration
    /// and reported success anyway leaves the machine running on the description it had before with
    /// nothing said. The next move makes that visible; returning this makes it visible at the code
    /// that caused it, in the same words
    /// </remarks>
    private static Message MotionConfigRejected
        => new(MessageType.Error, "The motion configuration was not applied; no moves can be planned until it is");

    /// <summary>
    /// M92: set or report the steps per mm of each drive
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleStepsPerMmAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate = [];
        return ApplyThenSendAsync(async () =>
        {
            // S is the microstepping the given values are quoted at, which lets a configuration be
            // written against one microstepping and used at another
            code.TryGetUInt('S', out uint quotedAtMicrostepping);
            bool seen = false;

            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                Move move = model.Move;

                foreach (Axis axis in move.Axes)
                {
                    // Steps per millimetre is what every later move is planned against, so zero is
                    // refused rather than stored (RRF GCodes2.cpp case 92, GetPositiveFValue)
                    if (code.HasParameter(axis.Letter))
                    {
                        axis.StepsPerMm = ScaleForMicrostepping(code.GetPositiveFloat(axis.Letter),
                                                                quotedAtMicrostepping, axis.Microstepping.Value);
                        AddDrivers(toUpdate, axis.Drivers, axis.StepsPerMm, axis.Microstepping);
                        seen = true;
                    }
                }

                if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? extruderValues, pad: true, min: 0.01f))
                {
                    for (int i = 0; i < extruderValues.Length; i++)
                    {
                        Extruder extruder = move.Extruders[i];
                        extruder.StepsPerMm = ScaleForMicrostepping(extruderValues[i], quotedAtMicrostepping, extruder.Microstepping.Value);
                        AddDriver(toUpdate, extruder.Driver, extruder.StepsPerMm, extruder.Microstepping);
                    }
                    seen = true;
                }

                return seen ? null : new Message(MessageType.Success,
                    ReportPerDrive(move, "Steps/mm: ",
                                   axis => axis.StepsPerMm.ToString("F3", CultureInfo.InvariantCulture),
                                   extruder => extruder.StepsPerMm.ToString("F3", CultureInfo.InvariantCulture)));
            }
        }, token => UpdateRemoteDriversAsync(toUpdate, token), reconfigure: true, cancellationToken);
    }

    /// <summary>
    /// M201: set or report the acceleration of each drive. M201.1 does the same for the reduced
    /// accelerations used by probing and stall homing moves
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Accelerations are not held by the engine at all - every move carries its own in
    /// MoveParamsHeader. RepRapFirmware takes no lock here either, except for the S-curve T parameter
    /// </remarks>
    private ValueTask<Message> HandleAccelerationsAsync(Commands.Code code, bool reduced, CancellationToken cancellationToken)
    {
        return UpdateMoveTuningAsync(move =>
        {
            bool seen = false;
            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetFloat(axis.Letter, out float value, min: 0.0f))
                {
                    float acceleration = MathF.Max(value, Move.MinimumAcceleration);
                    if (reduced)
                    {
                        axis.ReducedAcceleration = acceleration;
                    }
                    else
                    {
                        axis.Acceleration = acceleration;
                    }
                    seen = true;
                }
            }

            if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? extruderValues, pad: true, min: 0.0f))
            {
                // TODO RRF stores M201.1 E as each extruder's reduced acceleration, reports it, and uses it for
                // reduced-acceleration moves such as extruder stall-endstop moves; it needs an
                // Extruder.ReducedAcceleration in the object model
                if (!reduced)
                {
                    for (int i = 0; i < extruderValues.Length; i++)
                    {
                        move.Extruders[i].Acceleration = MathF.Max(extruderValues[i], Move.MinimumAcceleration);
                    }
                }
                seen = true;
            }

            // TODO M201 T (not M201.1): the S-curve acceleration time, set at standstill with all movement locks held
            // and must be >= 0; move.accelerationTime starts at 0 and the report ends with it (RRF GCodes2.cpp case 201)

            return seen
                ? new Message()
                : new Message(MessageType.Success,
                              ReportPerDrive(move, reduced ? "Reduced accelerations (mm/sec^2): " : "Accelerations (mm/sec^2): ",
                                             axis => (reduced ? axis.ReducedAcceleration : axis.Acceleration).ToString("F1", CultureInfo.InvariantCulture),
                                             extruder => extruder.Acceleration.ToString("F1", CultureInfo.InvariantCulture)));
        }, cancellationToken);
    }

    /// <summary>
    /// M203: set or report the maximum speed of each drive and the slowest a move may run
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleMaxFeedratesAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // Values are in mm/min unless S1 says they are in mm/sec
        bool mmPerSec = code.GetInt('S', defaultValue: 0) == 1;
        float toMmPerMin = mmPerSec ? SecondsPerMinute : 1.0f;

        return UpdateMoveTuningAsync(move =>
        {
            bool seen = false;

            // The minimum first, because the maximum rates are held at or above it
            if (code.TryGetFloat('I', out float minimumSpeed))
            {
                move.MinSpeed = MathF.Max(minimumSpeed * toMmPerMin / SecondsPerMinute, AbsoluteMinFeedrateMmPerSec);
                seen = true;
            }

            float minimumMmPerMin = move.MinSpeed * SecondsPerMinute;
            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetFloat(axis.Letter, out float value, min: 0.0f))
                {
                    axis.Speed = MathF.Max(value * toMmPerMin, minimumMmPerMin);
                    seen = true;
                }
            }

            if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? extruderValues, pad: true, min: 0.0f))
            {
                for (int i = 0; i < extruderValues.Length; i++)
                {
                    move.Extruders[i].Speed = MathF.Max(extruderValues[i] * toMmPerMin, minimumMmPerMin);
                }
                seen = true;
            }

            if (seen)
            {
                return new Message();
            }

            float fromMmPerMin = mmPerSec ? 1.0f / SecondsPerMinute : 1.0f;
            return new Message(MessageType.Success,
                               ReportPerDrive(move, $"Max speeds ({(mmPerSec ? "mm/sec" : "mm/min")}): ",
                                              axis => (axis.Speed * fromMmPerMin).ToString("F1", CultureInfo.InvariantCulture),
                                              extruder => (extruder.Speed * fromMmPerMin).ToString("F1", CultureInfo.InvariantCulture))
                               + ", min. speed "
                               + (move.MinSpeed * SecondsPerMinute * fromMmPerMin).ToString("F2", CultureInfo.InvariantCulture));
        }, cancellationToken);
    }

    /// <summary>
    /// M204: set or report the acceleration limits that apply to a move as a whole
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleMoveAccelerationsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool seen = false;
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            MotionSystem motionSystem = model.GetOrCreateMotionSystem();

            // S sets both, for Marlin compatibility. P and T are the ones to use, and either may
            // override what S just set
            if (code.TryGetFloat('S', out float both))
            {
                motionSystem.PrintingAcceleration = motionSystem.TravelAcceleration = MathF.Max(both, Move.MinimumAcceleration);
                seen = true;
            }
            if (code.TryGetFloat('P', out float printing))
            {
                motionSystem.PrintingAcceleration = MathF.Max(printing, Move.MinimumAcceleration);
                seen = true;
            }
            if (code.TryGetFloat('T', out float travel))
            {
                motionSystem.TravelAcceleration = MathF.Max(travel, Move.MinimumAcceleration);
                seen = true;
            }

            if (!seen)
            {
                report = string.Format(CultureInfo.InvariantCulture,
                                       "Maximum printing acceleration {0:F1}, maximum travel acceleration {1:F1} mm/sec^2",
                                       motionSystem.PrintingAcceleration, motionSystem.TravelAcceleration);
            }
            else
            {
#pragma warning disable CS0618 // don't raise warning about setting obsolete field
                // TODO this field used to show the value for the current motion system on the input channel
                model.Move.PrintingAcceleration = motionSystem.PrintingAcceleration;
                model.Move.TravelAcceleration = motionSystem.TravelAcceleration;
#pragma warning restore
            }

        }

        if (!seen)
        {
            return new Message(MessageType.Success, report!);
        }

        return await planner.ReconfigureAsync(cancellationToken) ? new Message() : MotionConfigRejected;
    }

    /// <summary>
    /// M205 and M566: set or report the instantaneous speed change allowed at a junction
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The two codes differ in units and in which limit they write. M205 is in mm/sec and sets only
    /// the jerk used while printing; M566 is in mm/min and sets the machine limit, which also pulls
    /// the printing jerk down to it
    /// </remarks>
    private ValueTask<Message> HandleJerkAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool mmPerSec = code.MajorNumber == 205;
        bool setMax = code.MajorNumber == 566;
        float toMmPerMin = mmPerSec ? SecondsPerMinute : 1.0f;
        float minJerkMmPerMin = Move.MinimumJerk;

        return UpdateMoveTuningAsync(move =>
        {
            bool seenAxis = false, seenExtruder = false;
            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetFloat(axis.Letter, out float value, min: 0.0f))
                {
                    SetJerk(MathF.Max(value * toMmPerMin, minJerkMmPerMin), setMax,
                            () => axis.Jerk, jerk => axis.Jerk = jerk, jerk => axis.PrintingJerk = jerk);
                    seenAxis = true;
                }
            }

            if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? extruderValues, pad: true, min: 0.0f))
            {
                for (int i = 0; i < extruderValues.Length; i++)
                {
                    Extruder extruder = move.Extruders[i];
                    SetJerk(MathF.Max(extruderValues[i] * toMmPerMin, minJerkMmPerMin), setMax,
                            () => extruder.Jerk, jerk => extruder.Jerk = jerk, jerk => extruder.PrintingJerk = jerk);
                }
                seenExtruder = true;
            }

            if (setMax && code.TryGetUInt('P', out uint jerkPolicy, max: int.MaxValue))
            {
                move.JerkPolicy = (int)jerkPolicy;
                seenAxis = true;
            }

            // An extruder-only M566 reports nothing, matching RepRapFirmware: the report is per axis
            // and would say nothing about what was just set
            if (seenAxis || seenExtruder)
            {
                return new Message();
            }

            float fromMmPerMin = mmPerSec ? 1.0f / SecondsPerMinute : 1.0f;
            string report = ReportPerDrive(move, $"{(setMax ? "Maximum" : "Current")} jerk rates ({(mmPerSec ? "mm/sec" : "mm/min")}): ",
                                           axis => ((setMax ? axis.Jerk : axis.PrintingJerk) * fromMmPerMin).ToString("F1", CultureInfo.InvariantCulture),
                                           extruder => ((setMax ? extruder.Jerk : extruder.PrintingJerk) * fromMmPerMin).ToString("F1", CultureInfo.InvariantCulture));
            if (setMax)
            {
                report += $", jerk policy: {move.JerkPolicy}";
            }
            return new Message(MessageType.Success, report);
        }, cancellationToken);
    }

    /// <summary>
    /// Write settings that every move carries with it, then rebuild the planner's snapshot of them
    /// </summary>
    /// <param name="update">Writes the settings to <c>move</c> under the object model's write lock and
    /// returns the reply</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The reply <paramref name="update"/> returned</returns>
    /// <remarks>
    /// The snapshot is rebuilt whatever <paramref name="update"/> does once it has run, because a value
    /// refused part-way through a line leaves the ones read before it written, as in RepRapFirmware,
    /// and the next move has to be built from what the object model says. Rebuilding after a report
    /// changes nothing
    /// </remarks>
    private async ValueTask<Message> UpdateMoveTuningAsync(Func<Move, Message> update, CancellationToken cancellationToken)
    {
        bool updateRan = false;
        Message result;
        try
        {
            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                updateRan = true;
                result = update(model.Move);
            }
        }
        catch when (updateRan)
        {
            await planner.RefreshTuningAsync(CancellationToken.None);
            throw;
        }

        await planner.RefreshTuningAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// M208: set or report how far each axis may travel
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleAxisLimitsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // A lone value is the maximum unless S1 says it is the minimum. Two values are min:max
        bool setMin = code.GetInt('S', defaultValue: 0) == 1;
        bool seen = false;
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            foreach (Axis axis in move.Axes)
            {
                if (!code.TryGetFloatArray(axis.Letter, 2, out float[]? values))
                {
                    continue;
                }
                seen = true;

                float min = axis.Min, max = axis.Max;
                if (values.Length >= 2)
                {
                    min = values[0];
                    max = values[1];
                }
                else if (setMin)
                {
                    min = values[0];
                }
                else
                {
                    max = values[0];
                }

                if (max <= min)
                {
                    return new Message(MessageType.Error, $"{axis.Letter} axis maximum must be greater than minimum");
                }

                // A limit config-override.g sets is one M500 has to write back, as RRF's runningM501 marks it
                bool fromConfigOverride = code.Flags.HasFlag(CodeFlags.IsFromConfigOverride);
                bool minGiven = values.Length >= 2 || setMin;
                bool maxGiven = values.Length >= 2 || !setMin;
                axis.Min = min;
                axis.Max = max;
                axis.MinProbed |= fromConfigOverride && minGiven;
                axis.MaxProbed |= fromConfigOverride && maxGiven;
            }

            if (!seen)
            {
                StringBuilder builder = new("Axis limits (mm");
                char separator = ')';
                foreach (Axis axis in move.Axes)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"{separator} {axis.Letter}{axis.Min:F2}:{axis.Max:F2}");
                    separator = ',';
                }
                report = builder.ToString();
            }
        }

        // TODO the planner's geometry keeps its own copy of the limits and nothing here refreshes it, so moves stay
        // clamped to the old box until another code rebuilds the snapshot; RRF's LimitPosition reads the new limits
        // at once. MotionParameters.SetAxisLimits and GCodeHandler.RecordAxisLength assume M208 reconfigures the planner
        return seen ? new Message() : new Message(MessageType.Success, report!);
    }

    /// <summary>
    /// M350: set or report the microstepping of each drive
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleMicrosteppingAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate = [];
        return ApplyThenSendAsync(async () =>
        {
            bool interpolate = code.GetInt('I', defaultValue: 0) > 0;
            bool seen = false;

            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                Move move = model.Move;

                foreach (Axis axis in move.Axes)
                {
                    if (code.TryGetInt(axis.Letter, out int microstepping, min: 1))
                    {
                        uint previousMicrostepping = (uint)axis.Microstepping.Value;
                        axis.Microstepping.Value = microstepping;
                        axis.Microstepping.Interpolated = interpolate;

                        // Re-quote the steps per mm at the new microstepping so the axis stays calibrated
                        axis.StepsPerMm = ScaleForMicrostepping(axis.StepsPerMm, previousMicrostepping, microstepping);

                        // The position in microsteps no longer means what it did, and nothing has been
                        // measured since, so the axis is no longer known to be where it says it is
                        axis.Homed = false;

                        AddDrivers(toUpdate, axis.Drivers, axis.StepsPerMm, axis.Microstepping);
                        seen = true;
                    }
                }

                int eCount = move.Extruders.Count;
                // One value applies to every extruder, as RepRapFirmware reads it (GCodes2.cpp case 350,
                // eCount = numExtruders with padding)
                if (code.TryGetIntArray('E', eCount, out int[]? extruderValues, pad: true, min: 1))
                {
                    for (int i = 0; i < eCount; i++)
                    {
                        int microstepping = extruderValues[i];

                        Extruder extruder = move.Extruders[i];
                        uint previousMicrostepping = (uint)extruder.Microstepping.Value;
                        extruder.Microstepping.Value = microstepping;
                        extruder.Microstepping.Interpolated = interpolate;
                        extruder.StepsPerMm = ScaleForMicrostepping(extruder.StepsPerMm, previousMicrostepping, microstepping);
                        AddDriver(toUpdate, extruder.Driver, extruder.StepsPerMm, extruder.Microstepping);
                        seen = true;
                    }
                }

                return seen ? null : new Message(MessageType.Success,
                    ReportPerDrive(move, "Microstepping - ",
                                   axis => Describe(axis.Microstepping),
                                   extruder => Describe(extruder.Microstepping),
                                   axisSeparator: ":", extruderHeader: "E", firstExtruderSeparator: ":"));
            }
        }, token => UpdateRemoteDriversAsync(toUpdate, token), reconfigure: true, cancellationToken);
    }

    /// <summary>
    /// M400: wait for the moves already commanded to finish
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleWaitForMovesAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // The wait is the code, and the pipeline has already performed it: M400 is Barrier class,
        // so reaching this handler means the flush and the standstill both completed
        _ = code;
        _ = cancellationToken;
        return ValueTask.FromResult(new Message());
    }

    /// <summary>
    /// M584: map axes and extruders onto stepper drivers, creating axes that do not exist yet
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// This is what brings an axis into existence: <c>move.axes[]</c> starts empty, and an axis
    /// letter named here for the first time adds an entry for it. Nothing can be moved or configured
    /// until that has happened, which is why config.g runs M584 before the rest of the motion setup.
    /// A driver can only drive one axis or extruder, so a mapping that gives one to two drives is
    /// rejected whole and leaves the previous mapping in place. A letter given without drivers gives
    /// up the ones it had, which is the only way to free a driver for another drive to use
    /// </remarks>
    private ValueTask<Message> HandleDriveMappingAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate = [];
        List<Message> replies = [];
        return ApplyThenSendAsync(async () =>
        {
            // R says how a newly created axis wraps and S whether it counts as rotational. Both apply
            // only to axes this code creates, and both are read before anything is mapped
            AxisWrapType? wrapType = code.TryGetEnum('R', out AxisWrapType r) ? r : null;
            bool? rotational = code.TryGetInt('S', out int s, min: 0, max: 1) ? s == 1 : null;

            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                Move move = model.Move;

                // Read the whole mapping before writing any of it, because a driver claimed by two
                // drives makes the code an error and the mapping it would have replaced has to survive
                List<(char Letter, DriverId[] Drivers)> axisMapping = [];
                foreach (char letter in Axis.Letters)
                {
                    // A letter given without a driver means no drivers, which is how a drive gives up
                    // the ones it has: the axis stays in place but can no longer move
                    // (rrf-differences.md section 3.1)
                    if (code.TryGetDriverIdArray(letter, Motion.Native.MotionLimits.MaxDriversPerAxis,
                                                 out DriverId[]? drivers, allowZeroLength: true))
                    {
                        foreach (DriverId driver in drivers)
                        {
                            CheckIsValidDriver(driver);
                        }
                        axisMapping.Add((letter, drivers));
                    }
                }

                // A bare E does the same for the extruders, leaving the machine with none at all
                if (code.TryGetDriverIdArray('E', Motion.Native.MotionLimits.MaxExtruders,
                                             out DriverId[]? extruderDrivers, allowZeroLength: true))
                {
                    foreach (DriverId driver in extruderDrivers)
                    {
                        CheckIsValidDriver(driver);
                    }
                }
                bool seen = axisMapping.Count > 0 || extruderDrivers is not null;

                // RepRapFirmware ignores an axis past MaxAxes and drops an extruder to make room for a
                // new axis; refusing either leaves the machine as it was (rrf-differences.md section 3.1)
                int numAxes = move.Axes.Count + axisMapping.Count(mapping => !move.Axes.Any(axis => axis.Letter == mapping.Letter));
                if (numAxes > Motion.Native.MotionLimits.MaxAxes)
                {
                    return new Message(MessageType.Error, "Too many axes");
                }
                if (numAxes + (extruderDrivers?.Length ?? move.Extruders.Count) > Motion.Native.MotionLimits.MaxAxesPlusExtruders)
                {
                    return new Message(MessageType.Error, "Too many axes and extruders");
                }

                string? conflict = FindDriverConflict(move, axisMapping, extruderDrivers);
                if (conflict is not null)
                {
                    return new Message(MessageType.Error, conflict);
                }

                // A phase stepping drive goes back to step/direction on the drivers it has before it
                // is given new ones, else the old drivers stay phase stepping with nothing driving
                // them (RRF GCodes3.cpp DoDriveMapping). What a board says about it is reported, but
                // does not stop the mapping
                foreach ((char letter, _) in axisMapping)
                {
                    if (move.Axes.FirstOrDefault(axis => axis.Letter == letter) is { PhaseStep: true } axis)
                    {
                        replies.Add(await SetStepModeAsync(axis, axis.Drivers, StepMode.StepDir, cancellationToken));
                    }
                }
                if (extruderDrivers is not null)
                {
                    for (int i = 0; i < extruderDrivers.Length && i < move.Extruders.Count; i++)
                    {
                        if (move.Extruders[i] is { PhaseStep: true, Driver: DriverId driver } extruder)
                        {
                            replies.Add(await SetStepModeAsync(extruder, [driver], StepMode.StepDir, cancellationToken));
                        }
                    }
                }

                // A new axis makes every axis visible, unless P says otherwise below
                bool createdAxis = false;
                foreach ((char letter, _) in axisMapping)
                {
                    if (!move.Axes.Any(a => a.Letter == letter))
                    {
                        move.Axes.Add(CreateAxis(letter, wrapType, rotational));
                        createdAxis = true;
                    }
                }
                if (createdAxis)
                {
                    foreach (Axis axis in move.Axes)
                    {
                        axis.Visible = true;
                    }

                    // sensors.endstops is indexed by axis, with null for an axis M574 has not configured
                    while (model.Sensors.Endstops.Count < move.Axes.Count)
                    {
                        model.Sensors.Endstops.Add(null);
                    }
                    KinematicsConfigurator.WriteTo(planner.Geometry, move);
                }

                foreach ((char letter, DriverId[] drivers) in axisMapping)
                {
                    Axis axis = move.Axes.First(a => a.Letter == letter);
                    axis.Drivers.Clear();
                    foreach (DriverId driver in drivers)
                    {
                        axis.Drivers.Add(driver);
                    }
                    AddDrivers(toUpdate, axis.Drivers, axis.StepsPerMm, axis.Microstepping);
                }

                if (extruderDrivers is not null)
                {
                    // The E list is the whole set of extruders, so one that is no longer named goes away
                    while (move.Extruders.Count > extruderDrivers.Length)
                    {
                        move.Extruders.RemoveAt(move.Extruders.Count - 1);
                    }
                    while (move.Extruders.Count < extruderDrivers.Length)
                    {
                        move.Extruders.Add(new Extruder());
                    }

                    for (int i = 0; i < extruderDrivers.Length; i++)
                    {
                        Extruder extruder = move.Extruders[i];
                        extruder.Driver = extruderDrivers[i];
                        AddDriver(toUpdate, extruder.Driver, extruder.StepsPerMm, extruder.Microstepping);
                    }
                    // TODO warn about filament monitors left on a drive that is no longer an extruder
                    // (FilamentMonitor::CheckDriveAssignments) once filament monitors are supported
                }

                // A P out of range is refused without undoing the mapping, which RepRapFirmware has
                // applied by the time it reads P
                if (code.TryGetInt('P', out int visibleAxes))
                {
                    seen = true;
                    if (visibleAxes < MinVisibleAxes || visibleAxes > move.Axes.Count)
                    {
                        replies.Add(new Message(MessageType.Error, "Invalid number of visible axes"));
                    }
                    else
                    {
                        bool visibilityChanged = false;
                        for (int i = 0; i < move.Axes.Count; i++)
                        {
                            visibilityChanged |= move.Axes[i].Visible != i < visibleAxes;
                            move.Axes[i].Visible = i < visibleAxes;
                        }
                        if (visibilityChanged)
                        {
                            KinematicsConfigurator.WriteTo(planner.Geometry, move);
                        }
                    }
                }

                return seen ? null : new Message(MessageType.Success, ReportDriveMapping(move));
            }
        }, async token =>
        {
            replies.Add(await UpdateRemoteDriversAsync(toUpdate, token));
            return replies.ToMessage();
        }, reconfigure: true, cancellationToken);
    }

    /// <summary>Fewest axes M584 P may leave visible (RRF Configuration.h MinVisibleAxes)</summary>
    private const int MinVisibleAxes = 2;

    /// <summary>
    /// How an axis that M584 creates wraps, which is its R parameter
    /// </summary>
    private enum AxisWrapType
    {
        /// <summary>A linear axis, or a rotary one that does not wrap</summary>
        NoWrap = 0,

        /// <summary>A rotary axis whose position wraps at 360 degrees</summary>
        WrapAt360 = 1
    }

    /// <summary>
    /// M906, M913 and M917: set or report the motor currents
    /// </summary>
    /// <remarks>
    /// The three differ only in which current they address: M906 the current in mA, M913 that as a
    /// percentage of normal, and M917 the percentage held while the motor is standing still
    /// </remarks>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleMotorCurrentsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // One entry per drive the code names, because that is what one message carries: RepRapFirmware
        // sets the current a drive at a time (Move2.cpp Move::SetMotorCurrent, called once per axis or
        // extruder) and each call sends its own request for that drive's drivers
        List<List<RemoteDrivers.DriverValue<float>>> perDrive = [];
        int which = code.MajorNumber ?? 906;
        return ApplyThenSendAsync(async () =>
        {
            bool seen = false;
            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                Move move = model.Move;

                foreach (Axis axis in move.Axes)
                {
                    if (code.TryGetFloat(axis.Letter, out float value, min: 0.0f))
                    {
                        SetCurrent(axis, which, value);
                        perDrive.Add([.. axis.Drivers.Select(
                            driver => new RemoteDrivers.DriverValue<float>(driver, CurrentToSend(axis, which)))]);
                        seen = true;
                    }
                }

                if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? extruderValues, pad: true, min: 0.0f))
                {
                    for (int i = 0; i < extruderValues.Length; i++)
                    {
                        Extruder extruder = move.Extruders[i];
                        SetCurrent(extruder, which, extruderValues[i]);
                        if (extruder.Driver is not null)
                        {
                            perDrive.Add([new RemoteDrivers.DriverValue<float>(extruder.Driver, CurrentToSend(extruder, which))]);
                        }
                    }
                    seen = true;
                }

                if (which == 906)
                {
                    if (code.TryGetFloat('I', out float idleFactor, min: 0.0f, max: 100.0f))
                    {
                        // TODO send the idle current to drivers in the idle state
                        move.Idle.Factor = idleFactor / 100.0f;
                        seen = true;
                    }
                    // Zero would disable the motors the moment the machine stops, so the time-out is read
                    // the same way the current is (RRF GCodes2.cpp case 906, GetPositiveFValue)
                    if (code.HasParameter('T'))
                    {
                        move.Idle.Timeout = code.GetPositiveFloat('T');
                        seen = true;
                    }
                }

                if (seen)
                {
                    return null;
                }

                string prefix = which switch
                {
                    913 => "Motor current % of normal - ",
                    917 => "Motor standstill current % of normal - ",
                    _ => "Motor current (mA) - "
                };
                string report = ReportPerDrive(move, prefix,
                                               axis => CurrentOf(axis, which).ToString(CultureInfo.InvariantCulture),
                                               extruder => CurrentOf(extruder, which).ToString(CultureInfo.InvariantCulture),
                                               axisSeparator: ":", extruderHeader: "E", firstExtruderSeparator: ":");
                if (which == 906)
                {
                    report += string.Format(CultureInfo.InvariantCulture, ", idle factor {0}%, timeout {1:F1} sec",
                                            (int)(move.Idle.Factor * 100.0f), move.Idle.Timeout);
                }
                return new Message(MessageType.Success, report);
            }
        }, async token =>
        {
            // The standstill percentage is its own setting on the driver; the other two both end up as
            // the current the driver should run at
            List<Message> replies = [];
            foreach (List<RemoteDrivers.DriverValue<float>> drive in perDrive.Where(drive => drive.Count > 0))
            {
                replies.Add((which == 917
                    ? await RemoteDrivers.SetStandstillCurrentFactorAsync(linkInterface, drive, token)
                    : await RemoteDrivers.SetMotorCurrentsAsync(linkInterface, drive, token)).ToMessage());
            }
            return replies.ToMessage();
        }, reconfigure: false, cancellationToken);
    }

    /// <summary>
    /// M17, M18 and M84: energise or de-energise the motors, and set the idle timeout
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Naming no drive applies the code to every drive, which is what makes a bare M18 turn the whole
    /// machine off. A de-energised axis is no longer known to be where it says it is, so it stops
    /// counting as homed
    /// </remarks>
    private async ValueTask<Message> HandleDriverStateAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool enable = code.MajorNumber == 17;
        List<RemoteDrivers.DriverValue<(ushort, ushort)>> toUpdate = [];

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            // An S parameter is a drive named as much as an axis letter is: it makes the code
            // something other than a request to disable everything
            bool named = false;
            if (code.HasParameter('S'))
            {
                move.Idle.Timeout = code.GetPositiveFloat('S');
                named = true;
            }

            // The idle percentage belongs to the idle state and to nothing else: RepRapFirmware carries
            // it only in SetRemoteDriversIdle, while EnableRemoteDrivers and DisableRemoteDrivers send a
            // bare DriverStateControl (CanInterface.cpp:988-1017). M17 and M18 are those two
            ushort mode = enable ? DriverStateControl.DriverActive : DriverStateControl.DriverDisabled;

            foreach (Axis axis in move.Axes)
            {
                if (code.HasParameter(axis.Letter))
                {
                    named = true;
                    ApplyDriverState(toUpdate, axis.Drivers, mode);
                    if (!enable)
                    {
                        axis.Homed = false;
                    }
                }
            }

            // The extruders are named by number, as many as the machine has, with no default: a bare
            // E is a parse error rather than "every extruder" (RRF GCodes2.cpp case 17, eCount =
            // numExtruders and GetUnsignedArray without padding)
            if (code.TryGetIntArray('E', move.Extruders.Count, out int[]? extruders,
                                    min: 0, max: move.Extruders.Count - 1,
                                    errorString: extruder => $"Invalid extruder number specified: {extruder}"))
            {
                named = true;
                foreach (int extruder in extruders)
                {
                    AddDriverState(toUpdate, move.Extruders[extruder].Driver, mode);
                }
            }

            if (!named)
            {
                // No drive named, so this is about all of them
                foreach (Axis axis in move.Axes)
                {
                    ApplyDriverState(toUpdate, axis.Drivers, mode);
                    if (!enable)
                    {
                        axis.Homed = false;
                    }
                }
                foreach (Extruder extruder in move.Extruders)
                {
                    AddDriverState(toUpdate, extruder.Driver, mode);
                }
            }
        }

        if (toUpdate.Count == 0)
        {
            return new Message();
        }

        return (await RemoteDrivers.SetDriverStatesAsync(linkInterface, toUpdate, cancellationToken)).ToMessage();
    }

    /// <summary>
    /// M85: set the idle timeout
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleIdleTimeoutAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (!code.TryGetFloat('S', out float timeout))
            {
                return new Message(MessageType.Success,
                                   string.Format(CultureInfo.InvariantCulture, "Idle timeout {0:F1} sec", model.Move.Idle.Timeout));
            }
            model.Move.Idle.Timeout = MathF.Max(timeout, 0.0f);
        }
        return new Message();
    }

    /// <summary>
    /// M569 and its sub-codes: configure stepper drivers
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Every parameter of these codes belongs to the driver rather than to this side, so the code is
    /// repackaged into the CAN message its table describes and answered by the board that owns the
    /// driver; what the board took is recorded under <c>boards[].drivers[].config</c>. P is a list, but
    /// as RepRapFirmware's GCodes::ConfigureDriver does, only the first driver is configured, except by
    /// M569.4, which goes through the list until a driver does not take it
    /// </remarks>
    private async ValueTask<Message> HandleDriverConfigAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // Every sub-code refuses a missing P before anything else. RepRapFirmware reads as many drivers
        // as there are visible axes; there are no default axes here, so as many as there can be
        // (rrf-differences.md section 5.1)
        code.MustSee('P');
        code.TryGetDriverIdArray('P', Motion.Native.MotionLimits.MaxAxes, out DriverId[]? drivers);

        if (code.MinorNumber == ClosedLoopDataSubCommand)
        {
            CheckDriverIsAddressable(drivers![0]);
            return await closedLoopDataCollector.StartAsync(drivers[0], code, linkInterface, cancellationToken);
        }

        List<Message> replies = [];
        foreach (DriverId driver in drivers!)
        {
            Message reply = await ConfigureDriverAsync(driver, code, cancellationToken);
            replies.Add(reply);
            if (code.MinorNumber != TorqueModeSubCommand || reply.Type != MessageType.Success)
            {
                break;
            }
        }
        return replies.ToMessage();
    }

    /// <summary>M569.4 puts drivers into torque mode, and is the one sub-code that configures every driver of its list</summary>
    private const int TorqueModeSubCommand = 4;

    /// <summary>M569.6 tunes a closed loop driver, which the board answers "not finished" to until it has a verdict</summary>
    private const int TuningSubCommand = 6;

    /// <summary>How long M569.6 waits before asking the board again whether its tuning has finished (RRF ConfigureRemoteDriver case 6)</summary>
    private static readonly TimeSpan TuningPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Configure one driver with a form of M569, and record what its board took
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said</returns>
    /// <remarks>RRF CanInterface::ConfigureRemoteDriver</remarks>
    private async ValueTask<Message> ConfigureDriverAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        CheckDriverIsAddressable(driver);

        Message reply;
        switch (code.MinorNumber)
        {
            case <= 0:
                // A mode that is not one is refused before the board is asked
                code.TryGetEnum('D', out DriverMode? _);
                reply = await linkInterface.SendDriverCodeRequestAsync<CanMessageM569>(driver, 'P', code, cancellationToken);
                if (reply.Succeeded())
                {
                    await RecordDriverConfigAsync(driver, code, cancellationToken);
                }
                return reply;

            case 1:
                code.TryGetEnum('T', out EncoderType? _);
                reply = await linkInterface.SendDriverCodeRequestAsync<CanMessageM569Point1>(driver, 'P', code, cancellationToken);
                if (reply.Succeeded())
                {
                    await RecordClosedLoopConfigAsync(driver, code, cancellationToken);
                }
                return reply;

            case 2:
                // A register value with no register number to write it to would degenerate into a report
                if (code.HasParameter('V'))
                {
                    code.MustSee('R');
                }
                reply = await linkInterface.SendDriverCodeRequestAsync<CanMessageM569Point2>(driver, 'P', code, cancellationToken);
                if (reply.Succeeded())
                {
                    await RecordWaveformCorrectionAsync(driver, code, cancellationToken);
                }
                return reply;

            case TorqueModeSubCommand:
                // Only a board that has said it does closed loop is asked; torque is a state of the
                // driver, like its enable, so nothing is recorded
                using (await model.AccessReadOnlyAsync(cancellationToken))
                {
                    if (model.FindBoard((byte)driver.Board)?.ClosedLoop is null)
                    {
                        // There are no ODrives on a second CAN bus to fall back to (rrf-differences.md section 1)
                        return new Message(MessageType.Error, "not supported by this driver");
                    }
                }
                return await linkInterface.SendDriverCodeRequestAsync<CanMessageM569Point4>(driver, 'P', code, cancellationToken);

            case TuningSubCommand:
                return await TuneDriverAsync(driver, code, cancellationToken);

            case 7:
                // The driver's board switches the brake, so a port that names a board has to name that one
                if (code.TryGetString('C', out string? port) && port.Length > 0 && char.IsAsciiDigit(port[0])
                    && IoPorts.RemoveBoardAddress(port, out _) != driver.Board)
                {
                    return new Message(MessageType.Error, "Brake port must be on same board as driver");
                }
                reply = await linkInterface.SendDriverCodeRequestAsync<CanMessageM569Point7>(driver, 'P', code, cancellationToken);
                if (reply.Succeeded())
                {
                    await RecordBrakeAsync(driver, code, cancellationToken);
                }
                return reply;

            default:
                // M569.3 and M569.8 read ODrives on a second CAN bus, which DSF does not have (rrf-differences.md
                // section 1), and M569.9 is the STM32 port's
                return new Message(MessageType.Error, "Command is not supported");
        }
    }

    /// <summary>
    /// M569.6: start a tuning manoeuvre and wait for the board's verdict
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The verdict</returns>
    /// <remarks>
    /// A board that has started the manoeuvre answers "not finished", and is asked again for its status
    /// with the driver alone, so that the manoeuvre is not started a second time
    /// (RRF ConfigureRemoteDriver case 6, M569Point6Params_StatusOnly)
    /// </remarks>
    private async ValueTask<Message> TuneDriverAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        CanResponse response = await linkInterface.SendDriverCodeAsync<CanMessageM569Point6>(driver, 'P', code, cancellationToken: cancellationToken);
        while (response.ResultCode == CodeResult.NotFinished)
        {
            await Task.Delay(TuningPollInterval, cancellationToken);
            response = await linkInterface.SendDriverCodeAsync<CanMessageM569Point6StatusOnly>(driver, 'P', code, cancellationToken: cancellationToken);
        }
        return response.ToMessage();
    }

    /// <summary>
    /// Record what M569 just set on a driver
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// Only the parameters the code actually carried are written, so a code that sets one thing does
    /// not reset the rest to their defaults
    /// </remarks>
    private async ValueTask RecordDriverConfigAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            DriverConfig config = GetOrCreateDriver(driver).Config;

            if (code.TryGetInt('S', out int direction))
            {
                config.Direction = direction != 0;
            }
            if (code.TryGetInt('R', out int enablePolarity))
            {
                config.EnablePolarity = enablePolarity;
            }
            if (code.TryGetEnum('D', out DriverMode mode))
            {
                config.Mode = mode;
            }
            // C is the whole chopper control register, and F, B and Y change their fields of it, as the
            // board applies them (Duet3Expansion TmcDriverState::SetRegister), so the model holds the
            // register as the board has it
            if (code.TryGetUInt('C', out uint chopperControl))
            {
                config.ChopperControl = chopperControl;
                config.OffTime = (int)ChopperField(chopperControl, ChopperOffTimeShift, ChopperOffTimeMask);
                config.BlankingTime = (int)ChopperField(chopperControl, ChopperBlankingTimeShift, ChopperBlankingTimeMask);
                config.Hysteresis.Start = (int)ChopperField(chopperControl, ChopperHysteresisStartShift, ChopperHysteresisStartMask);
                config.Hysteresis.End = (int)ChopperField(chopperControl, ChopperHysteresisEndShift, ChopperHysteresisEndMask);
            }
            if (code.TryGetInt('F', out int offTime))
            {
                config.OffTime = offTime;
                SetChopperField(config, ChopperOffTimeShift, ChopperOffTimeMask, offTime);
            }
            if (code.TryGetInt('B', out int blankingTime))
            {
                config.BlankingTime = blankingTime;
                SetChopperField(config, ChopperBlankingTimeShift, ChopperBlankingTimeMask, blankingTime);
            }
            if (code.TryGetInt('V', out int stealthChopThreshold))
            {
                config.StealthChopThreshold = stealthChopThreshold;
            }
            if (code.TryGetInt('H', out int coolStepThreshold))
            {
                config.CoolStepThreshold = coolStepThreshold;
            }
            if (code.TryGetInt('U', out int currentScaler))
            {
                config.CurrentScaler = currentScaler;
            }
            if (code.TryGetIntArray('Y', DriverHysteresis.ValueCount, out int[]? hysteresis, min: 0))
            {
                config.Hysteresis.Start = hysteresis[0];
                SetChopperField(config, ChopperHysteresisStartShift, ChopperHysteresisStartMask, hysteresis[0]);
                if (hysteresis.Length > 1)
                {
                    config.Hysteresis.End = hysteresis[1];
                    SetChopperField(config, ChopperHysteresisEndShift, ChopperHysteresisEndMask, hysteresis[1]);
                }
                if (hysteresis.Length > 2)
                {
                    config.Hysteresis.Decrement = hysteresis[2];
                }
            }
            // A single value sets all four timings, which is how most configurations are written
            if (code.TryGetFloatArray('T', DriverStepTimings, out float[]? timings, pad: true))
            {
                config.StepTiming.Clear();
                for (int i = 0; i < DriverStepTimings; i++)
                {
                    config.StepTiming.Add(i < timings.Length ? timings[i] : 0.0f);
                }
            }
        }
    }

    // Fields of the TMC chopper control register (CHOPCONF) that M569 F, B and Y set
    private const int ChopperOffTimeShift = 0, ChopperHysteresisStartShift = 4, ChopperHysteresisEndShift = 7, ChopperBlankingTimeShift = 15;
    private const uint ChopperOffTimeMask = 0xF, ChopperHysteresisStartMask = 0x7, ChopperHysteresisEndMask = 0xF, ChopperBlankingTimeMask = 0x3;

    /// <summary>Read a field of a chopper control register</summary>
    private static uint ChopperField(uint register, int shift, uint mask) => (register >> shift) & mask;

    /// <summary>Change a field of the recorded chopper control register, if one has been recorded</summary>
    private static void SetChopperField(DriverConfig config, int shift, uint mask, int value)
    {
        if (config.ChopperControl is uint register)
        {
            config.ChopperControl = (register & ~(mask << shift)) | (((uint)value & mask) << shift);
        }
    }

    /// <summary>
    /// Record what M569.1 just set on a closed loop driver
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// Duet3Expansion ClosedLoop::ProcessM569Point1: T replaces the encoder, which is built from this
    /// code's C, S and Y alone, and a negative B restores the automatic deadband. H is not part of
    /// the message, so it is not recorded
    /// </remarks>
    private async ValueTask RecordClosedLoopConfigAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            DriverClosedLoopConfig config = GetOrCreateDriver(driver).Config.ClosedLoop;

            if (code.TryGetEnum('T', out EncoderType encoderType))
            {
                config.EncoderType = encoderType;
                config.CountsPerRev = code.TryGetFloat('C', out float countsPerRev) ? countsPerRev : null;
                config.StepsPerRev = code.TryGetInt('S', out int stepsPerRev) ? stepsPerRev : null;
                config.MagneticEncoderType = code.TryGetString('Y', out string? magneticEncoder) ? magneticEncoder : null;
            }
            if (code.TryGetFloat('R', out float kp))
            {
                config.Kp = kp;
            }
            if (code.TryGetFloat('I', out float ki))
            {
                config.Ki = ki;
            }
            if (code.TryGetFloat('D', out float kd))
            {
                config.Kd = kd;
            }
            if (code.TryGetFloat('V', out float velocityFeedForward))
            {
                config.VelocityFeedForward = velocityFeedForward;
            }
            if (code.TryGetFloat('A', out float accelerationFeedForward))
            {
                config.AccelerationFeedForward = accelerationFeedForward;
            }
            if (code.TryGetFloat('Q', out float torqueConstant))
            {
                config.TorqueConstant = torqueConstant;
            }
            if (code.TryGetFloatArray('E', 2, out float[]? thresholds))
            {
                config.WarningThreshold = thresholds[0];
                if (thresholds.Length > 1)
                {
                    config.ErrorThreshold = thresholds[1];
                }
            }
            if (code.TryGetFloat('B', out float deadband))
            {
                config.Deadband = deadband < 0.0f ? null : deadband;
            }
        }
    }

    /// <summary>
    /// Record a waveform correction M569.2 just set on a driver
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// One correction per harmonic, kept in harmonic order. A later code for the same harmonic changes
    /// only what it carries, and J0 removes it (Duet3Expansion SmartDrivers::ConfigureLutCorrection)
    /// </remarks>
    private async ValueTask RecordWaveformCorrectionAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        if (!code.TryGetInt('S', out int harmonic))
        {
            return;
        }

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            StaticModelCollection<DriverWaveformCorrection> corrections = GetOrCreateDriver(driver).Config.WaveformCorrection;
            int index = corrections.ToList().FindIndex(correction => correction.Harmonic == harmonic);
            bool seenMagnitude = code.TryGetFloat('J', out float magnitude);
            if (seenMagnitude && magnitude == 0.0f)
            {
                if (index >= 0)
                {
                    corrections.RemoveAt(index);
                }
                return;
            }

            DriverWaveformCorrection correction;
            if (index >= 0)
            {
                correction = corrections[index];
            }
            else
            {
                correction = new DriverWaveformCorrection { Harmonic = harmonic };
                int position = corrections.TakeWhile(existing => existing.Harmonic < harmonic).Count();
                corrections.Insert(position, correction);
            }
            if (seenMagnitude)
            {
                correction.Magnitude = magnitude;
            }
            if (code.TryGetFloat('O', out float phase))
            {
                correction.Phase = phase;
            }
        }
    }

    /// <summary>
    /// Record what M569.7 just set on a driver's brake
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// Duet3Expansion Move::ProcessM569Point7: C"nil" releases the port, and a port given without S
    /// puts the delay back to the board's default. The voltage limit is kept whatever happens to the port
    /// </remarks>
    private async ValueTask RecordBrakeAsync(DriverId driver, Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            DriverBrake brake = GetOrCreateDriver(driver).Config.Brake;
            // The message carries S in 16 bits, clamped as RepRapFirmware's CanMessageGenericConstructor does
            bool seenDelay = code.TryGetInt('S', out int delay);
            delay = Math.Min(delay, ushort.MaxValue);
            if (code.TryGetString('C', out string? port))
            {
                brake.Port = IoPorts.IsNoPort(port) ? null : port;
                brake.Delay = seenDelay ? delay : null;
            }
            else if (seenDelay)
            {
                brake.Delay = delay;
            }
            if (code.TryGetFloat('V', out float voltage))
            {
                brake.Voltage = voltage;
            }
        }
    }

    /// <summary>
    /// Find a driver in the object model, adding the board and the driver if they are not there yet
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <returns>The driver's object model entry</returns>
    /// <remarks>
    /// config.g configures drivers before the boards carrying them have necessarily announced
    /// themselves, so the entry has to be created on demand rather than waited for
    /// </remarks>
    private Driver GetOrCreateDriver(DriverId driver)
    {
        Board board = model.GetOrCreateBoard((byte)driver.Board);
        board.Drivers ??= [];
        while (board.Drivers.Count <= driver.Port)
        {
            board.Drivers.Add(new Driver());
        }
        return board.Drivers[driver.Port];
    }

    /// <summary>
    /// M915: configure stall detection
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The drivers may be named directly with P or by the axes they belong to, and either way they
    /// have to be grouped by the board that carries them before the message can go out. Every board
    /// is told whether or not an earlier one refused, as RepRapFirmware's SetRemoteDriverValues does for
    /// M350 and M906; its M915 loop alone stops at the first refusal (rrf-differences.md, Error handling).
    /// What each board said is collected and reported together
    /// </remarks>
    private async ValueTask<Message> HandleStallDetectionAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<DriverId> drivers = [];

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (TryGetDriverList(code, 'P', MaxStallDetectionDrivers, out DriverId[]? listed))
            {
                drivers.AddRange(listed);
            }

            foreach (Axis axis in model.Move.Axes)
            {
                if (code.HasParameter(axis.Letter))
                {
                    drivers.AddRange(axis.Drivers);
                }
            }

            // Extruders are named by number rather than by letter, and the list has no default: a
            // bare E is a parse error rather than "every extruder" (RRF Move2.cpp
            // Move::ConfigureStallDetection, GetUnsignedArray(..., false))
            if (code.HasParameter('E'))
            {
                int eCount = model.Move.Extruders.Count;
                foreach (int extruder in code.GetIntArray('E', eCount, min: 0, max: eCount - 1, errorString: extruder => $"Invalid extruder number specified: {extruder}"))
                {
                    if (model.Move.Extruders[extruder].Driver is DriverId eDriver)
                    {
                        drivers.Add(eDriver);
                    }
                }
            }
        }

        // Every value is read and limited before anything is sent, so that one that is refused changes
        // nothing (Move::ConfigureStallDetection, TryGetLimitedIValue and TryGetLimitedUIValue). S is
        // limited to what a TMC2209 takes, since a CAN bus may mix driver types
        bool seen = code.TryGetInt('S', out int _, min: -128, max: 127);
        seen |= code.TryGetBool('F', out bool _);
        seen |= code.TryGetUInt('H', out uint _);
        seen |= code.TryGetUInt('T', out uint _, max: ushort.MaxValue);
        seen |= code.TryGetEnum('R', out StallAction? action);

        // Naming no driver configures and reports nothing, which is not an error: RepRapFirmware's
        // list of remote drivers is empty and its local drivers are not ported (rrf-differences.md section 1)
        if (drivers.Count == 0)
        {
            return new Message();
        }

        // 'd' is lowercase in the table so that it is never taken from the code: it is the bitmap of
        // the board's own driver numbers, which only this side can work out. Every board is told
        // whether or not an earlier one refused, as SetRemoteDriverValues does for M350 and M906;
        // RepRapFirmware's M915 loop alone stops at the first refusal (rrf-differences.md, Error handling)
        RemoteDrivers.DriverReplies replies = await RemoteDrivers.SendPerBoardAsync(drivers, (board, bitmap) =>
        {
            CanMessageM915 message = default;
            message.FromCode(code);
            message.d = bitmap;
            return linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
        });

        if (seen)
        {
            await RecordStallDetectionAsync(drivers.Where(replies.Accepted), code, action, cancellationToken);
        }
        return replies.ToMessage();
    }

    /// <summary>
    /// Most drivers M915 P may list, which is RepRapFirmware's NumDirectDrivers on the MB6HC: it reads
    /// P into an array of that length (Move::ConfigureStallDetection)
    /// </summary>
    private const int MaxStallDetectionDrivers = 6;

    /// <summary>
    /// Record what M915 just set on the drivers whose boards took it
    /// </summary>
    /// <param name="drivers">Drivers whose boards took the code</param>
    /// <param name="code">The code</param>
    /// <param name="action">The code's R parameter, or null if it has none</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// A board does not check M915's driver numbers against what it has (Duet3Expansion ProcessM915),
    /// so a driver past the end of a board whose driver count is known is not recorded, as it is not
    /// there to configure
    /// </remarks>
    private async ValueTask RecordStallDetectionAsync(IEnumerable<DriverId> drivers, Commands.Code code, StallAction? action,
                                                      CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            foreach (DriverId driver in drivers)
            {
                if (model.FindBoard((byte)driver.Board) is { MaxMotors: > 0 } board && driver.Port >= board.MaxMotors)
                {
                    continue;
                }
                DriverStallDetection stall = GetOrCreateDriver(driver).Config.StallDetection;

                if (code.TryGetInt('S', out int threshold))
                {
                    stall.Threshold = threshold;
                }
                if (code.TryGetBool('F', out bool filter))
                {
                    stall.Filter = filter;
                }
                // The message carries H in 16 bits, clamped as RepRapFirmware's CanMessageGenericConstructor does
                if (code.TryGetUInt('H', out uint minimumSpeed))
                {
                    stall.MinimumSpeed = (int)Math.Min(minimumSpeed, ushort.MaxValue);
                }
                if (code.TryGetInt('T', out int coolStep))
                {
                    stall.CoolStep = coolStep;
                }
                if (action is not null)
                {
                    stall.RaiseEvent = action != StallAction.None;
                }
            }
        }
    }

    /// <summary>M569.5 collects closed loop data from a driver and writes it to a file</summary>
    private const int ClosedLoopDataSubCommand = 5;

    /// <summary>
    /// Valid subcommand numbers for M970
    /// </summary>
    private enum PhaseStepSubCommands : int
    {
        /// <summary>M970.1 sets the velocity feedforward gain</summary>
        Kv = 1,

        /// <summary>M970.2 sets the acceleration feedforward gain</summary>
        Ka = 2,

        /// <summary>M970.3 configures the phase correction of one driver</summary>
        PhaseCorrection = 3,
    };

    private enum PhaseStepFeedForwardConfig : int
    {
        Kv,
        Ka
    };

    /// <summary>
    /// How a drive's steps are produced
    /// </summary>
    private enum StepMode
    {
        /// <summary>A step pulse and a direction level, which is how a stepper is normally driven</summary>
        StepDir = 0,

        /// <summary>The coil currents are driven directly to the phase the position calls for</summary>
        Phase = 1
    }

    /// <summary>Writes what a form of M970 asks into the message the board reads it from</summary>
    private delegate void WritePhaseSteppingValue<T>(ref CanMessageM970 message, T value);

    /// <summary>
    /// M970, M970.1, M970.2 and M970.3: configure phase stepping
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// <para>
    /// GCodes::ConfigureStepMode (GCodes3.cpp). A bare M970 sets the step mode of the drives its axis
    /// letters and E name, .1 and .2 set the velocity and acceleration feedforward gains of the same
    /// drives, and .3 configures the correction of one driver that P names rather than of an axis.
    /// </para>
    /// <para>
    /// Every driver is on an expansion board here, so all four forms are the board's to apply and this
    /// side is the mapping and the record: what the code asked for goes to each driver of the drive
    /// and into <c>move.axes[]</c> or <c>move.extruders[]</c>, which is where a bare form reports from.
    /// </para>
    /// <para>
    /// The step mode and the gains are separate arms here as they are in the firmware, because they
    /// differ in everything but the drives they address: what the code carries, when it is recorded,
    /// and what a board that refuses it is answered with
    /// </para>
    /// </remarks>
    private async ValueTask<Message> HandlePhaseSteppingAsync(Commands.Code code, CancellationToken cancellationToken)
        => (PhaseStepSubCommands)code.MinorNumber switch
        {
            PhaseStepSubCommands.PhaseCorrection => await ConfigurePhaseCorrectionAsync(code, cancellationToken),
            PhaseStepSubCommands.Kv or PhaseStepSubCommands.Ka => await ConfigureFeedforwardGainAsync(code, cancellationToken),
            _ => await ConfigureStepModeAsync(code, cancellationToken)
        };

    /// <summary>
    /// A bare M970: put every driver of the drives the code names into a step mode
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The mode is the board's to take and this side's to record once it has: <c>Move::SetStepMode</c>
    /// sets <c>remotePhaseStepDrives</c> after its sends rather than before them (Move.cpp:2395), so a
    /// drive whose board refused reads as it was
    /// </remarks>
    private async ValueTask<Message> ConfigureStepModeAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<Message> replies = [];
        bool seen = false;

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Move move = model.Move;

            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetEnum(axis.Letter, out StepMode mode))
                {
                    seen = true;

                    Message reply = await SetStepModeAsync(axis, axis.Drivers, mode, cancellationToken);
                    replies.Add(reply);
                    if (!reply.Succeeded())
                    {
                        return replies.ToMessage();
                    }
                }
            }

            if (code.TryGetEnumArray('E', move.Extruders.Count, out StepMode[]? modes, pad: true))
            {
                seen = true;

                for (int i = 0; i < move.Extruders.Count && i < modes.Length; i++)
                {
                    Extruder extruder = move.Extruders[i];
                    StepMode mode = modes[i];
                    if (extruder.Driver is null)
                    {
                        throw new GCodeException("Extruder doesn't have a driver mapped");
                    }
                    Message reply = await SetStepModeAsync(extruder, [extruder.Driver], mode, cancellationToken);
                    replies.Add(reply);

                    if (!reply.Succeeded())
                    {
                        return replies.ToMessage();
                    }
                }
            }

            if (!seen)
            {
                return new Message(MessageType.Success, ReportStepModes(model.Move));
            }
        }

        return replies.ToMessage();
    }

    /// <summary>
    /// M970.1 and M970.2: set the velocity or acceleration feedforward gain of the drives the code names
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// A gain is recorded as it is read, because RepRapFirmware stores it before forwarding it
    /// (Move.cpp Move::ConfigurePhaseStepping) and reports it whether or not the forward lands
    /// </remarks>
    private async ValueTask<Message> ConfigureFeedforwardGainAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        List<Message> replies = [];
        bool seen = false;

        PhaseStepFeedForwardConfig config = (PhaseStepSubCommands)code.MinorNumber switch
        {
            PhaseStepSubCommands.Kv => PhaseStepFeedForwardConfig.Kv,
            PhaseStepSubCommands.Ka => PhaseStepFeedForwardConfig.Ka,
            _ => throw new ArgumentException("Invalid subcommand")
        };

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetFloat(axis.Letter, out float value, min: 0.0f))
                {
                    seen = true;

                    Message reply = await SetRemotePhaseStepParamAsync(axis, axis.Drivers, value, config, cancellationToken);
                    replies.Add(reply);
                    if (!reply.Succeeded())
                    {
                        return replies.ToMessage();
                    }
                }
            }

            if (code.TryGetFloatArray('E', move.Extruders.Count, out float[]? values, pad: true, min: 0.0f))
            {
                seen = true;

                for (int i = 0; i < move.Extruders.Count && i < values.Length; i++)
                {
                    Extruder extruder = move.Extruders[i];
                    float value = values[i];
                    if (extruder.Driver is null)
                    {
                        throw new GCodeException("Extruder doesn't have a driver mapped");
                    }
                    Message reply = await SetRemotePhaseStepParamAsync(extruder, [extruder.Driver], value, config, cancellationToken);
                    replies.Add(reply);

                    if (!reply.Succeeded())
                    {
                        return replies.ToMessage();
                    }
                }
            }

            if (!seen)
            {
                return new Message(MessageType.Success, ReportGains(model.Move, config));
            }
        }

        return replies.ToMessage();
    }

    private async ValueTask<Message> SetStepModeAsync(IPhaseSteppingDrive drive, IReadOnlyList<DriverId> drivers, StepMode mode, CancellationToken cancellationToken)
    {
        List<Message> replies = [];
        foreach (DriverId driver in drivers)
        {
            Message reply = await SendDriverPhaseSteppingAsync(
                driver,
                mode,
                (ref message, mode) => message.S = (byte)mode,
                cancellationToken
            );

            // Add reply to previous
            replies.Add(reply);

            if (!reply.Succeeded())
            {
                break;
            }
        }

        {
            Message reply = replies.ToMessage();
            if (reply.Succeeded())
                drive.PhaseStep = mode == StepMode.Phase;

            return reply;
        }
    }

    /// <summary>
    /// Set phase step parameters for drive
    /// </summary>
    /// <param name="drive"></param>
    /// <param name="drivers"></param>
    /// <param name="value"></param>
    /// <param name="config"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentException"></exception>
    private async ValueTask<Message> SetRemotePhaseStepParamAsync(IPhaseSteppingDrive drive, IReadOnlyList<DriverId> drivers,
                                                                  float value,
                                                                  PhaseStepFeedForwardConfig config,
                                                                  CancellationToken cancellationToken)
    {
        List<Message> replies = [];


        WritePhaseSteppingValue<float>? write;
        Action<IPhaseSteppingDrive, float>? record;

        switch (config)
        {
            case PhaseStepFeedForwardConfig.Kv:
                {
                    write = (ref message, gain) => message.V = gain;
                    record = (drive, gain) => drive.PhaseStepKv = gain;
                    break;
                }
            case PhaseStepFeedForwardConfig.Ka:
                {
                    write = (ref Message, gain) => Message.A = gain;
                    record = (drive, gain) => drive.PhaseStepKa = gain;
                    break;
                }
            default:
                throw new ArgumentException();
        }

        foreach (DriverId driver in drivers)
        {
            Message reply = await SendDriverPhaseSteppingAsync(driver, value, write, cancellationToken);

            // Add reply to previous
            replies.Add(reply);

            if (!reply.Succeeded())
            {
                break;
            }

        }
        {
            Message reply = replies.ToMessage();
            if (reply.Succeeded())
            {
                record(drive, value);
            }
            return replies.ToMessage();
        }
    }

    /// <summary>
    /// Ask one board for one phase stepping setting on one of its drivers
    /// </summary>
    /// <typeparam name="T">What this form of the code carries</typeparam>
    /// <param name="driver">The driver</param>
    /// <param name="value">The value</param>
    /// <param name="write">Writes the value into the message the board reads it from</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said about it</returns>
    /// <remarks>
    /// CanInterface::SetRemoteDriverStepMode and SetRemotePhaseStepParam (CanInterface.cpp), which are
    /// one message with a different parameter rather than two.
    /// <para>
    /// The reply comes back whole rather than as a message, because what the board said and what the
    /// caller should say about it are different questions: M970 replaces a wordless refusal with the
    /// drive and the mode, and M584's step-mode reset carries only what the board actually said
    /// </para>
    /// </remarks>
    private async ValueTask<Message> SendDriverPhaseSteppingAsync<T>(DriverId driver, T value,
                                                                   WritePhaseSteppingValue<T> write,
                                                                   CancellationToken cancellationToken)
    {
        CanAddresses.CheckAddressHasHardware(driver.Board, $"Driver {driver}");

        CanMessageM970 message = default;
        message.P = (byte)driver.Port;
        write(ref message, value);

        return await linkInterface.SendCanRequestAsync((byte)driver.Board, in message, cancellationToken: cancellationToken);
    }

    /// <summary>What a bare M970 reports: the step mode of every drive</summary>
    /// <param name="move">The move subsystem</param>
    /// <returns>The report</returns>
    /// <remarks>The caller must hold the object model lock</remarks>
    private static string ReportStepModes(Move move)
        => ReportPerDrive(move, "Axis step mode - ",
                          axis => ((int)StepModeOf(axis)).ToString(CultureInfo.InvariantCulture),
                          extruder => ((int)StepModeOf(extruder)).ToString(CultureInfo.InvariantCulture),
                          axisSeparator: ":", extruderHeader: "E", firstExtruderSeparator: ":");

    /// <summary>What a bare M970.1 or M970.2 reports: the feedforward gain of every drive</summary>
    /// <param name="move">The move subsystem</param>
    /// <param name="velocity">Whether the velocity gain is the one being reported</param>
    /// <returns>The report</returns>
    /// <remarks>
    /// Six decimal places, which is what RepRapFirmware's "%f" gives a gain (GCodes3.cpp:1014). The
    /// caller must hold the object model lock
    /// </remarks>
    private static string ReportGains(Move move, PhaseStepFeedForwardConfig config)
    {

        char letter = config switch
        {
            PhaseStepFeedForwardConfig.Kv => 'v',
            PhaseStepFeedForwardConfig.Ka => 'a',
            _ => throw new ArgumentException()
        };

        return ReportPerDrive(move, $"Axis phase step K{letter} - ",
                          axis => GainOf(axis, config).ToString("F6", CultureInfo.InvariantCulture),
                          extruder => GainOf(extruder, config).ToString("F6", CultureInfo.InvariantCulture),
                          axisSeparator: ":", extruderHeader: "E", firstExtruderSeparator: ":");
    }

    /// <summary>The feedforward gain M970.1 or M970.2 reports for one drive</summary>
    private static float GainOf(IPhaseSteppingDrive drive, PhaseStepFeedForwardConfig config)
        => config switch
        {
            PhaseStepFeedForwardConfig.Kv => drive.PhaseStepKv,
            PhaseStepFeedForwardConfig.Ka => drive.PhaseStepKa,
            _ => throw new ArgumentException()
        };

    /// <summary>The step mode a drive is in, which is what a bare M970 reports for it</summary>
    private static StepMode StepModeOf(IPhaseSteppingDrive drive)
        => drive.PhaseStep == true ? StepMode.Phase : StepMode.StepDir;

    /// <summary>
    /// M970.3: configure the phase correction of one driver
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The correction belongs to the driver rather than to the axis, which is why P names one directly
    /// and nothing is recorded on this side: it is a property of the motor, and the board that drives
    /// it is what holds it
    /// </remarks>
    private async ValueTask<Message> ConfigurePhaseCorrectionAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        DriverId driver = code.GetDriverId('P');
        CanAddresses.CheckAddressHasHardware(driver.Board, $"Driver {driver}");

        return await linkInterface.SendDriverCodeRequestAsync<CanMessageM970Point3>(driver, 'P', code, cancellationToken);
    }

    /// <summary>
    /// M572: set or report the pressure advance of each extruder
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandlePressureAdvanceAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (!code.TryGetFloatArray('S', ExtruderPressureAdvance.CoefficientCount, out float[]? given))
        {
            // Every extruder whatever D says, as ExtruderShaper::AppendParameters writes each
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                StringBuilder report = new("Extruder pressure advance");
                char separator = ':';
                foreach (Extruder extruder in model.Move.Extruders)
                {
                    ExtruderPressureAdvance pa = extruder.PressAdv;
                    report.Append(separator).Append(' ').Append(pa.D is float d
                        ? string.Format(CultureInfo.InvariantCulture, "({0:F3} {1:F3} {2:F2})", pa.K0, pa.K1, d)
                        : pa.K0.ToString("F3", CultureInfo.InvariantCulture));
                    separator = ',';
                }
                return new Message(MessageType.Success, report.ToString());
            }
        }

        if (given.Any(k => k < 0.0f))
        {
            return new Message(MessageType.Error, "pressure advance values must be non-negative");
        }

        // A second coefficient applies above the extrusion speed L names; one value is single-slope,
        // with the distance infinite, and L is not read (Move::ConfigurePressureAdvance)
        float k0 = given[0], k1 = given.Length > 1 ? given[1] : given[0];
        float dk = float.PositiveInfinity;
        if (given.Length > 1)
        {
            code.MustSee('L');
            dk = code.GetFloat('L', min: 0.0f);
        }

        // The coefficient still goes to the boards, which apply it to the moves already in their own
        // queues, so those have to have run out first - what RepRapFirmware's
        // Move::ConfigurePressureAdvance takes the movement lock for. The moves this side has queued
        // carry the value they were built with, so once the push is gone the Barrier class this code
        // is declared with can become Ordered
        // TODO revisit when pressure advance no longer has to be pushed to the drivers
        ShortPressureAdvanceParameters sent = new();
        sent.K[0] = (Half)k0;
        sent.K[1] = (Half)k1;
        sent.Dk = (Half)dk;

        // The model holds the values as given rather than at the half precision the message carries.
        // A first coefficient of zero turns pressure advance off whatever the rest say, so the distance
        // reads as infinite, as ExtruderShaper::SetParameters makes it
        void UpdateExtruder(Extruder e, List<RemoteDrivers.DriverValue<ShortPressureAdvanceParameters>> toUpdate)
        {
#pragma warning disable CS0618
            e.PressureAdvance = k0;
#pragma warning restore
            e.PressAdv.K0 = k0;
            e.PressAdv.K1 = k1;
            e.PressAdv.D = (k0 == 0.0f || float.IsInfinity(dk)) ? null : dk;
            if (e.Driver is not null)
            {
                toUpdate.Add(new RemoteDrivers.DriverValue<ShortPressureAdvanceParameters>(e.Driver, sent));
            }
        }

        // The coefficient rides on each move built from here on, so the moves already queued keep the
        // one they were built with
        List<RemoteDrivers.DriverValue<ShortPressureAdvanceParameters>> toUpdate = [];
        Message result = await UpdateMoveTuningAsync(move =>
        {
            // D names the extruders to change; without it the selected tool's are set
            if (code.TryGetIntArray('D', Motion.Native.MotionLimits.MaxExtruders, out int[]? selected, min: 0, max: move.Extruders.Count - 1))
            {
                foreach (int extruder in selected)
                {
                    UpdateExtruder(move.Extruders[extruder], toUpdate);
                }
            }
            else if (toolManager.Current is Tool ct)
            {
                foreach (int extruder in ct.Extruders)
                {
                    UpdateExtruder(move.Extruders[extruder], toUpdate);
                }
            }
            else
            {
                return new Message(MessageType.Error, "No tool selected");
            }
            return new Message();
        }, cancellationToken);

        if (result.Type == MessageType.Error || toUpdate.Count == 0)
        {
            return result;
        }

        return (await RemoteDrivers.SetPressureAdvanceAsync(linkInterface, toUpdate, cancellationToken)).ToMessage();
    }

    /// <summary>
    /// M592: configure nonlinear extrusion
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The three coefficients are set together, not individually: RepRapFirmware's
    /// <c>Move::ConfigureNonlinearExtrusion</c> starts from A=0, B=0, L=0.2 on every invocation, so
    /// <c>M592 D0 A0.01</c> also resets B and the limit. Updating only the parameters present would
    /// give a different machine from the same G-code.
    /// </remarks>
    private ValueTask<Message> HandleNonlinearExtrusionAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int extruderNumber = code.GetInt('D');

        // No standstill flush: RRF takes no movement lock for M592
        return UpdateMoveTuningAsync(move =>
        {
            if (extruderNumber < 0 || extruderNumber >= move.Extruders.Count)
            {
                return new Message(MessageType.Error, $"Invalid extruder number '{extruderNumber}'");
            }

            ExtruderNonlinear nonlinear = move.Extruders[extruderNumber].Nonlinear;
            bool seenA = code.TryGetFloat('A', out float a);
            bool seenB = code.TryGetFloat('B', out float b);
            bool seenLimit = code.TryGetFloat('L', out float limit, min: 0.0F);

            if (!seenA && !seenB && !seenLimit)
            {
                // RepRapFirmware's wording, which DWC, PanelDue and a decade of macros parse
                return new Message(MessageType.Success,
                                   string.Format(CultureInfo.InvariantCulture,
                                                 "Drive {0} nonlinear extrusion coefficients: A={1:G3}, B={2:G3}, limit={3:F2}",
                                                 extruderNumber, nonlinear.A, nonlinear.B, nonlinear.UpperLimit));
            }

            nonlinear.A = seenA ? a : 0.0F;
            nonlinear.B = seenB ? b : 0.0F;
            nonlinear.UpperLimit = seenLimit ? limit : DefaultNonlinearExtrusionLimit;
            return new Message();
        }, cancellationToken);
    }

    /// <summary>
    /// Largest nonlinear extrusion correction M592 applies when no L parameter is given, matching
    /// RepRapFirmware's <c>DefaultNonlinearExtrusionLimit</c>
    /// </summary>
    private const float DefaultNonlinearExtrusionLimit = 0.2F;

    /// <summary>
    /// M593: configure input shaping
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's AxisShaper::Configure. The impulses are worked out here, recorded in
    /// <c>move.shaping</c> and sent to every board that has drivers, which shape the moves; the planner
    /// is told how long the shaping spreads a move over
    /// </remarks>
    private async ValueTask<Message> HandleInputShapingAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        float[] amplitudes = [];
        uint[] delays = [];
        bool configured = false;
        Message result = await UpdateMoveTuningAsync(move =>
        {
            InputShaping shaping = move.Shaping;
            bool seen = code.HasParameter('F') || code.HasParameter('S') || code.HasParameter('P')
                        || code.HasParameter('H') || code.HasParameter('T');

            InputShapingType type = shaping.Type;
            if (code.TryGetString('P', out string? typeName))
            {
                // The names are RepRapFirmware's InputShaperType, which are the members' names in lower case
                string reduced = DuetAPI.Utility.ReducedString.Reduce(typeName);
                InputShapingType? named = Enum.GetValues<InputShapingType>()
                                              .Select(member => (InputShapingType?)member)
                                              .FirstOrDefault(member => member!.Value.ToString().Equals(reduced, StringComparison.OrdinalIgnoreCase));
                if (named is null)
                {
                    return new Message(MessageType.Error, $"Unknown input shaper type '{reduced}'");
                }
                type = named.Value;
            }
            float frequency = code.GetFloat('F', shaping.Frequency, min: InputShaper.MinFrequency, max: InputShaper.MaxFrequency);
            float damping = code.GetFloat('S', shaping.Damping, min: 0.0f, max: InputShaper.MaxDamping(type));

            if (!seen)
            {
                return new Message(MessageType.Success, ReportInputShaping(shaping));
            }

            float[]? customAmplitudes = null;
            uint[]? customDelays = null;
            if (type == InputShapingType.Custom)
            {
                code.MustSee('H');
                customAmplitudes = code.GetFloatArray('H', InputShaper.MaxImpulses - 1);
                if (code.TryGetFloatArray('T', InputShaper.MaxImpulses - 1, out float[]? rawDelays, pad: true))
                {
                    if (rawDelays.Length != customAmplitudes.Length)
                    {
                        return new Message(MessageType.Error, "Number of delays must be same as number of amplitudes");
                    }
                    for (int i = 0; i < rawDelays.Length; i++)
                    {
                        if (rawDelays[i] <= 0.0f || (i != 0 && rawDelays[i] <= rawDelays[i - 1]))
                        {
                            return new Message(MessageType.Error, "Delays must be positive and in strictly increasing order");
                        }
                    }
                    customDelays = [.. rawDelays.Select(delay => (uint)MathF.Round(Motion.MotionUnits.ClocksFromSeconds(delay), MidpointRounding.ToEven))];
                }
            }

            (amplitudes, delays, float tookDamping) = InputShaper.Impulses(type, frequency, damping, customAmplitudes, customDelays);
            shaping.Type = type;
            shaping.Frequency = frequency;
            shaping.Damping = tookDamping;
            shaping.Amplitudes.Clear();
            shaping.Delays.Clear();
            for (int i = 0; i < amplitudes.Length; i++)
            {
                shaping.Amplitudes.Add(amplitudes[i]);
                shaping.Delays.Add(delays[i] / Motion.Native.MotionLimits.StepClockRate);
            }
            configured = true;
            return new Message();
        }, cancellationToken);

        return configured ? await SendInputShapingAsync(amplitudes, delays, cancellationToken) : result;
    }

    /// <summary>
    /// Tell every expansion board that has drivers the impulses to shape its moves with
    /// </summary>
    /// <param name="amplitudes">Amplitude of each impulse</param>
    /// <param name="delays">Delay of each impulse, in step clocks</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said</returns>
    /// <remarks>
    /// AxisShaper::UpdateRemoteInputShaping, which asks each board with drivers in address order,
    /// whatever an earlier one said, and reports the worst. A board that has not announced its driver
    /// count is not asked
    /// </remarks>
    private async ValueTask<Message> SendInputShapingAsync(float[] amplitudes, uint[] delays, CancellationToken cancellationToken)
    {
        List<byte> boards;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            boards = [.. model.Boards.Where(board => board.CanAddress is int address && address != CanId.MasterAddress && board.MaxMotors > 0)
                                     .Select(board => (byte)board.CanAddress!.Value)
                                     .Order()];
        }

        List<Message> replies = [];
        foreach (byte board in boards)
        {
            CanMessageSetInputShapingV1 message = new() { NumImpulses = (ushort)amplitudes.Length };
            for (int i = 0; i < amplitudes.Length; i++)
            {
                message.Impulses[i].Coefficient = amplitudes[i];
                message.Impulses[i].ImpulseDelay = delays[i];
            }
            replies.Add(await linkInterface.SendCanRequestAsync(board, in message, cancellationToken));
        }
        return replies.ToMessage();
    }

    /// <summary>What a bare M593 reports (AxisShaper::Configure)</summary>
    private static string ReportInputShaping(InputShaping shaping)
    {
        if (shaping.Type == InputShapingType.None)
        {
            return "Input shaping is disabled";
        }

        StringBuilder report = new(string.Format(CultureInfo.InvariantCulture, "Input shaping '{0}' at {1:F1}Hz damping factor {2:F2}",
                                                 shaping.Type.ToString().ToLowerInvariant(), shaping.Frequency, shaping.Damping));
        if (shaping.Amplitudes.Count > 1)
        {
            report.Append(", impulses");
            foreach (float amplitude in shaping.Amplitudes)
            {
                report.Append(CultureInfo.InvariantCulture, $" {amplitude:F3}");
            }
            report.Append(" with delays (ms)");
            foreach (float delay in shaping.Delays)
            {
                report.Append(CultureInfo.InvariantCulture, $" {delay * 1000.0f:F2}");
            }
        }
        return report.ToString();
    }

    /// <summary>
    /// M82 and M83: whether extruder coordinates are absolute or relative
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// This overrides what G90 and G91 set for the extruders only, which is why it is a setting of
    /// its own rather than a synonym
    /// </remarks>
    private async ValueTask<Message> HandleExtruderPositioningAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            InputChannel? input = model.Inputs[code.Channel];
            if (input is null)
            {
                return new Message(MessageType.Error, $"Unknown code channel {code.Channel}");
            }
            input.DrivesRelative = code.MajorNumber == 83;
        }
        return new Message();
    }

    /// <summary>
    /// M114: report where the machine is
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The shape is RepRapFirmware's, which is in turn Marlin's with the machine coordinates and step
    /// counts appended. There is deliberately no space after each axis colon: Pronterface misparses
    /// the reply if there is one
    /// </remarks>
    private async ValueTask<Message> HandleReportPositionAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        _ = code;
        StringBuilder builder = new();

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Move move = model.Move;

            foreach (Axis axis in move.Axes)
            {
                if (axis.Visible)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"{axis.Letter}:{axis.UserPosition:F3} ");
                }
            }

            // The virtual extruder position, which is what OctoPrint reads
            float virtualEPos = move.MotionSystems.Count > 0 ? move.MotionSystems[0].VirtualEPos : 0.0f;
            builder.Append(CultureInfo.InvariantCulture, $"E:{virtualEPos:F3} ");

            for (int extruder = 0; extruder < move.Extruders.Count; extruder++)
            {
                builder.Append(CultureInfo.InvariantCulture, $"E{extruder}:{move.Extruders[extruder].Position:F1} ");
            }

            builder.Append("Count");
            foreach (Axis axis in move.Axes)
            {
                if (axis.Visible)
                {
                    builder.Append(CultureInfo.InvariantCulture, $" {axis.StepPos}");
                }
            }

            builder.Append(" Machine");
            foreach (Axis axis in move.Axes)
            {
                if (axis.Visible)
                {
                    builder.Append(CultureInfo.InvariantCulture, $" {axis.MachinePosition ?? 0.0f:F3}");
                }
            }
        }
        return new Message(MessageType.Success, builder.ToString());
    }

    /// <summary>
    /// M120 and M121: push and pop a level of this channel's machine state stack
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// M121 pops only an M120 level of its own file, never the level of the macro it is in or a level its caller
    /// pushed. A full stack aborts every file on the channel, as RepRapFirmware's GCodes::Push does, because a loop or
    /// a recursion pushing levels would only fail again
    /// </remarks>
    private async ValueTask<Message> HandleStateStackAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool done;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            InputChannel? input = model.Inputs[code.Channel];
            done = code.MajorNumber == 120 ? stateStack.TryPushLocal(code.Channel, input) : stateStack.TryPopLocal(code.Channel, input);
        }

        if (done)
        {
            return new Message();
        }
        if (code.MajorNumber == 121)
        {
            return new Message(MessageType.Error, InterpreterStateStack.UnderflowError(code.Channel));
        }
        await codeProcessor.AbortAllFilesAsync(code.Channel, cancellationToken);
        return new Message(MessageType.Error, InterpreterStateStack.OverflowError(code.Channel));
    }

    /// <summary>
    /// M220: set or report the speed factor applied to every move
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleSpeedFactorAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (!code.TryGetFloat('S', out float percentage))
            {
                return new Message(MessageType.Success,
                                   string.Format(CultureInfo.InvariantCulture, "Speed factor: {0:F1}%", model.Move.SpeedFactor * 100.0f));
            }

            float factor = percentage * 0.01f;
            if (factor < MinOverrideFactor)
            {
                return new Message(MessageType.Error, "Invalid speed factor");
            }
            model.Move.SpeedFactor = factor;
        }
        return new Message();
    }

    /// <summary>
    /// M221: set or report the extrusion factor
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Without D the code applies to the extruders of the current tool, which needs a tool subsystem.
    /// Until then D is required rather than silently applying to everything, which would be worse
    /// than saying so
    /// </remarks>
    private async ValueTask<Message> HandleExtrusionFactorAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool seenExtruder = code.TryGetInt('D', out int extruderNumber);

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (seenExtruder && (extruderNumber < 0 || extruderNumber >= model.Move.Extruders.Count))
            {
                return new Message(MessageType.Error, $"Invalid extruder number '{extruderNumber}'");
            }

            // Without D the code addresses whichever extruders the current tool collects, which is what
            // makes a slicer's bare M221 apply to the tool that is printing
            Tool? tool = toolManager.Current;
            if (!seenExtruder && tool is null)
            {
                return new Message(MessageType.Error, "No tool selected");
            }

            IEnumerable<int> addressed = seenExtruder ? [extruderNumber] : tool!.Extruders;

            if (code.TryGetFloat('S', out float percentage))
            {
                // A factor below the minimum is dropped rather than refused, as RepRapFirmware does:
                // the code has already been accepted by the time the value is read
                float factor = percentage * 0.01f;
                if (factor >= MinOverrideFactor)
                {
                    foreach (int number in addressed)
                    {
                        if (number >= 0 && number < model.Move.Extruders.Count)
                        {
                            model.Move.Extruders[number].Factor = factor;
                        }
                    }
                }
                return new Message();
            }

            if (seenExtruder)
            {
                return new Message(MessageType.Success,
                                   string.Format(CultureInfo.InvariantCulture, "Extrusion factor for extruder {0}: {1:F1}%",
                                                 extruderNumber, model.Move.Extruders[extruderNumber].Factor * 100.0f));
            }

            StringBuilder report = new("Extrusion factor(s) for current tool:");
            foreach (int number in addressed)
            {
                if (number >= 0 && number < model.Move.Extruders.Count)
                {
                    report.Append(CultureInfo.InvariantCulture, $" {model.Move.Extruders[number].Factor * 100.0f:F1}%");
                }
            }
            return new Message(MessageType.Success, report.ToString());
        }
    }

    /// <summary>
    /// M290: babystepping
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The offset is applied to every move built afterwards rather than by moving now, which is what
    /// lets it be adjusted while a print is running. S is a synonym for Z, and R0 makes the values
    /// absolute rather than a change to what is already applied. Z is the axis lettered Z wherever it
    /// is; RepRapFirmware's S always has one to go to, so S on a machine without a Z axis is an error
    /// rather than a value quietly dropped
    /// </remarks>
    private async ValueTask<Message> HandleBabysteppingAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool absolute = code.GetInt('R', defaultValue: 1) == 0;
        bool seen = false;
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            // S has meant "the Z axis" since before M290 took axis letters
            int zAxis = AxisIndices.IndexOf(move, 'Z');
            if (zAxis < 0 && code.HasParameter('S'))
            {
                return new Message(MessageType.Error, AxisIndices.NoAxisMessage("Z"));
            }

            // A relative babystep moves an axis on from where it is, which means nothing until the axis
            // is homed, so RepRapFirmware refuses it then, as it does a move (GCodes2.cpp case 290). An
            // absolute one only records the offset. Checked before anything changes
            if (!absolute)
            {
                uint axesMentioned = 0;
                for (int index = 0; index < move.Axes.Count && index < Motion.Native.MotionLimits.MaxAxes; index++)
                {
                    if (code.HasParameter(move.Axes[index].Letter) || (index == zAxis && code.HasParameter('S')))
                    {
                        axesMentioned |= 1u << index;
                    }
                }
                if (axesMentioned != 0)
                {
                    MoveInterpreter.CheckEnoughAxesHomed(planner.Parameters.Geometry, move, axesMentioned, move.Axes.Count);
                }
            }

            for (int index = 0; index < move.Axes.Count; index++)
            {
                Axis axis = move.Axes[index];

                bool haveValue = code.TryGetFloat(axis.Letter, out float value);
                if (!haveValue && index == zAxis)
                {
                    haveValue = code.TryGetFloat('S', out value);
                }
                if (!haveValue)
                {
                    continue;
                }

                axis.Babystep = absolute ? value : axis.Babystep + Math.Clamp(value, -MaxRelativeBabystep, MaxRelativeBabystep);
                seen = true;
            }

            // TODO push new babystep values into the DDARing so they happen ASAP rather than waiting for the next move to be built

            if (!seen)
            {
                StringBuilder builder = new("Baby stepping offsets (mm):");
                foreach (Axis axis in move.Axes)
                {
                    builder.Append(CultureInfo.InvariantCulture, $" {axis.Letter}:{axis.Babystep:F3}");
                }
                report = builder.ToString();
            }
        }

        if (!seen)
        {
            return new Message(MessageType.Success, report!);
        }

        return await planner.ReconfigureAsync(cancellationToken) ? new Message() : MotionConfigRejected;
    }

    /// <summary>
    /// M425: configure backlash compensation
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private ValueTask<Message> HandleBacklashAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        return UpdateMoveTuningAsync(move =>
        {
            bool seen = false;
            foreach (Axis axis in move.Axes)
            {
                if (code.TryGetFloat(axis.Letter, out float backlash))
                {
                    axis.Backlash = MathF.Max(backlash, 0.0f);
                    seen = true;
                }
            }

            if (code.TryGetInt('S', out int factor, min: 1, max: 100))
            {
                move.BacklashFactor = factor;
                seen = true;
            }

            if (seen)
            {
                return new Message();
            }

            StringBuilder builder = new("Backlash correction (mm)");
            foreach (Axis axis in move.Axes)
            {
                builder.Append(CultureInfo.InvariantCulture, $" {axis.Letter}: {axis.Backlash:F3}");
            }
            builder.Append(CultureInfo.InvariantCulture, $", correction distance multiplier {move.BacklashFactor}");
            return new Message(MessageType.Success, builder.ToString());
        }, cancellationToken);
    }

    /// <summary>
    /// M556: configure axis skew compensation
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The values given are deviations measured over the distance S, and what is stored is the
    /// tangent of the resulting angle. X is the XY skew, Y the YZ skew and Z the XZ skew
    /// </remarks>
    private async ValueTask<Message> HandleAxisCompensationAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool seen = false;
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Skew skew = model.Move.Compensation.Skew;

            if (code.TryGetFloat('S', out float measuredOver, min: 0.0f))
            {
                if (code.TryGetFloat('X', out float xDeviation))
                {
                    skew.TanXY = xDeviation / measuredOver;
                    seen = true;
                }
                if (code.TryGetFloat('Y', out float yDeviation))
                {
                    skew.TanYZ = yDeviation / measuredOver;
                    seen = true;
                }
                if (code.TryGetFloat('Z', out float zDeviation))
                {
                    skew.TanXZ = zDeviation / measuredOver;
                    seen = true;
                }
            }

            if (code.TryGetInt('P', out int compensateXY))
            {
                skew.CompensateXY = compensateXY <= 0;
                seen = true;
            }

            if (!seen)
            {
                report = string.Format(CultureInfo.InvariantCulture,
                                       "Axis compensations - {0}: {1:F5}, YZ: {2:F5}, ZX: {3:F5}",
                                       skew.CompensateXY ? "XY" : "YX", skew.TanXY, skew.TanYZ, skew.TanXZ);
            }
        }

        return seen ? new Message() : new Message(MessageType.Success, report!);
    }

    /// <summary>
    /// M564: whether moves are limited to the axis travel, whether a relative move past a limit is
    /// clamped or refused, and whether moves are allowed before homing
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Ported from <c>GCodes2.cpp</c> case 564, which only sets the three flags. The move interpreter
    /// reads them from the object model as it builds each move, so nothing is pushed to the planner:
    /// reconfiguring it here would recalculate its end points while moves are still running, and
    /// M564 does not wait for standstill any more than RepRapFirmware's does
    /// </remarks>
    private async ValueTask<Message> HandleMovementLimitsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool seen = false;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            if (code.TryGetInt('S', out int limitAxes))
            {
                move.LimitAxes = limitAxes > 0;
                seen = true;
            }
            if (code.TryGetInt('H', out int noMovesBeforeHoming))
            {
                move.NoMovesBeforeHoming = noMovesBeforeHoming > 0;
                seen = true;
            }
            if (code.TryGetInt('R', out int limitAxesRelative))
            {
                move.LimitAxesRelative = limitAxesRelative > 0;
                seen = true;
            }

            if (!seen)
            {
                return new Message(MessageType.Success, string.Format(
                    "Movement outside the bed is {0}permitted, movement before homing is {1}permitted, relative moves are {2}clamped to the axis limits",
                    move.LimitAxes ? "not " : string.Empty,
                    move.NoMovesBeforeHoming ? "not " : string.Empty,
                    move.LimitAxesRelative ? string.Empty : "not "));
            }
        }

        return new Message();
    }

    /// <summary>
    /// M665, M666 and M669: select the machine's geometry and configure it
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// <para>
    /// One handler for all three, because all three do the same thing to the same object: M669
    /// selects a geometry and configures whichever one is selected, M665 configures a delta's
    /// geometry, and M666 configures its corrections. Which parameters mean what is the geometry's
    /// business rather than this handler's - see
    /// <see cref="Motion.Kinematics.KinematicsConfigurator"/>.
    /// </para>
    /// <para>
    /// The geometry is configured first and the object model written from it. All of it happens under the model's
    /// write lock, so the geometry is configured against the axes <c>move.axes[]</c> has and installed
    /// before anything else can change them; the planner lock is taken inside it.
    /// </para>
    /// </remarks>
    private async ValueTask<Message> HandleKinematicsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int mCode = code.MajorNumber!.Value;
        bool seen = false;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            KinematicsEngine geometry = KinematicsConfigurator.Apply(planner.Geometry, model.Move, code, ref seen);

            if (!seen)
            {
                // Nothing to configure, so the code is asking rather than telling. A geometry that the
                // code does not apply to says so, and that is an error rather than a report
                StringBuilder builder = new();
                bool applies = geometry.AppendReport(builder, mCode);
                return new Message(applies ? MessageType.Success : MessageType.Error, builder.ToString());
            }

            planner.SetGeometry(geometry);
            KinematicsConfigurator.WriteTo(geometry, model.Move);

            // The geometry moved underneath the machine, so nothing is where it was
            foreach (Axis axis in model.Move.Axes)
            {
                axis.Homed = false;
            }
        }

        return await planner.ReconfigureAsync(cancellationToken) ? new Message() : MotionConfigRejected;
    }

    /// <summary>
    /// M671: set the positions of the Z leadscrews or bed levelling screws
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleLeadscrewsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        bool seen = false;
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (model.Move.Kinematics is not ZLeadscrewKinematics leadscrewKinematics)
            {
                return new Message(MessageType.Error, "M671 is not applicable to this kinematics");
            }

            TiltCorrection tilt = leadscrewKinematics.TiltCorrection;

            if (code.TryGetFloatArray('X', ZLeadscrewKinematics.MaxLeadscrews, out float[]? screwX))
            {
                tilt.ScrewX.Clear();
                foreach (float x in screwX)
                {
                    tilt.ScrewX.Add(x);
                }
                seen = true;
            }
            if (code.TryGetFloatArray('Y', ZLeadscrewKinematics.MaxLeadscrews, out float[]? screwY))
            {
                tilt.ScrewY.Clear();
                foreach (float y in screwY)
                {
                    tilt.ScrewY.Add(y);
                }
                seen = true;
            }

            if (seen && tilt.ScrewX.Count != tilt.ScrewY.Count)
            {
                return new Message(MessageType.Error, "M671: must have the same number of X and Y coordinates");
            }

            if (code.TryGetFloat('S', out float maxCorrection))
            {
                tilt.MaxCorrection = maxCorrection;
                seen = true;
            }
            if (code.TryGetFloat('P', out float screwPitch))
            {
                tilt.ScrewPitch = screwPitch;
                seen = true;
            }
            if (code.TryGetFloat('F', out float correctionFactor))
            {
                tilt.CorrectionFactor = correctionFactor;
                seen = true;
            }

            if (!seen)
            {
                StringBuilder builder = new("Leadscrew/levelling screw coordinates");
                for (int screw = 0; screw < tilt.ScrewX.Count; screw++)
                {
                    builder.Append(CultureInfo.InvariantCulture, $" {tilt.ScrewX[screw]:F1},{tilt.ScrewY[screw]:F1}");
                }
                builder.Append(CultureInfo.InvariantCulture,
                               $", maximum correction {tilt.MaxCorrection:F2}mm, manual adjusting screw pitch {tilt.ScrewPitch:F2}mm");
                report = builder.ToString();
            }
        }

        if (!seen)
        {
            return new Message(MessageType.Success, report!);
        }

        return await planner.ReconfigureAsync(cancellationToken) ? new Message() : MotionConfigRejected;
    }

    /// <summary>
    /// M574: configure the endstops
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// Each axis letter carries where its endstop is - 0 none, 1 low end, 2 high end - S says what
    /// kind of input it is, and P names the port. The board carrying that port is asked to watch it
    /// and to report changes, which is what turns an endstop into something a move can stop on
    /// </remarks>
    private async ValueTask<Message> HandleEndstopConfigAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // S defaults to a switch on an input pin, which is what almost every endstop is
        RrfEndstopType endstopType = code.GetEnum<RrfEndstopType>('S', RrfEndstopType.InputPin);

        // K names the Z probe that stands in for the endstop. It is read whether or not S asked for
        // one, as RepRapFirmware does, so that a number out of range is refused rather than reaching
        // sensors.endstops[].probe and pointing at a probe that does not exist
        int probeNumber = 0;
        if (code.HasParameter('K'))
        {
            probeNumber = code.GetInt('K');
            if (probeNumber < 0 || probeNumber >= RemoteProbes.MaxProbes)
            {
                return new Message(MessageType.Error,
                                   $"Z probe number must be between 0 and {RemoteProbes.MaxProbes - 1}");
            }
        }

        List<(int Axis, EndstopPosition Position)> configured = [];

        // Kept per axis rather than in one list, because an axis whose monitors cannot all be created
        // has to give back everything it holds, and that is a question about one axis at a time
        Dictionary<int, List<InputMonitors.Monitored>> monitorsBefore = [], monitorsAfter = [];
        string? report = null;

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Move move = model.Move;

            for (int axis = 0; axis < move.Axes.Count; axis++)
            {
                if (code.TryGetEnum(move.Axes[axis].Letter, out EndstopPosition position,
                                    errorString: _ => "Invalid endstop position"))
                {
                    configured.Add((axis, position));
                }
            }

            if (code.HasParameter('E'))
            {
                return (configured.Count != 0)
                    ? new Message(MessageType.Error, "Cannot configure axis and extruder endstops in the same command")
                    : ConfigureExtruderEndstop(code);
            }

            if (configured.Count == 0)
            {
                StringBuilder builder = new("Endstop configuration:");
                for (int axis = 0; axis < move.Axes.Count; axis++)
                {
                    builder.Append(CultureInfo.InvariantCulture, $"\n{move.Axes[axis].Letter}: ");
                    Endstop? endstop = axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null;
                    builder.Append(endstop is null
                                   ? "none"
                                   : $"{(endstop.HighEnd ? "high end" : "low end")} {DescribeEndstop(endstop)}");
                }
                for (int extruder = 0; extruder < move.Extruders.Count; extruder++)
                {
                    if (move.Extruders[extruder].EndstopInput is int input)
                    {
                        builder.Append(CultureInfo.InvariantCulture, $"\nE{extruder}: input pin {input}");
                    }
                }
                report = builder.ToString();
            }
            else
            {
                // A port can only be named for one axis at a time, because it names one input
                bool hasPort = code.TryGetString('P', out string? port);
                if (hasPort && (configured.Count > 1 || endstopType != RrfEndstopType.InputPin))
                {
                    return new Message(MessageType.Error, "Invalid use of P parameter");
                }

                if (hasPort && ValidateEndstopPorts(port!, move.Axes[configured[0].Axis]) is string portError)
                {
                    return new Message(MessageType.Error, portError);
                }

                foreach ((int axis, EndstopPosition position) in configured)
                {
                    // What this axis has boards watching for it now, so that whatever the new
                    // configuration does not want can be given back. Taken before the model is
                    // overwritten, because the old ports are what name the boards holding them
                    monitorsBefore[axis] = InputMonitors.Of(
                        axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null, axis);

                    if (position == EndstopPosition.None)
                    {
                        // Removing an endstop leaves the slot empty rather than absent, so the
                        // collection stays indexed by axis
                        if (axis < model.Sensors.Endstops.Count)
                        {
                            model.Sensors.Endstops[axis] = null;
                        }
                        continue;
                    }

                    Endstop endstop = GetOrCreateEndstop(axis);
                    endstop.HighEnd = position == EndstopPosition.HighEnd;
                    endstop.Type = ToEndstopType(endstopType); // TODO use EndstopType
                    endstop.Probe = endstop.Type == EndstopType.ZProbeAsEndstop ? probeNumber : null;
                    if (hasPort)
                    {
                        endstop.Port = port;
                    }
                }

                foreach ((int axis, _) in configured)
                {
                    monitorsAfter[axis] = InputMonitors.Of(
                        axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null, axis);
                }
            }
        }

        if (report is not null)
        {
            return new Message(MessageType.Success, report);
        }

        // Whatever the axes had watched for them and no longer want, before asking for what they do.
        // RepRapFirmware releases first, in SwitchEndstop::Configure, and the order is what makes
        // shrinking a multi-switch endstop work: P"1.io0.in+1.io1.in" reduced to P"1.io1.in" moves a
        // pin from one handle to another, and the board will not give it to the second while the
        // first still holds it. Only handles the new configuration will not re-create are dropped, so
        // a create that then fails cannot have cost an axis a monitor it was keeping
        await InputMonitors.ReleaseAsync(monitorsBefore.Values.SelectMany(monitors => monitors).ToList(),
                                         monitorsAfter.Values.SelectMany(monitors => monitors).ToList(),
                                         linkInterface, logger, cancellationToken);

        // Tell the boards to watch the ports. Done outside the model lock because it goes over CAN
        // Each axis is set up in turn and a refusal stops only that axis: an axis' endstop is
        // independent of its neighbours', so leaving the rest unconfigured would cost a homing move
        // an endstop for a reason that has nothing to do with it. What every axis said is reported
        // together
        List<Message> replies = [];
        foreach ((int axis, EndstopPosition position) in configured)
        {
            if (position == EndstopPosition.None)
            {
                continue;
            }

            Message reply = await CreateEndstopMonitorAsync(axis, cancellationToken);
            replies.Add(reply);

            if (!reply.Succeeded())
            {
                // An axis that could not be set up whole must not be left holding pins for the part
                // of it that worked - a switch-per-driver endstop whose second switch was refused
                // would otherwise keep the first one claimed under a handle the object model now
                // reads differently. RepRapFirmware's ReleasePorts on a failed Configure, which drops
                // every port of the endstop for the same reason. Both lists, because the old ports
                // may name a different board from the new ones
                List<InputMonitors.Monitored> held = [.. monitorsBefore[axis], .. monitorsAfter[axis]];
                await InputMonitors.ReleaseAsync(held, [], linkInterface, logger, cancellationToken);
            }
        }

        return replies.ToMessage();
    }

    /// <summary>
    /// M119: report which endstops are triggered
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    private async ValueTask<Message> HandleReportEndstopsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        _ = code;
        StringBuilder builder = new("Endstops - ");

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            for (int axis = 0; axis < model.Move.Axes.Count; axis++)
            {
                Endstop? endstop = axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null;
                string state = endstop is null ? "no endstop" : endstop.Triggered ? "at min stop" : "not stopped";
                builder.Append(CultureInfo.InvariantCulture, $"{model.Move.Axes[axis].Letter}: {state}, ");
            }
            // RepRapFirmware reports the currently selected probe here; there is only ever probe 0
            // to select until G30 exists to select another
            Probe? probe = model.Sensors.Probes.Count > 0 ? model.Sensors.Probes[0] : null;
            builder.Append("Z probe: ").Append(DescribeProbeState(probe));
        }
        return new Message(MessageType.Success, builder.ToString());
    }

    #region Helpers

    /// <summary>
    /// Where an endstop sits, as the M574 axis parameter spells it
    /// </summary>
    private enum EndstopPosition
    {
        /// <summary>The axis has no endstop</summary>
        None = 0,

        /// <summary>At the low end of the axis</summary>
        LowEnd = 1,

        /// <summary>At the high end of the axis</summary>
        HighEnd = 2
    }

    /// <summary>
    /// What kind of input an endstop is, as the M574 S parameter spells it
    /// </summary>
    /// <remarks>
    /// The numbering is RepRapFirmware's and is part of the interface a config.g depends on, so it
    /// is spelled out rather than derived from the object model's own enum, which is ordered
    /// differently and has no equivalent of the retired first entry
    /// </remarks>
    /// TODO standardise with EndstopType
    internal enum RrfEndstopType
    {
        /// <summary>Retired: used to select an active-low input</summary>
        ActiveLow = 0,

        /// <summary>A switch on an input pin</summary>
        InputPin = 1,

        /// <summary>The Z probe stands in for the endstop</summary>
        ZProbeAsEndstop = 2,

        /// <summary>Any driver of the axis stalling</summary>
        MotorStallAny = 3,

        /// <summary>Each driver of the axis stalling individually</summary>
        MotorStallIndividual = 4,

        /// <summary>A driver's encoder reporting a position error rather than its StallGuard</summary>
        MotorStallEncoder = 5
    }

    /// <summary>
    /// The object model's endstop type for an M574 S value
    /// </summary>
    /// <param name="type">The S value</param>
    /// <returns>The object model type</returns>
    private static EndstopType ToEndstopType(RrfEndstopType type) => type switch
    {
        RrfEndstopType.InputPin => EndstopType.InputPin,
        RrfEndstopType.ZProbeAsEndstop => EndstopType.ZProbeAsEndstop,
        RrfEndstopType.MotorStallAny => EndstopType.MotorStallAny,
        RrfEndstopType.MotorStallIndividual => EndstopType.MotorStallIndividual,
        RrfEndstopType.MotorStallEncoder => EndstopType.MotorStallEncoder,
        _ => EndstopType.Unknown
    };

    /// <summary>
    /// How M119 reports the state of a Z probe
    /// </summary>
    /// <param name="probe">The probe, or null if none is configured</param>
    /// <returns>The state</returns>
    private static string DescribeProbeState(Probe? probe)
    {
        if (probe is null || probe.Type == ProbeType.None)
        {
            return "not stopped";
        }

        int reading = probe.Value.Count > 0 ? probe.Value[0] : 0;
        return reading >= probe.Threshold ? "at min stop" : "not stopped";
    }

    /// <summary>
    /// Describe an endstop the way M574 reports it
    /// </summary>
    /// <param name="endstop">The endstop</param>
    /// <returns>The description</returns>
    private static string DescribeEndstop(Endstop endstop) => endstop.Type switch
    {
        EndstopType.InputPin => RemoteEndstops.PortsOf(endstop) is { Length: > 1 } ports
                                ? $"switches connected to pins {string.Join(' ', ports)}"
                                : $"switch connected to pin {endstop.Port ?? "(none)"}",
        EndstopType.ZProbeAsEndstop => "Z probe",
        EndstopType.MotorStallAny => "motor stall (any driver)",
        EndstopType.MotorStallIndividual => "motor stall (individual drivers)",
        _ => "unknown"
    };

    /// <summary>
    /// M574 E: bind a general purpose input to an extruder as its filament endstop, or report the binding
    /// </summary>
    /// <param name="code">The code</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The caller must hold the object model write lock. P-1 reverts to motor stall detection, as in
    /// RepRapFirmware's EndstopsManager::HandleM574
    /// </remarks>
    private Message ConfigureExtruderEndstop(Commands.Code code)
    {
        int extruder = code.GetInt('E', min: 0, max: model.Move.Extruders.Count - 1);
        Extruder drive = model.Move.Extruders[extruder];

        if (!code.TryGetInt('P', out int input, min: -1, max: GpioManager.MaxGpInPorts - 1))
        {
            return new Message(MessageType.Success, drive.EndstopInput is int bound
                                                    ? $"Extruder {extruder} endstop uses input pin {bound}"
                                                    : $"Extruder {extruder} endstop uses motor stall detection");
        }

        if (input >= 0 && (input >= model.Sensors.GpIn.Count || model.Sensors.GpIn[input] is null))
        {
            return new Message(MessageType.Error, $"Input pin {input} is not configured");
        }

        // TODO stop a G1 H1/H4 move of this extruder alone on the input, as EndstopsManager::EnableExtruderEndstops does, once extruder endstops are supported
        drive.EndstopInput = (input < 0) ? null : input;
        return new Message();
    }

    /// <summary>
    /// Find an axis' endstop, adding it if the axis has none yet
    /// </summary>
    /// <param name="axis">Axis number</param>
    /// <returns>The endstop</returns>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private Endstop GetOrCreateEndstop(int axis)
    {
        return model.Sensors.Endstops.GetOrAddAt(axis, () => new Endstop());
    }

    /// <summary>
    /// Check the P parameter of M574 against the axis it is being given to
    /// </summary>
    /// <param name="port">Port names, '+'-separated for an axis with a switch per driver</param>
    /// <param name="axis">The axis</param>
    /// <returns>The reason the ports were refused, or null if they are usable</returns>
    private static string? ValidateEndstopPorts(string port, Axis axis)
    {
        string[] ports = port.Split(IoPorts.PortSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (ports.Length == 0)
        {
            return null;                        // clearing the port is how an endstop is given up
        }

        if (ports.Length > Motion.Native.MotionLimits.MaxDriversPerAxis)
        {
            return $"Axis {axis.Letter} may have at most {Motion.Native.MotionLimits.MaxDriversPerAxis} endstop switches";
        }

        foreach (string switchPort in ports)
        {
            if (IoPorts.IsNoPort(switchPort))
            {
                // nil names no pin, and a switch with no pin would never trigger
                return SwitchPinNeeded(axis.Letter);
            }

            // The switches of an axis need not share a board: a move carries the address of each one
            // separately, as RepRapFirmware's SwitchEndstop keeps a board number per port
            if (!IoPorts.TrySplitPort(switchPort, "Endstop port", out _, out _, out string? error))
            {
                return error;
            }
        }
        return null;
    }

    /// <summary>
    /// Refusal of a switch endstop that names no pin
    /// </summary>
    /// <param name="letter">Axis letter</param>
    /// <returns>The error message</returns>
    /// <remarks>RepRapFirmware's wording in <c>EndstopsManager::HandleM574</c></remarks>
    private static string SwitchPinNeeded(char letter) => $"Pin name needed for switch-type endstop on {letter} axis";

    /// <summary>
    /// Ask the board carrying an endstop's port to watch it and report changes
    /// </summary>
    /// <param name="axis">Axis the endstop belongs to</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board had to say, which is an empty message if there was nothing to ask for</returns>
    /// <remarks>
    /// Until this is done the input is not reported at all, so an endstop that is configured but not
    /// monitored would silently never trigger
    /// </remarks>
    private async ValueTask<Message> CreateEndstopMonitorAsync(int axis, CancellationToken cancellationToken)
    {
        List<Message> replies = [];
        string[] ports;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Endstop? endstop = axis < model.Sensors.Endstops.Count ? model.Sensors.Endstops[axis] : null;
            if (endstop is null || endstop.Type != EndstopType.InputPin)
            {
                return new Message();           // nothing to monitor: not a switch on a pin
            }
            ports = RemoteEndstops.PortsOf(endstop);
        }

        if (ports.Length == 0)
        {
            return new Message();               // no port named yet, so there is nothing to ask for
        }

        // An axis with a switch per driver needs one monitor per switch, each under the handle that
        // driver's moves will name
        for (int switchIndex = 0; switchIndex < ports.Length; switchIndex++)
        {
            if (!IoPorts.TrySplitPort(ports[switchIndex], "Endstop port", out byte board,
                                             out string localPort, out string? error))
            {
                return new Message(MessageType.Error, error);
            }

            CanMessageCreateInputMonitorV1 message = new()
            {
                Handle = RemoteEndstops.HandleFor(axis, switchIndex),
                Threshold = 0,
                MinInterval = EndstopMinReportInterval
            };
            CanText.SetString(message.PinName, localPort);

            using ExpansionBoardManager.MonitorCreation creation = expansionBoardManager.BeginMonitorCreation(board, message.Handle);
            CanResponse response = await linkInterface.SendCanMessageAsync(board, in message, CanMessageType.StandardReply,
                                                                          cancellationToken: cancellationToken);
            Message reply = response.ToMessage();
            if (!response.Succeeded)
            {
                return reply;                   // the switch is not being watched, so stop here
            }

            // The board answers with the switch's current state, and this is the only chance to learn
            // it: from here it reports only changes, so a switch already closed - a machine powered
            // up resting on its endstop - would read as open until somebody moved the axis by hand.
            // A homing move would then not hold the axis, because nothing knew it needed holding
            await expansionBoardManager.NoteMonitorCreatedAsync(creation, response.Extra != 0, cancellationToken);

            // The board took the port but may still have had something to say about it, which the
            // code carries back rather than dropping for not being an error
            replies.Add(reply);
        }
        return replies.ToMessage();
    }

    /// <summary>
    /// Whether the code names a drive to configure rather than only asking for a report
    /// </summary>
    /// <param name="code">The code</param>
    /// <returns>True if it names an axis or the extruders</returns>
    /// <remarks>
    /// Waiting for standstill is only warranted when something is actually being changed. Doing it
    /// unconditionally would make a bare M92 or M906 - which DWC polls for - stall until the machine
    /// stopped, in the middle of a print
    /// </remarks>
    private static bool SetsAnyDrive(DuetAPI.Commands.Code code)
        => code.Parameters.Any(parameter => parameter.Letter == 'E' || Axis.Letters.Contains(parameter.Letter));

    /// <summary>
    /// Convert a steps per mm value quoted at one microstepping to the microstepping in use
    /// </summary>
    /// <param name="value">The value as given</param>
    /// <param name="quotedAt">Microstepping it was quoted at, or zero if it was not</param>
    /// <param name="inUse">Microstepping the drive is set to</param>
    /// <returns>Steps per mm at the microstepping in use, never below the minimum</returns>
    private static float ScaleForMicrostepping(float value, uint quotedAt, int inUse)
    {
        if (quotedAt != 0 && inUse > 0 && quotedAt != inUse)
        {
            value = value * inUse / quotedAt;
        }
        return MathF.Max(value, Move.MinimumStepsPerMm);
    }

    /// <summary>
    /// Apply a jerk value to the machine limit, the printing limit, or both
    /// </summary>
    /// <param name="value">The jerk in mm/min</param>
    /// <param name="setMax">Whether this sets the machine limit as well as the printing one</param>
    /// <param name="getMax">Reads the machine limit</param>
    /// <param name="setMaxValue">Writes the machine limit</param>
    /// <param name="setPrintingValue">Writes the printing limit</param>
    /// <remarks>
    /// The printing jerk is held at or below the machine limit, so setting only the printing jerk
    /// above the limit clamps it rather than raising the limit
    /// </remarks>
    private static void SetJerk(float value, bool setMax, Func<float> getMax, Action<float> setMaxValue, Action<float> setPrintingValue)
    {
        if (setMax)
        {
            setMaxValue(value);
            setPrintingValue(value);
        }
        else
        {
            setPrintingValue(MathF.Min(value, getMax()));
        }
    }

    /// <summary>
    /// Create an axis that has just been named for the first time
    /// </summary>
    /// <param name="letter">Its axis letter</param>
    /// <param name="wrapType">Wrap type from the R parameter, or null if it was not given</param>
    /// <param name="rotational">Whether it is rotational per the S parameter, or null if it was not given</param>
    /// <returns>The new axis</returns>
    private static Axis CreateAxis(char letter, AxisWrapType? wrapType, bool? rotational)
    {
        // A through D default to rotating, because that is what they conventionally are; every other
        // letter defaults to translating
        bool continuous = wrapType.HasValue ? wrapType.Value == AxisWrapType.WrapAt360 : letter is >= 'A' and <= 'D';

        Axis axis = new()
        {
            Letter = letter,
            Visible = true,
            ContinuousRotation = continuous,
            Rotational = rotational ?? continuous,
            MachinePosition = 0.0f,
            UserPosition = 0.0f
        };
        for (int workplace = 0; workplace < Model.MachineLimits.NumWorkplaces; workplace++)
        {
            axis.WorkplaceOffsets.Add(0.0f);
        }

        // Everything else an axis starts life with is the object model's, so that a bare Axis is a
        // movable one wherever it is constructed. Only the Z rule lives here, because it is selected
        // by the axis letter and this is where the letter is known. RepRapFirmware picks Z out by
        // index instead, index 2 being Z by convention
        if (letter == 'Z')
        {
            axis.Speed = Axis.DefaultZSpeed;
            axis.Acceleration = axis.ReducedAcceleration = Axis.DefaultZAcceleration;
            axis.Jerk = axis.PrintingJerk = Axis.DefaultZJerk;
            axis.StepsPerMm = Axis.DefaultZStepsPerMm;
        }
        return axis;
    }

    /// <summary>
    /// Whether a driver can be addressed, recording why not if it cannot
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <exception cref="GCodeException"></exception>
    /// <remarks>
    /// A board that has not announced itself yet is not a reason to reject a driver: config.g runs
    /// before the expansion boards have necessarily all been seen
    /// </remarks>
    private void CheckIsValidDriver(DriverId driver)
    {
        CheckDriverIsAddressable(driver);

        Board? board = model.FindBoard((byte)driver.Board);
        if (board is not null && board.MaxMotors > 0 && driver.Port >= board.MaxMotors)
        {
            throw new GCodeException($"Driver {driver} does not exist");
        }
    }

    /// <summary>
    /// Refuse a driver that no request can reach: one on a board without drivers, or numbered past what
    /// a board's driver bitmap holds
    /// </summary>
    /// <param name="driver">The driver</param>
    /// <exception cref="GCodeException">The driver cannot be addressed</exception>
    private static void CheckDriverIsAddressable(DriverId driver)
    {
        CanAddresses.CheckAddressHasHardware(driver.Board, $"Driver {driver}");
        if (driver.Port > RemoteDrivers.MaxLocalDriver)
        {
            throw new GCodeException($"Driver {driver} does not exist");
        }
    }

    /// <summary>
    /// Read a list of drivers, which may be on several boards
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="letter">Letter of the list</param>
    /// <param name="maxLength">Most drivers the list may hold</param>
    /// <param name="drivers">The drivers, in the order given</param>
    /// <returns>True if the code has the letter</returns>
    /// <exception cref="GCodeException">The list is too long, or names a driver that cannot be addressed</exception>
    /// <remarks>
    /// Whether a board has the driver is the board's to say, since config.g configures drivers before
    /// every board has announced itself
    /// </remarks>
    private static bool TryGetDriverList(Commands.Code code, char letter, int maxLength, [NotNullWhen(true)] out DriverId[]? drivers)
    {
        if (!code.TryGetDriverIdArray(letter, maxLength, out drivers))
        {
            return false;
        }
        foreach (DriverId driver in drivers)
        {
            CheckDriverIsAddressable(driver);
        }
        return true;
    }

    /// <summary>
    /// Find a driver that the mapping M584 asks for would give to two drives at once
    /// </summary>
    /// <param name="move">The move model as it stands</param>
    /// <param name="axisMapping">The drivers the code assigns to each axis letter it names</param>
    /// <param name="extruderMapping">The drivers it assigns to the extruders, or null if it names none</param>
    /// <returns>Why the mapping cannot be applied, or null if every driver is claimed once</returns>
    /// <remarks>
    /// A drive the code says nothing about keeps the drivers it has, so those are taken. One it does
    /// name gives up its old drivers, which is what lets a single code swap the drivers of two axes
    /// </remarks>
    private static string? FindDriverConflict(Move move, List<(char Letter, DriverId[] Drivers)> axisMapping, DriverId?[]? extruderMapping)
    {
        Dictionary<DriverId, string> owners = [];

        foreach (Axis axis in move.Axes)
        {
            if (!axisMapping.Any(mapping => mapping.Letter == axis.Letter))
            {
                foreach (DriverId driver in axis.Drivers)
                {
                    owners[driver] = $"axis {axis.Letter}";
                }
            }
        }

        // The E parameter is the whole set of extruders, so naming it frees every extruder driver
        if (extruderMapping is null)
        {
            for (int i = 0; i < move.Extruders.Count; i++)
            {
                if (move.Extruders[i].Driver is DriverId driver)
                {
                    owners[driver] = $"extruder {i}";
                }
            }
        }

        foreach ((char letter, DriverId[] drivers) in axisMapping)
        {
            foreach (DriverId driver in drivers)
            {
                if (owners.TryGetValue(driver, out string? owner))
                {
                    return $"Driver {driver} is already used by {owner}";
                }
                owners[driver] = $"axis {letter}";
            }
        }

        if (extruderMapping is not null)
        {
            for (int i = 0; i < extruderMapping.Length; i++)
            {
                if (extruderMapping[i] is DriverId driver)
                {
                    if (owners.TryGetValue(driver, out string? owner))
                    {
                        return $"Driver {driver} is already used by {owner}";
                    }
                    owners[driver] = $"extruder {i}";
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Apply one of the three current settings to an axis
    /// </summary>
    /// <param name="axis">The axis</param>
    /// <param name="which">906, 913 or 917</param>
    /// <param name="value">The value as given</param>
    private static void SetCurrent(Axis axis, int which, float value)
    {
        switch (which)
        {
            case 913: axis.PercentCurrent = ClampPercent(value); break;
            case 917: axis.PercentStstCurrent = ClampPercent(value); break;
            default: axis.Current = (int)MathF.Round(MathF.Max(value, 0.0f)); break;
        }
    }

    /// <summary>
    /// Apply one of the three current settings to an extruder
    /// </summary>
    /// <param name="extruder">The extruder</param>
    /// <param name="which">906, 913 or 917</param>
    /// <param name="value">The value as given</param>
    private static void SetCurrent(Extruder extruder, int which, float value)
    {
        switch (which)
        {
            case 913: extruder.PercentCurrent = ClampPercent(value); break;
            case 917: extruder.PercentStstCurrent = ClampPercent(value); break;
            default: extruder.Current = (int)MathF.Round(MathF.Max(value, 0.0f)); break;
        }
    }

    /// <summary>Read back whichever current setting a code addresses on an axis</summary>
    /// <param name="axis">The axis</param>
    /// <param name="which">906, 913 or 917</param>
    /// <returns>The value</returns>
    private static int CurrentOf(Axis axis, int which) => which switch
    {
        913 => axis.PercentCurrent,
        917 => axis.PercentStstCurrent ?? 0,
        _ => axis.Current
    };

    /// <summary>Read back whichever current setting a code addresses on an extruder</summary>
    /// <param name="extruder">The extruder</param>
    /// <param name="which">906, 913 or 917</param>
    /// <returns>The value</returns>
    private static int CurrentOf(Extruder extruder, int which) => which switch
    {
        913 => extruder.PercentCurrent,
        917 => extruder.PercentStstCurrent ?? 0,
        _ => extruder.Current
    };

    /// <summary>
    /// The value to send to a driver after a current setting changed
    /// </summary>
    /// <param name="axis">The axis</param>
    /// <param name="which">906, 913 or 917</param>
    /// <returns>Standstill percentage for M917, otherwise the current in mA</returns>
    /// <remarks>
    /// M913 is a percentage of the configured current rather than a setting of its own on the driver,
    /// so what goes out for both M906 and M913 is the resulting current
    /// </remarks>
    private static float CurrentToSend(Axis axis, int which)
        => which == 917 ? axis.PercentStstCurrent ?? 0 : CurrentAfterScaling(axis.Current, axis.PercentCurrent);

    /// <summary>
    /// The value to send to an extruder's driver after a current setting changed
    /// </summary>
    /// <param name="extruder">The extruder</param>
    /// <param name="which">906, 913 or 917</param>
    /// <returns>Standstill percentage for M917, otherwise the current in mA</returns>
    private static float CurrentToSend(Extruder extruder, int which)
        => which == 917 ? extruder.PercentStstCurrent ?? 0 : CurrentAfterScaling(extruder.Current, extruder.PercentCurrent);

    /// <summary>What one percent is as a fraction, the factor M913's percentage is stored through</summary>
    /// <remarks>
    /// RepRapFirmware's own literal (Move2.cpp Move::SetMotorCurrent case 913). It is single precision
    /// there - the firmware builds with <c>-fsingle-precision-constant</c> - and it has to be single
    /// precision here too, because the product is what goes on the bus: 400mA at 60% is 239.99998 in
    /// single precision and 240.0 in double, and a reference recorded from the firmware holds the first
    /// </remarks>
    private const float PercentToFraction = 0.01f;

    /// <summary>
    /// The current a driver is sent once M913's percentage has been applied to M906's current
    /// </summary>
    /// <param name="current">Configured current in mA</param>
    /// <param name="percent">Percentage of it to run at</param>
    /// <returns>The current in mA</returns>
    /// <remarks>
    /// In the order RepRapFirmware applies it: the percentage becomes a fraction first and the current
    /// is scaled by that, rather than the current being scaled and divided
    /// </remarks>
    private static float CurrentAfterScaling(int current, int percent)
        => current * Math.Clamp(PercentToFraction * percent, 0.0f, 1.0f);

    /// <summary>Clamp a percentage to the range a driver accepts</summary>
    /// <param name="value">The value as given</param>
    /// <returns>The clamped percentage</returns>
    private static int ClampPercent(float value) => Math.Clamp((int)MathF.Round(value), 0, 100);

    /// <summary>
    /// Note that every driver of an axis needs to be put into a given state
    /// </summary>
    /// <param name="toUpdate">List being built</param>
    /// <param name="drivers">The axis' drivers</param>
    /// <param name="mode">Driver state to apply</param>
    private static void ApplyDriverState(List<RemoteDrivers.DriverValue<(ushort, ushort)>> toUpdate, IEnumerable<DriverId> drivers,
                                         ushort mode)
    {
        foreach (DriverId driver in drivers)
        {
            AddDriverState(toUpdate, driver, mode);
        }
    }

    /// <summary>
    /// Note that one driver needs to be put into a given state
    /// </summary>
    /// <param name="toUpdate">List being built</param>
    /// <param name="driver">The driver, or null if the drive has none assigned</param>
    /// <param name="mode">Driver state to apply</param>
    /// <remarks>
    /// The idle percentage that rides alongside the state belongs to the idle state alone, which is
    /// the one state M17 and M18 never ask for, so it is always zero here
    /// (CanInterface.cpp:988-1017)
    /// </remarks>
    private static void AddDriverState(List<RemoteDrivers.DriverValue<(ushort, ushort)>> toUpdate, DriverId? driver,
                                       ushort mode)
    {
        if (driver is not null)
        {
            toUpdate.Add(new RemoteDrivers.DriverValue<(ushort, ushort)>(driver, (mode, 0)));
        }
    }

    /// <summary>
    /// Note that every driver of an axis needs its steps per mm and microstepping sent to it
    /// </summary>
    /// <param name="toUpdate">List being built</param>
    /// <param name="drivers">The axis' drivers</param>
    /// <param name="stepsPerMm">Steps per mm of the axis</param>
    /// <param name="microstepping">Microstepping of the axis</param>
    private static void AddDrivers(List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate, IEnumerable<DriverId> drivers,
                                   float stepsPerMm, Microstepping microstepping)
    {
        foreach (DriverId driver in drivers)
        {
            AddDriver(toUpdate, driver, stepsPerMm, microstepping);
        }
    }

    /// <summary>
    /// Note that one driver needs its steps per mm and microstepping sent to it
    /// </summary>
    /// <param name="toUpdate">List being built</param>
    /// <param name="driver">The driver, or null if the drive has none assigned</param>
    /// <param name="stepsPerMm">Steps per mm of the drive</param>
    /// <param name="microstepping">Microstepping of the drive</param>
    private static void AddDriver(List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate, DriverId? driver,
                                  float stepsPerMm, Microstepping microstepping)
    {
        if (driver is not null)
        {
            toUpdate.Add(new RemoteDrivers.DriverValue<(float, int, bool)>(
                driver, (stepsPerMm, microstepping.Value, microstepping.Interpolated)));
        }
    }

    /// <summary>
    /// Run a code that writes per-driver settings into the object model, then bring the planner and the
    /// boards up to what it wrote, whether it ran to the end or was refused part way
    /// </summary>
    /// <param name="apply">Reads the code and writes the model. Returns the code's reply if it wrote
    /// nothing, such as a report or a refusal, or null once it has written what the boards are to be sent</param>
    /// <param name="send">Sends the boards what <paramref name="apply"/> wrote, and says what they made of it</param>
    /// <param name="reconfigure">Whether the planner holds the settings too, and has to be told of them first</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware applies each drive as it reads it, so a value refused late in the line leaves the
    /// drives before it applied. Those stand here too, and are sent like the rest, so that the object
    /// model, the planner and the boards agree; the refusal is passed on afterwards, carrying anything
    /// the boards said
    /// </remarks>
    private async ValueTask<Message> ApplyThenSendAsync(Func<ValueTask<Message?>> apply, Func<CancellationToken, ValueTask<Message>> send,
                                                        bool reconfigure, CancellationToken cancellationToken)
    {
        Message? reply;
        try
        {
            reply = await apply();
        }
        catch (Exception e) when (e is GCodeException or MissingParameterException or InvalidParameterTypeException)
        {
            Message sent = await ReconfigureThenSendAsync(send, reconfigure, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(sent.Content))
            {
                throw new GCodeException(e.Message + "\n" + sent.Content, (e as GCodeException)?.Column ?? CodeParameter.NoColumn);
            }
            throw;
        }

        return reply ?? await ReconfigureThenSendAsync(send, reconfigure, cancellationToken);
    }

    /// <summary>
    /// Bring the planner and then the boards up to what a code wrote, sending nothing if the planner refuses it
    /// </summary>
    /// <param name="send">Sends the boards what the code wrote, and says what they made of it</param>
    /// <param name="reconfigure">Whether the planner holds the settings too, and has to be told of them first</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said, or why the planner refused</returns>
    private async ValueTask<Message> ReconfigureThenSendAsync(Func<CancellationToken, ValueTask<Message>> send, bool reconfigure,
                                                              CancellationToken cancellationToken)
    {
        if (reconfigure && !await planner.ReconfigureAsync(cancellationToken))
        {
            return MotionConfigRejected;
        }
        return await send(cancellationToken);
    }

    /// <summary>
    /// Send the steps per mm and microstepping of the given drivers to the boards that carry them
    /// </summary>
    /// <param name="toUpdate">Drivers and their settings</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result, carrying anything the boards objected to</returns>
    private async ValueTask<Message> UpdateRemoteDriversAsync(List<RemoteDrivers.DriverValue<(float, int, bool)>> toUpdate,
                                                              CancellationToken cancellationToken)
    {
        if (toUpdate.Count == 0)
        {
            return new Message();
        }

        return (await RemoteDrivers.SetStepsPerMmAndMicrosteppingAsync(linkInterface, toUpdate, cancellationToken)).ToMessage();
    }

    /// <summary>
    /// Describe a microstepping setting the way RepRapFirmware reports it
    /// </summary>
    /// <param name="microstepping">The setting</param>
    /// <returns>The description</returns>
    private static string Describe(Microstepping microstepping)
        => microstepping.Interpolated ? $"{microstepping.Value}(on)" : microstepping.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Build the report these codes produce when given no values to set
    /// </summary>
    /// <param name="move">The move subsystem</param>
    /// <param name="prefix">Text the report opens with</param>
    /// <param name="describeAxis">Renders one axis' value</param>
    /// <param name="describeExtruder">Renders one extruder's value</param>
    /// <param name="axisSeparator">What comes between an axis letter and its value</param>
    /// <param name="extruderHeader">What introduces the extruder values</param>
    /// <param name="firstExtruderSeparator">What comes between the header and the first extruder value</param>
    /// <returns>The report</returns>
    /// <remarks>
    /// The shape is RepRapFirmware's and is kept exactly, down to where the colons and spaces fall:
    /// M92, M201, M203 and M566 report "... E: 420.000:420.000" while M350 and M906 report
    /// "... E:16(on):16(on)". Existing macros and user interfaces parse these strings
    /// </remarks>
    private static string ReportPerDrive(Move move, string prefix, Func<Axis, string> describeAxis, Func<Extruder, string> describeExtruder,
                                         string axisSeparator = ": ", string extruderHeader = "E:", string firstExtruderSeparator = " ")
    {
        StringBuilder builder = new(prefix);
        foreach (Axis axis in move.Axes)
        {
            builder.Append(axis.Letter).Append(axisSeparator).Append(describeAxis(axis)).Append(", ");
        }

        builder.Append(extruderHeader);
        string separator = firstExtruderSeparator;
        foreach (Extruder extruder in move.Extruders)
        {
            builder.Append(separator).Append(describeExtruder(extruder));
            separator = ":";
        }
        return builder.ToString();
    }

    /// <summary>
    /// Report which drivers each axis and extruder is mapped to (M584 with no parameters)
    /// </summary>
    /// <param name="move">The move subsystem</param>
    /// <returns>The report</returns>
    private static string ReportDriveMapping(Move move)
    {
        StringBuilder builder = new("Driver assignments:");
        bool printed = false;
        foreach (Axis axis in move.Axes)
        {
            // The kind of axis comes before its drivers, so a machine built with R or S can be told
            // from one that took the default its letter implies
            builder.Append(' ');
            if (axis.Rotational)
            {
                builder.Append("(r)");
            }
            if (axis.ContinuousRotation)
            {
                builder.Append("(c)");
            }

            // The letter introduces the drivers and a colon separates them, so an axis with no drivers
            // at all prints nothing but the space and its markers
            if (axis.Drivers.Count > 0)
            {
                printed = true;
                builder.Append(axis.Letter).Append(string.Join(':', axis.Drivers));
            }
        }

        // Extruders are one group after the axes, and a machine with none has no group at all rather
        // than an empty one. They do not count towards whether anything was printed: RepRapFirmware
        // sets that flag from the axis drivers alone (GCodes3.cpp:629), so a machine with an extruder
        // and no axis driver still reports "none" 
        if (move.Extruders.Count > 0)
        {
            builder.Append(' ');
            builder.Append('E')
                   .Append(string.Join(':', move.Extruders.Select(extruder => extruder.Driver?.ToString() ?? "none")));
        }

        if (!printed)
        {
            builder.Append(" none");
        }

        int visible = move.Axes.Count(axis => axis.Visible);
        builder.Append(", ").Append(visible).Append(" axes visible");
        return builder.ToString();
    }

    #endregion
}
