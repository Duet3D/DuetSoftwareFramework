using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
using DuetControlServer.Utility;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// Probing: driving the nozzle at the bed until the probe triggers, and what is done with the result
/// </summary>
/// <remarks>
/// <para>
/// A probing move is a homing move that stops on a probe instead of an endstop, so the mechanism is
/// the same: the controller watches the input and cuts the move short, and the
/// engine corrects the position for the latency of the report.
/// </para>
/// <para>
/// What is around it is the tapping loop, RepRapFirmware's <c>probingAtPoint</c> and <c>gridProbing</c>
/// states (GCodes4.cpp). A probe does not give the same answer twice, so it taps until two consecutive
/// readings agree within the configured tolerance (<see cref="ProbeTaps"/>), lifting after each tap
/// </para>
/// </remarks>
internal sealed partial class GCodeHandler
{
    /// <summary>Seconds in a minute, to convert the probe's travel speed from mm/min</summary>
    private const float MinuteInSeconds = 60.0f;

    /// <summary>
    /// How many lengths of the Z axis a dive on an unhomed Z goes, RepRapFirmware's homing move distance
    /// </summary>
    private const float UnhomedDiveFactor = 1.1f;

    /// <summary>A G30 P Z at or below this asks for the point to be probed, RepRapFirmware's <c>SILLY_Z_VALUE</c></summary>
    private const float SillyZValue = -9999.0f;

    /// <summary>What G30 without P does with what it measured, as its S parameter selects (<see cref="G30Action"/>)</summary>
    /// <remarks>
    /// With P, S is instead the number of factors to calibrate from the points, 0 for as many as there are points,
    /// except for these values
    /// </remarks>
    private const int ReportProbePoints = -1, SetZDatumAtPoint = 1, NoPointAction = -4;

    /// <summary>
    /// G30: probe the bed
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's <c>GCodes2.cpp</c> case 30 and <c>ExecuteG30</c> (GCodes6.cpp). Without P the head
    /// probes where it is, and S selects what is done with the height (<see cref="G30Action"/>). With P it
    /// records a bed probe point for G32, probing it unless Z gives its height, and S says what to do once the
    /// points are complete: −1 reports them, 1 sets the Z datum from the point, 0 and above calibrate that many
    /// factors and below −1 does nothing more
    /// </remarks>
    private async ValueTask<Message> HandleProbeAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (!await AxesHomedForProbingAsync(cancellationToken))
        {
            return new Message(MessageType.Error, "Insufficient axes homed for bed probing");
        }

        // RepRapFirmware takes any S without P outside G30Action as setting the Z datum (rrf-differences.md section 6.1)
        bool hasPoint = code.HasParameter('P');
        G30Action action = G30Action.SetZDatum;
        int pointS = NoPointAction;
        if (hasPoint)
        {
            pointS = code.GetInt('S', defaultValue: NoPointAction);
        }
        else if (code.TryGetEnum('S', out G30Action given))
        {
            action = given;
        }

        // RepRapFirmware checks for a tool whether or not P is given
        if (hasPoint ? pointS == (int)G30Action.SetToolOffset : action == G30Action.SetToolOffset)
        {
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                if (toolManager.Current is null)
                {
                    return new Message(MessageType.Error, "G30 S-2 commanded with no tool selected");
                }
            }
        }
        float heightOffset = code.GetFloat('H', defaultValue: 0.0f);

        int probeNumber = code.GetInt('K', defaultValue: 0);
        if (probeNumber < 0 || probeNumber >= RemoteProbes.MaxProbes)
        {
            return new Message(MessageType.Error, $"Z probe number out of range (0..{RemoteProbes.MaxProbes - 1})");
        }
        ProbeSettings settings = await ReadProbeSettingsAsync(probeNumber, cancellationToken);
        if (settings.Refusal is not null)
        {
            return new Message(MessageType.Error, settings.Refusal);
        }

        int pointIndex = -1;
        if (code.TryGetInt('P', out int index))
        {
            if (index < 0 || index >= ProbePointSet.MaxProbePoints)
            {
                return new Message(MessageType.Error, "probe point index out of range");
            }
            pointIndex = index;

            if (await SetProbePointAsync(code, pointIndex, settings, cancellationToken))
            {
                // Z gave the point's height, so there is nothing to probe
                return pointS >= ReportProbePoints ? FinishedBedProbing(pointS) : new Message();
            }
        }

        // Every height G30 measures is measured against the bed itself (rrf-differences.md section 5.2)
        if (bedCompensation.IsActive)
        {
            return new Message(MessageType.Error, "Height map is loaded, disable it with G29 S2 before probing");
        }
        if (settings.ProbingRefusal is not null)
        {
            return new Message(MessageType.Error, settings.ProbingRefusal);
        }

        PointProbe point = new(IsGrid: false, SetsDatum: pointIndex < 0 && action == G30Action.SetZDatum,
                               HeightOffset: heightOffset, PointIndex: pointIndex);

        // A BLTouch is deployed before every tap instead
        if (!settings.IsBLTouch)
        {
            await DeployProbeAsync(code, probeNumber, cancellationToken);
        }

        bool retract = true;
        try
        {
            // A G30 P point never starts with a fast tap (RRF's probingAtPoint1). Otherwise the fast tap depends on where
            // the head is once the deploy macro, which may move it, has run
            ProbeTaps taps = new(settings.MaxTaps, settings.Tolerance,
                                 pointIndex < 0 && settings.FastThenSlow && await FastTapNeededAsync(settings, cancellationToken),
                                 heightOffset);

            if (pointIndex >= 0)
            {
                await MoveToProbePointAsync(pointIndex, settings, cancellationToken);
            }

            (PointOutcome outcome, string? error, float triggerHeight) =
                await ProbeAtPointAsync(code, probeNumber, settings, taps, point, cancellationToken);
            settings = settings with { TriggerHeight = triggerHeight };
            if (outcome == PointOutcome.Abandoned)
            {
                return new Message(MessageType.Error, error!);
            }

            // A BLTouch was retracted after its last tap
            retract = !settings.IsBLTouch;
            if (pointIndex < 0 && action != G30Action.SetZDatum)
            {
                // Nothing is applied after a tap that did not trigger or from readings that never agreed (decision 39)
                if (error is not null)
                {
                    return new Message(MessageType.Error, error);
                }
                return await ApplyReadingAsync(probeNumber, action, settings.TriggerHeight + taps.HeightError, settings,
                                               cancellationToken);
            }

            await AcceptPointAsync(pointIndex, taps, settings, cancellationToken);
            if (pointIndex >= 0)
            {
                Message result = await FinishProbePointAsync(pointS, taps, settings, cancellationToken);
                if (error is null)
                {
                    return result;
                }
            }
            return error is not null ? new Message(MessageType.Error, error) : new Message();
        }
        finally
        {
            // However the probe ended, it has to come back up: leaving it deployed would have the
            // next travel move drag it across the bed
            if (retract)
            {
                await RetractProbeAsync(code, probeNumber, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Whether the axes the kinematics need homed before the bed can be probed are
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if they are</returns>
    /// <remarks>RepRapFirmware's <c>AxesToHomeBeforeProbing</c> check in GCodes2.cpp case 30</remarks>
    private async ValueTask<bool> AxesHomedForProbingAsync(CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            uint mustBeHomed = planner.Parameters.Geometry.AxesToHomeBeforeProbing;
            for (int axis = 0; axis < model.Move.Axes.Count && axis < MotionLimits.MaxAxes; axis++)
            {
                if ((mustBeHomed & (1u << axis)) != 0 && !model.Move.Axes[axis].Homed)
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Whether fast-then-slow probing needs its fast tap to find the bed: only when Z is not homed or the head
    /// starts above where the slow taps start, since otherwise the slow tap's dive reaches as far
    /// </summary>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if the fast tap is to be made</returns>
    /// <remarks>RepRapFirmware makes the fast tap whatever the head's height (rrf-differences.md section 5.2)</remarks>
    private async ValueTask<bool> FastTapNeededAsync(ProbeSettings settings, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        using (planner.Lock())
        {
            return !model.Move.Axes[settings.ZAxis].Homed ||
                   planner.Builder.StartCoordinates[settings.ZAxis] > settings.StartingHeight(firstTap: false);
        }
    }

    /// <summary>
    /// Record where a G30 P point is, and its height if Z gives one
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="pointIndex">The point</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if Z gave the height, so the point is not to be probed</returns>
    /// <remarks>
    /// RepRapFirmware's <c>ExecuteG30</c>. X and Y default to where the head is, which is where the probe is
    /// once its offset is added, unless the height is given: then nothing moves, and the point is the head's
    /// </remarks>
    private async ValueTask<bool> SetProbePointAsync(Commands.Code code, int pointIndex, ProbeSettings settings,
                                                     CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        using (planner.Lock())
        {
            float[] user = planner.State.CurrentUserPosition;
            float z = code.TryGetFloat('Z', out float givenZ) ? givenZ : user[settings.ZAxis];
            bool probing = z <= SillyZValue;
            float x = code.TryGetFloat('X', out float givenX)
                ? givenX
                : settings.XAxis < 0 ? 0.0f : user[settings.XAxis] + (probing ? settings.XOffset : 0.0f);
            float y = code.TryGetFloat('Y', out float givenY)
                ? givenY
                : settings.YAxis < 0 ? 0.0f : user[settings.YAxis] + (probing ? settings.YOffset : 0.0f);

            probePoints.SetXy(pointIndex, x, y);
            if (!probing)
            {
                probePoints.SetZ(pointIndex, z, wasXyCorrected: false, wasError: false);
            }
            return !probing;
        }
    }

    /// <summary>
    /// Move the head so that the probe is over a G30 P point, at the height a tap starts from
    /// </summary>
    /// <param name="pointIndex">The point</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    /// <remarks>RepRapFirmware's <c>probingAtPoint0</c> and <c>probingAtPoint1</c>: up first, then across</remarks>
    private async ValueTask MoveToProbePointAsync(int pointIndex, ProbeSettings settings, CancellationToken cancellationToken)
    {
        await MoveToZAsync(settings.ZAxis, settings.StartingHeight(firstTap: true), settings.TravelSpeed,
                           checkProbe: false, settings.ProbeNumber, [], cancellationToken);
        await MoveToPointAsync(settings.XAxis, probePoints.GetX(pointIndex) - settings.XOffset,
                               settings.YAxis, probePoints.GetY(pointIndex) - settings.YOffset,
                               settings, cancellationToken);
    }

    /// <summary>
    /// Report the G30 P points or calibrate from them
    /// </summary>
    /// <param name="sValue">The S parameter: −1 to report, otherwise the number of factors to calibrate, 0 for all</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Move::FinishedBedProbing</c>. The heights are cleared afterwards, so the next set
    /// of points starts afresh
    /// </remarks>
    private Message FinishedBedProbing(int sValue)
    {
        int numPoints = probePoints.NumberOfProbePoints();
        Message result;
        if (sValue < 0)
        {
            result = new Message(MessageType.Success, probePoints.ReportProbeHeights(numPoints));
        }
        else if (numPoints < sValue)
        {
            result = new Message(MessageType.Error,
                $"Bed calibration : {sValue} factor calibration requested but only {numPoints} points provided");
        }
        else if (!probePoints.GoodProbePoints(numPoints))
        {
            result = new Message(MessageType.Error, "Compensation or calibration cancelled due to probing errors");
        }
        else
        {
            // TODO auto-calibration: delta calibration (Kinematics::DoAutoCalibration) and leadscrew adjustment
            // (M671), which G32 brings; until then no kinematics supports it
            result = new Message(MessageType.Error, "This kinematics does not support auto-calibration");
        }
        probePoints.ClearProbeHeights();
        return result;
    }

    /// <summary>
    /// What a probing move needs to know about the probe, read once so the loop does not keep taking
    /// the object model lock
    /// </summary>
    /// <param name="Refusal">Why the probe cannot be used at all, or null if it can; see also <see cref="ProbingRefusal"/></param>
    /// <param name="ProbeNumber">Probe number</param>
    /// <param name="ZAxis">Index of the Z axis</param>
    /// <param name="XAxis">Index of the X axis, or −1</param>
    /// <param name="YAxis">Index of the Y axis, or −1</param>
    /// <param name="XOffset">The probe's X offset from the nozzle</param>
    /// <param name="YOffset">The probe's Y offset from the nozzle</param>
    /// <param name="DiveHeights">How far above the trigger height each tap starts</param>
    /// <param name="Speeds">Probing speed of the fast tap and of the rest, mm/s</param>
    /// <param name="TravelSpeed">Speed of the moves between taps, mm/s</param>
    /// <param name="MaxTaps">Most taps to make before giving up on agreement</param>
    /// <param name="Tolerance">How closely two taps have to agree, mm</param>
    /// <param name="TriggerHeight">Where the probe triggers relative to the nozzle, mm</param>
    /// <param name="RecoveryTime">How long to wait before each tap, seconds</param>
    /// <param name="ZMin">Lowest the Z axis may be driven to</param>
    /// <param name="ZLength">Length of the Z axis, from its minimum to its maximum</param>
    /// <param name="Type">The probe's type</param>
    /// <param name="DisablesHeaters">Whether the heaters are suspended while it probes (M558 B1)</param>
    private readonly record struct ProbeSettings(
        string? Refusal, int ProbeNumber = 0, int ZAxis = 0, int XAxis = -1, int YAxis = -1,
        float XOffset = 0.0f, float YOffset = 0.0f, float[]? DiveHeights = null, float[]? Speeds = null,
        float TravelSpeed = 0.0f, int MaxTaps = 1, float Tolerance = 0.0f, float TriggerHeight = 0.0f,
        float RecoveryTime = 0.0f, float ZMin = 0.0f, float ZLength = 0.0f, ProbeType Type = ProbeType.None,
        bool DisablesHeaters = false)
    {
        /// <summary>
        /// Whether the probe is the drivers of Z stalling rather than an input on a pin, which is what
        /// decides whether the drivers have to be armed before each tap
        /// </summary>
        public bool IsStallProbe => Type == ProbeType.ZMotorStall;

        /// <summary>Whether the probe is a BLTouch, which is deployed and retracted around every tap</summary>
        public bool IsBLTouch => Type == ProbeType.BLTouch;

        /// <summary>Why the probe cannot probe, or null if it can</summary>
        /// <remarks>
        /// TODO manual probing (RRF's DoManualBedProbe): a "Manual bed probing" message box with Z jog controls,
        /// which needs M291/M292, and the channel's movement lock suspended while the user jogs Z from another
        /// channel (RRF's UnlockAll in probingAtPoint3)
        /// </remarks>
        public string? ProbingRefusal => Type == ProbeType.None ? $"Z probe {ProbeNumber} cannot stop a move" : null;

        /// <summary>Whether an uncounted fast tap comes first, RepRapFirmware's <c>ZProbe::FastThenSlowProbing</c></summary>
        public bool FastThenSlow => Speeds![1] < Speeds[0];

        /// <summary>Where the head lifts to after a tap, RepRapFirmware's <c>ZProbe::GetStartingHeight</c></summary>
        public float StartingHeight(bool firstTap, float previousHeightError = 0.0f)
            => ProbeTaps.StartingHeight(DiveHeights!, TriggerHeight, firstTap, previousHeightError);

        /// <summary>The dive height of a tap, RepRapFirmware's <c>ZProbe::GetDiveHeight</c></summary>
        public float DiveHeight(int tapsDone) => DiveHeights![(FastThenSlow ? tapsDone + 1 : tapsDone) < 1 ? 0 : 1];
    }

    /// <summary>
    /// Read what a probing move needs to know
    /// </summary>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The settings, or a refusal</returns>
    private async ValueTask<ProbeSettings> ReadProbeSettingsAsync(int probeNumber, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Probe? probe = probeNumber < model.Sensors.Probes.Count ? model.Sensors.Probes[probeNumber] : null;
            if (probe is null)
            {
                return new ProbeSettings($"Z probe {probeNumber} not found");
            }

            int zAxis = AxisIndices.IndexOf(model.Move, 'Z');
            if (zAxis < 0)
            {
                return new ProbeSettings(AxisIndices.NoAxisMessage("Z"));
            }
            int xAxis = AxisIndices.IndexOf(model.Move, 'X'), yAxis = AxisIndices.IndexOf(model.Move, 'Y');

            return new ProbeSettings(
                null, probeNumber, zAxis, xAxis, yAxis,
                xAxis >= 0 && xAxis < probe.Offsets.Count ? probe.Offsets[xAxis] : 0.0f,
                yAxis >= 0 && yAxis < probe.Offsets.Count ? probe.Offsets[yAxis] : 0.0f,
                [probe.DiveHeights[0], probe.DiveHeights.Count > 1 ? probe.DiveHeights[1] : probe.DiveHeights[0]],
                [probe.Speeds[0], probe.Speeds.Count > 1 ? probe.Speeds[1] : probe.Speeds[0]],
                probe.TravelSpeed / MinuteInSeconds,
                Math.Max(1, probe.MaxProbeCount),
                probe.Tolerance,
                CompensatedTriggerHeight(probe),
                probe.RecoveryTime,
                model.Move.Axes[zAxis].Min,
                model.Move.Axes[zAxis].Max - model.Move.Axes[zAxis].Min,
                probe.Type,
                probe.DisablesHeaters);
        }
    }

    /// <summary>
    /// The probe's trigger height corrected for the temperature of its sensor (G31 H, T and S). The caller holds the
    /// object model lock
    /// </summary>
    /// <param name="probe">The probe</param>
    /// <returns>The trigger height</returns>
    /// <remarks>
    /// RepRapFirmware's <c>ZProbe::GetTriggerHeightCompensation</c>: no correction unless the sensor has a valid reading
    /// </remarks>
    private float CompensatedTriggerHeight(Probe probe)
    {
        if (probe.Sensor is int sensor && sensorManager.TryGetTemperature(sensor, out float temperature))
        {
            float dt = temperature - probe.CalibrationTemperature;
            return probe.TriggerHeight + (dt * probe.TemperatureCoefficients[0]) + (dt * dt * probe.TemperatureCoefficients[1]);
        }
        return probe.TriggerHeight;
    }

    /// <summary>
    /// What the taps at a point are for
    /// </summary>
    /// <param name="IsGrid">Whether the point is a G29 grid point, whose dive is measured from Z0 and which stops at a tap that does not trigger</param>
    /// <param name="SetsDatum">Whether the first tap sets the Z datum (G30 without P or S)</param>
    /// <param name="HeightOffset">G30 H, taken off every stopped height the probe records</param>
    /// <param name="PointIndex">The G30 P point, or −1</param>
    private readonly record struct PointProbe(bool IsGrid, bool SetsDatum, float HeightOffset, int PointIndex)
    {
        /// <summary>
        /// Whether the first tap that triggers is where the later taps lift and dive from (G30 without P), rather
        /// than the configured Z datum
        /// </summary>
        public bool FindsBed => !IsGrid && PointIndex < 0;
    }

    /// <summary>How the taps at a point ended</summary>
    private enum PointOutcome
    {
        /// <summary>The probe could not be used, so nothing after the taps is to be done</summary>
        Abandoned,

        /// <summary>The taps are enough and the head has lifted after the last</summary>
        Accepted
    }

    /// <summary>
    /// Tap at the point the head is over until the readings are accepted, lifting after each tap
    /// </summary>
    /// <param name="code">The code that asked for it, for the macros</param>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="taps">The taps at this point</param>
    /// <param name="point">What the taps are for</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>
    /// How the taps ended, the first error, which does not stop the taps unless they are abandoned, and the trigger
    /// height the last tap was measured with
    /// </returns>
    /// <remarks>
    /// RepRapFirmware's <c>probingAtPoint2a</c> to <c>probingAtPoint5</c> and <c>gridProbing2a</c> to
    /// <c>gridProbing5</c>. A BLTouch is deployed before each tap and retracted after it; the caller deploys
    /// any other probe first and retracts it afterwards, and retracts a BLTouch whose taps did not end in
    /// <see cref="PointOutcome.Accepted"/>. The trigger height is compensated for temperature again before each tap, as
    /// RepRapFirmware's <c>ZProbe::PrepareForUse</c> does when a probing move is set up
    /// </remarks>
    private async ValueTask<(PointOutcome Outcome, string? Error, float TriggerHeight)> ProbeAtPointAsync(
        Commands.Code code, int probeNumber, ProbeSettings settings, ProbeTaps taps, PointProbe point,
        CancellationToken cancellationToken)
    {
        string? error = null;
        while (true)
        {
            if (settings.IsBLTouch)
            {
                await DeployProbeAsync(code, probeNumber, cancellationToken);
            }

            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                settings = settings with { TriggerHeight = CompensatedTriggerHeight(model.Sensors.Probes[probeNumber]!) };
            }

            // DiveAsync resumes the heaters once it has started; until then, this does
            bool diving = false;
            try
            {
                if (settings.DisablesHeaters)
                {
                    await heatManager.SuspendAllAsync(true, cancellationToken);
                }
                if (settings.RecoveryTime > 0.0f)
                {
                    await Task.Delay(TimeSpan.FromSeconds(settings.RecoveryTime), timeProvider, cancellationToken);
                }

                // Only an input can be closed before the move starts. A stall is a driver's judgement
                // about a move that is running, so there is nothing for it to be already triggered by -
                // and the latch that answers for it describes the previous tap until this one clears it
                if (!settings.IsStallProbe &&
                    await IsProbeTriggeredAsync(probeNumber, settings.ZAxis, cancellationToken))
                {
                    if (point.PointIndex >= 0)
                    {
                        probePoints.SetZ(point.PointIndex, settings.DiveHeight(taps.TapsDone), wasXyCorrected: true, wasError: true);
                    }
                    return (PointOutcome.Abandoned, error ?? "Probe already triggered before probing move started", settings.TriggerHeight);
                }

                diving = true;
                if (!await DiveAsync(probeNumber, settings, point, taps, cancellationToken))
                {
                    return (PointOutcome.Abandoned, error ?? "Failed to arm the Z probe", settings.TriggerHeight);
                }
            }
            finally
            {
                if (!diving)
                {
                    await heatManager.SuspendAllAsync(false, CancellationToken.None);
                }
            }

            taps.Tapped();
            if (!await IsProbeTriggeredAsync(probeNumber, settings.ZAxis, cancellationToken))
            {
                error ??= "Probe was not triggered during probing move";
                taps.Failed();
                if (point.IsGrid)
                {
                    return (PointOutcome.Abandoned, error, settings.TriggerHeight);
                }
            }
            else
            {
                float stopped = await GetMachineZAsync(settings.ZAxis, cancellationToken);
                await RecordStoppedHeightAsync(probeNumber, stopped - point.HeightOffset, cancellationToken);
                taps.Triggered(stopped - settings.TriggerHeight);
            }

            if (point.FindsBed && taps.TapsDone <= 1 && !taps.HadProbingError)
            {
                if (point.SetsDatum)
                {
                    // The probe is trusted and the Z axis is not, so Z is redefined: the point the probe stopped at is
                    // the trigger height. Later taps measure their height error from this datum
                    await SetZDatumAsync(settings, _ => settings.TriggerHeight, homeZ: true, cancellationToken);
                    taps.DatumSet();
                }
                else
                {
                    // G30 S-1, S-2 and S-3 leave the datum alone but lift and dive from the bed as a plain G30 does
                    // (rrf-differences.md section 6.1)
                    taps.FoundBed(await GetMachineZAsync(settings.ZAxis, cancellationToken) - settings.TriggerHeight);
                }
            }

            if (settings.IsBLTouch)
            {
                await RetractProbeAsync(code, probeNumber, cancellationToken);
            }

            if (taps.CheckIfMoreTapsNeeded())
            {
                error ??= "Z probe readings not consistent";
            }

            // Back up before tapping again, or before whatever comes next
            await MoveToZAsync(settings.ZAxis, taps.LiftHeight(settings.DiveHeights!, settings.TriggerHeight),
                               settings.TravelSpeed, checkProbe: false, probeNumber, [], cancellationToken);

            if (taps.AcceptReading)
            {
                return (PointOutcome.Accepted, error, settings.TriggerHeight);
            }
            taps.NextTap();
        }
    }

    /// <summary>
    /// Make one probing move, with the probe's board, the drivers of a stall probe and the heaters looked
    /// after around it
    /// </summary>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="point">What the tap is for</param>
    /// <param name="taps">The taps at this point</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>False if the move could not be armed on the probe</returns>
    /// <exception cref="DuetAPI.GCodeException">The probe's board refused to watch it</exception>
    private async ValueTask<bool> DiveAsync(int probeNumber, ProbeSettings settings, PointProbe point, ProbeTaps taps,
                                            CancellationToken cancellationToken)
    {
        float speed = settings.Speeds![taps.SpeedIndex];
        EndstopArmingState arming = new();
        ProbeArming.ProbeMonitor probeMonitor = default;
        bool monitorArmed = false;
        try
        {
            // A stall probe has to have the drivers that move Z told what speed to expect, which is a
            // CAN round trip and so cannot happen while the move is being built
            IReadOnlyList<WatchedDriver> stallDrivers = settings.IsStallProbe
                ? await StallProbeDriversAsync(settings.ZAxis, speed, cancellationToken)
                : [];

            // The probe on a board is told the threshold to compare against and asked to report more
            // often, for the duration of the tap. A stall probe has no input, so this finds nothing to tell
            bool hasMonitor, zHomed;
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                Probe? probe = probeNumber < model.Sensors.Probes.Count ? model.Sensors.Probes[probeNumber] : null;
                hasMonitor = probe is not null && ProbeArming.TryCapture(probe, probeNumber, out probeMonitor);
                zHomed = model.Move.Axes[settings.ZAxis].Homed;
            }

            // A grid point's dive is measured from Z0. Otherwise an unhomed Z is probed as a homing move, far
            // enough to reach the bed from anywhere. Once a tap has found the bed, the next dive goes no further
            // below it than the second dive height (rrf-differences.md section 5.2)
            float target = MathF.Max(
                point.IsGrid
                    ? -settings.DiveHeight(-1) + settings.TriggerHeight
                    : zHomed
                        ? settings.ZMin - settings.DiveHeight(-1) + settings.TriggerHeight
                        : -UnhomedDiveFactor * settings.ZLength,
                taps.LowestDive(settings.DiveHeights!, settings.TriggerHeight));

            // A board that refuses to arm throws, so what comes back here is whatever it had to
            // say while arming anyway - the only sign the user gets that the probe may not be
            // watching for what they asked. It goes out as it is said rather than being collected,
            // as RepRapFirmware's RemoteZProbe::SetProbing does: a tap repeats until two readings
            // agree and a grid repeats the taps at every point, so holding it back would mean
            // saying nothing until the whole bed had been probed
            if (stallDrivers.Count > 0)
            {
                await eventLogger.LogOutputAsync(
                    await StallArming.ArmAsync(stallDrivers, arming, linkInterface, cancellationToken),
                    cancellationToken);
            }

            if (hasMonitor)
            {
                await eventLogger.LogOutputAsync(
                    await ProbeArming.StartAsync(probeMonitor, linkInterface, cancellationToken),
                    cancellationToken);
                monitorArmed = true;
            }

            return await MoveToZAsync(settings.ZAxis, target, speed, checkProbe: true, probeNumber, stallDrivers,
                                      cancellationToken);
        }
        finally
        {
            // However the tap ended. A driver left armed reports a stall during an ordinary move, a
            // probe left at the probing rate reports every change it sees for the rest of the job, and
            // RepRapFirmware resumes the heaters after every tap, suspended or not. A board that refused
            // to watch the probe is told nothing more
            await StallArming.ReleaseAsync(arming, linkInterface, logger, CancellationToken.None);
            await heatManager.SuspendAllAsync(false, CancellationToken.None);
            if (monitorArmed)
            {
                await ProbeArming.StopAsync(probeMonitor, linkInterface, logger, CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Run a probe's deploy macro, unless M401 has deployed it
    /// </summary>
    /// <param name="code">The code that asked for it</param>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async ValueTask DeployProbeAsync(Commands.Code code, int probeNumber, CancellationToken cancellationToken)
        => await ProbeMacros.RunAsync(model, macroRunner, code, probeNumber, ProbeMacros.Deploy, cancellationToken);

    /// <summary>
    /// Run a probe's retract macro, unless M401 has deployed it
    /// </summary>
    /// <param name="code">The code that asked for it</param>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async ValueTask RetractProbeAsync(Commands.Code code, int probeNumber, CancellationToken cancellationToken)
        => await ProbeMacros.RunAsync(model, macroRunner, code, probeNumber, ProbeMacros.Retract, cancellationToken);

    /// <summary>
    /// The drivers a motor stall probe watches, and how fast each will turn
    /// </summary>
    /// <param name="zAxis">Index of the Z axis</param>
    /// <param name="speed">Probing speed of this tap, mm/s</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The drivers</returns>
    /// <remarks>
    /// The same list a stall-homed Z would watch, from the same place, because it is the same
    /// question: which drivers have to turn for Z to move. On a delta that is all three towers
    /// </remarks>
    private async ValueTask<IReadOnlyList<WatchedDriver>> StallProbeDriversAsync(
        int zAxis, float speed, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            return EndstopPlanner.DriversMoving(model.Move, planner.Parameters.Geometry,
                                                planner.Parameters.SharedAxisCount(model.Move), zAxis,
                                                planner.Parameters.StepsPerMm, speed);
        }
    }

    /// <summary>
    /// Move the Z axis, optionally stopping on the probe
    /// </summary>
    /// <param name="zAxis">Index of the Z axis</param>
    /// <param name="target">Where to move to</param>
    /// <param name="speed">Speed in mm/s</param>
    /// <param name="checkProbe">Whether the move stops when the probe triggers</param>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="stallDrivers">The drivers a stall probe watches, empty for any other probe</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>False if the move could not be armed on the probe</returns>
    private async ValueTask<bool> MoveToZAsync(int zAxis, float target, float speed, bool checkProbe,
                                               int probeNumber, IReadOnlyList<WatchedDriver> stallDrivers,
                                               CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            MoveSubmitResult result;

            using (await model.AccessReadWriteAsync(cancellationToken))
            using (planner.Lock())
            {
                // Everything but Z stays where it is
                RawMove raw = moveInterpreter.StartGeneratedMove();
                raw.FeedRateMmPerSec = speed;
                raw.LinearAxesMentioned = true;
                raw.CheckEndstops = checkProbe;
                raw.ReduceAcceleration = checkProbe;
                raw.Coords[zAxis] = target;

                if (checkProbe)
                {
                    Probe probe = model.Sensors.Probes[probeNumber]!;

                    // Every driver of the move goes, which is what RepRapFirmware's ZProbe answers
                    // whatever the geometry: on a delta the effector only comes down because all
                    // three towers do, so stopping one would tip it.
                    //
                    // A motor stall probe has no input to watch, so what stops the move is the stall
                    // report from the boards carrying the drivers that move Z - the same handle a
                    // stall-homed axis stops on, armed by the caller before the move
                    bool armed = probe.Type == ProbeType.ZMotorStall
                        ? RemoteEndstops.TryGetStallStopInput(stallDrivers, raw.StopOnInput[0])
                        : RemoteProbes.TryGetStopInput(probe, probeNumber, StopAction.All, raw.StopOnInput[0]);
                    if (!armed)
                    {
                        return false;
                    }
                    raw.StopOnInput[0].Action = StopAction.All;

                    // What stopped the last probing move says nothing about this one. A switch probe
                    // is read from its own input so it does not need this; a stall probe has no
                    // input, and the latch is the only record that the move was stopped at all
                    planner.State.ArmEndstops();
                    for (int drive = 1; drive < raw.StopOnInput.Length; drive++)
                    {
                        raw.StopOnInput[drive].CopyFrom(raw.StopOnInput[0]);
                    }

                    // What stopped the last move that watched something says nothing about this one
                    moveInterpreter.ArmCorrection(raw);

                    debugFlags.Log(logger, MoveDebugFlag.PrintAllMoves,
                        $"Arming {MoveDebug.ProbeState(probe, probeNumber)} for a dive to {model.Move.Axes[zAxis].Letter}{target:F3}");
                }

                result = QueueProbingMove(raw);
            }

            switch (result)
            {
                case MoveSubmitResult.Queued:
                case MoveSubmitResult.NoMovement:
                    // A probing move is an endstop move armed on a probe handle, so it is waited for
                    // the same way: standstill, and then the wind-back the boards are doing on their
                    // own. RepRapFirmware uses the same WaitForEndstopOrProbingMoveToFinish for both
                    await WaitForSpecialMoveToFinishAsync(checkProbe, cancellationToken);
                    if (checkProbe)
                    {
                        // The move stopped short, so this side's idea of where Z is comes from the
                        // engine rather than from what was commanded
                        using (await model.AccessReadWriteAsync(cancellationToken))
                        {
                            using (planner.Lock())
                            {
                                // Under the planner lock, which is what a stop report takes before it
                                // records anything: what arrives after this belongs to a move whose
                                // height has already been read off, and applying it would move Z
                                // under the tap that has just been measured
                                endstopCorrection.ConcludeMove();

                                planner.ResyncFromEngine();
                                RedefineMachinePosition(zAxis, planner.Builder.StartCoordinates[zAxis]);
                                debugFlags.Log(logger, MoveDebugFlag.PrintAllMoves,
                                    $"Probing move ended with {model.Move.Axes[zAxis].Letter} at {planner.Builder.StartCoordinates[zAxis]:F3}");
                            }
                        }
                    }
                    return true;

                case MoveSubmitResult.Rejected:
                    return false;

                default:
                    await Task.Delay(MovePlanner.RingFullRetryDelay, timeProvider, cancellationToken);
                    break;
            }
        }
        return false;
    }

    /// <summary>Whether a probe is currently reading above its threshold</summary>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if it is triggered</returns>
    private async ValueTask<bool> IsProbeTriggeredAsync(int probeNumber, int zAxis,
                                                        CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Probe probe = model.Sensors.Probes[probeNumber]!;
            if (probe.Type != ProbeType.ZMotorStall)
            {
                return probe.Value.Count > 0 && probe.Value[0] >= probe.Threshold;
            }

            // A stall has no reading to compare: nothing writes sensors.probes[].value for it,
            // because a driver reporting a stall is not an input on a pin. What says it triggered is
            // that the move was stopped, which is what the latch records - and it is cleared before
            // each tap, so it can only mean this one.
            //
            // RepRapFirmware answers the same question from the live stalled-driver bitmap of its
            // local drivers. There are none here, which is why its own motor stall probe cannot work
            // on this architecture at all
            using (planner.Lock())
            {
                return zAxis >= 0 && zAxis < MotionLimits.MaxAxes &&
                       (planner.State.EndstopsTriggered & (1u << zAxis)) != 0;
            }
        }
    }

    /// <summary>Where the Z axis is now, in machine coordinates</summary>
    /// <param name="zAxis">Index of the Z axis</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The position</returns>
    private async ValueTask<float> GetMachineZAsync(int zAxis, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            // An axis with no position at all cannot have been probed, but the caller only reaches
            // here after a probing move, which sets one
            return model.Move.Axes[zAxis].MachinePosition ?? 0.0f;
        }
    }

    /// <summary>Publish where the probe last stopped, which is what a client shows after G30 S-1</summary>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="height">The height</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async ValueTask RecordStoppedHeightAsync(int probeNumber, float height, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            model.Sensors.Probes[probeNumber]!.LastStopHeight = height;
        }
    }

    /// <summary>
    /// Move the Z datum so that the bed where the probe is reads as zero
    /// </summary>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="machineZ">Z's new machine position, given the one it has</param>
    /// <param name="homeZ">Whether Z is homed by this</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    /// <remarks>
    /// RepRapFirmware's <c>SetNewPositionOfOwnedAxes</c> after a G30 tap. Its <c>Move::SetZeroHeightError</c> has
    /// nothing to do here, because G30 refuses to probe with a height map loaded (rrf-differences.md section 5.2)
    /// </remarks>
    private async ValueTask SetZDatumAsync(ProbeSettings settings, Func<float, float> machineZ, bool homeZ,
                                           CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            using (planner.Lock())
            {
                RedefineMachinePosition(settings.ZAxis, machineZ(planner.Builder.StartCoordinates[settings.ZAxis]));
            }
            if (homeZ)
            {
                model.Move.Axes[settings.ZAxis].Homed = true;
                homing.ProbeSetZDatum();
            }
        }
    }

    /// <summary>
    /// Use the accepted reading of a point: record a G30 P point's height error, or take the height error off Z
    /// </summary>
    /// <param name="pointIndex">The G30 P point, or −1</param>
    /// <param name="taps">The taps at the point</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    /// <remarks>RepRapFirmware's <c>probingAtPoint5</c></remarks>
    private async ValueTask AcceptPointAsync(int pointIndex, ProbeTaps taps, ProbeSettings settings,
                                             CancellationToken cancellationToken)
    {
        if (pointIndex >= 0)
        {
            probePoints.SetZ(pointIndex, taps.HeightError, wasXyCorrected: true, taps.HadProbingError);
        }
        else
        {
            await SetZDatumAsync(settings, z => z - taps.HeightError, homeZ: false, cancellationToken);
        }
    }

    /// <summary>
    /// What G30 P does once the point has been probed: S1 sets the Z datum from it, S−1 reports the points and
    /// S0 and above calibrate from them
    /// </summary>
    /// <param name="sValue">The S parameter</param>
    /// <param name="taps">The taps at the point</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>RepRapFirmware's <c>probingAtPoint6</c></remarks>
    private async ValueTask<Message> FinishProbePointAsync(int sValue, ProbeTaps taps, ProbeSettings settings,
                                                           CancellationToken cancellationToken)
    {
        if (sValue == SetZDatumAtPoint)
        {
            await SetZDatumAsync(settings, z => z - taps.HeightError, homeZ: false, cancellationToken);
            return new Message();
        }
        // TODO once auto-calibration exists: a calibration that succeeds sets the Z datum, marks it set by probing
        // (homing.ProbeSetZDatum, RRF's zDatumSetByProbing) and brings the user position into step with whatever it changed
        // (RRF's UpdateUserPositionFromMachinePosition)
        return sValue >= ReportProbePoints ? FinishedBedProbing(sValue) : new Message();
    }

    /// <summary>
    /// Do what G30 S-1, S-2 or S-3 asked for with the height their taps accepted
    /// </summary>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="action">What S asked for</param>
    /// <param name="stoppedHeight">Where the probe stopped, the mean of the accepted taps</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's <c>probingAtPoint7</c>, which it reaches after one tap; DSF taps for S-1, S-2 and S-3 as for
    /// every G30 (rrf-differences.md section 6.1). Only reached when every tap triggered and the readings agreed
    /// </remarks>
    private async ValueTask<Message> ApplyReadingAsync(int probeNumber, G30Action action, float stoppedHeight, ProbeSettings settings,
                                                       CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Probe probe = model.Sensors.Probes[probeNumber]!;
            probe.LastStopHeight = stoppedHeight;
            switch (action)
            {
                case G30Action.SetTriggerHeight:
                    // The Z axis is trusted and the probe is not, so the probe takes the height the axis
                    // says it stopped at. This is how a probe is calibrated against a homed machine
                    probe.TriggerHeight = stoppedHeight;
                    if (settings.ZAxis < probe.Offsets.Count)
                    {
                        probe.Offsets[settings.ZAxis] = -stoppedHeight;
                    }
                    return new Message(MessageType.Success,
                        string.Create(CultureInfo.InvariantCulture, $"Z probe trigger height set to {stoppedHeight:F3} mm"));

                case G30Action.SetToolOffset:
                    if (toolManager.Current is not Tool tool)
                    {
                        return new Message(MessageType.Error, "Tool was deselected during G30 S-2 command");
                    }
                    using (planner.Lock())
                    {
                        while (tool.Offsets.Count <= settings.ZAxis)
                        {
                            tool.Offsets.Add(0.0f);
                        }
                        tool.Offsets[settings.ZAxis] = settings.TriggerHeight - stoppedHeight;
                        tool.OffsetsProbed |= 1 << settings.ZAxis;
                        moveInterpreter.SyncInterpreterToCoords();
                        planner.PublishCommittedPosition();
                    }
                    return new Message();

                default:
                    return new Message(MessageType.Success,
                        string.Create(CultureInfo.InvariantCulture, $"Stopped at height {stoppedHeight:F3} mm"));
            }
        }
    }

    /// <summary>
    /// G29: probe the grid and build a height map
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// S selects what to do, as <see cref="G29Action"/> lists. Without S, RepRapFirmware runs
    /// <c>mesh.g</c> if the machine has one, so that a bed that needs preparing before it is probed
    /// can say so; only if there is no such file does it probe directly
    /// </remarks>
    private async ValueTask<Message> HandleProbeGridAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (!code.TryGetEnum('S', out G29Action action))
        {
            if (await macroRunner.TryRunAsync(code.Channel, MeshMacro, code, cancellationToken: cancellationToken))
            {
                return new Message();
            }
            action = G29Action.ProbeGrid;
        }

        // TODO S1, S3 and S4 are temporary errors: handle these cases
        return action switch
        {
            G29Action.ProbeGrid => await ProbeGridAsync(code, cancellationToken),
            G29Action.LoadHeightMap => new Message(MessageType.Error, "Use M375 to load a height map"),
            G29Action.ClearHeightMap => await ClearHeightMapAsync(cancellationToken),
            G29Action.SaveHeightMap => new Message(MessageType.Error, "Use M374 to save the height map"),
            _ => new Message(MessageType.Error, "Probe points files are not supported yet")
        };
    }

    /// <summary>
    /// G29 S2: stop applying the height map, as M561 does
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's <c>ClearBedMapping</c>. It also clears which probe points a probe points file marked
    /// unreachable, which G29 S4 would load (TODO, with S4)
    /// </remarks>
    private async ValueTask<Message> ClearHeightMapAsync(CancellationToken cancellationToken)
    {
        await bedCompensation.ClearAsync(cancellationToken);
        return new Message();
    }

    /// <summary>What G30 without P does with the height it measured, as its S parameter selects, numbered as RepRapFirmware's <c>ExecuteG30</c> reads it</summary>
    internal enum G30Action
    {
        /// <summary>Report the height the probe stopped at</summary>
        ReportHeight = -1,

        /// <summary>Set the selected tool's Z offset so that the point the probe stopped at reads as the trigger height</summary>
        SetToolOffset = -2,

        /// <summary>Set the probe's trigger height to the height it stopped at</summary>
        SetTriggerHeight = -3,

        /// <summary>Set the Z datum so that the point the probe stopped at reads as the trigger height, and home Z</summary>
        SetZDatum = -4
    }

    /// <summary>What G29 does, as its S parameter selects, numbered as RepRapFirmware's GCodes2.cpp case 29 reads it</summary>
    internal enum G29Action
    {
        /// <summary>Probe the grid and save the height map</summary>
        ProbeGrid = 0,

        /// <summary>Load a height map file</summary>
        LoadHeightMap = 1,

        /// <summary>Clear the height map</summary>
        ClearHeightMap = 2,

        /// <summary>Save the height map to a named file</summary>
        SaveHeightMap = 3,

        /// <summary>Load a probe points file, which says which grid points can be probed</summary>
        LoadProbePoints = 4
    }

    /// <summary>Macro that runs in place of G29 when the machine has one</summary>
    private const string MeshMacro = "mesh.g";

    /// <summary>
    /// Probe every reachable point of the grid and adopt the map that comes out
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// The points are walked in a serpentine so that the head does not fly back across the bed
    /// between rows, which is what RepRapFirmware does. Points outside a circular grid's radius are
    /// skipped and then filled in from the ones that were probed, because the interpolation needs all
    /// four corners of whichever cell it lands in
    /// </remarks>
    private async ValueTask<Message> ProbeGridAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int probeNumber = code.GetInt('K', defaultValue: 0);
        if (probeNumber < 0 || probeNumber >= RemoteProbes.MaxProbes)
        {
            return new Message(MessageType.Error, $"Z probe number out of range (0..{RemoteProbes.MaxProbes - 1})");
        }

        ProbeSettings settings = await ReadProbeSettingsAsync(probeNumber, cancellationToken);
        if ((settings.Refusal ?? settings.ProbingRefusal) is string refusal)
        {
            return new Message(MessageType.Error, refusal);
        }

        HeightMap map;
        int axis0, axis1;
        float[] probeOffsets;

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            for (int axis = 0; axis < model.Move.Axes.Count; axis++)
            {
                if (!model.Move.Axes[axis].Homed)
                {
                    return new Message(MessageType.Error, "Must home the machine before bed probing");
                }
            }

            ProbeGrid grid = model.Move.Compensation.ProbeGrid;
            map = HeightMap.Over([grid.Axes[0], grid.Axes[1]],
                                 [grid.Mins[0], grid.Mins[1]],
                                 [grid.Maxs[0], grid.Maxs[1]],
                                 [grid.Spacings[0], grid.Spacings[1]],
                                 grid.Radius);
            if (!map.IsValid)
            {
                return new Message(MessageType.Error, "No valid grid defined for bed probing");
            }

            axis0 = AxisIndices.IndexOf(model.Move, grid.Axes[0]);
            axis1 = AxisIndices.IndexOf(model.Move, grid.Axes[1]);
            if (axis0 < 0 || axis1 < 0)
            {
                return new Message(MessageType.Error, "The grid names an axis the machine does not have");
            }

            // The probe sits away from the nozzle, so the head goes to the point minus the offset in
            // order to put the probe over it
            Probe probe = model.Sensors.Probes[probeNumber]!;
            probeOffsets =
            [
                axis0 < probe.Offsets.Count ? probe.Offsets[axis0] : 0.0f,
                axis1 < probe.Offsets.Count ? probe.Offsets[axis1] : 0.0f
            ];
        }

        // Whatever was being applied would offset every probing move by the shape of the old bed
        await bedCompensation.ClearAsync(cancellationToken);

        // A BLTouch is deployed before every tap instead
        if (!settings.IsBLTouch)
        {
            await DeployProbeAsync(code, probeNumber, cancellationToken);
        }

        string? firstError = null;
        try
        {
            for (int index1 = 0; index1 < map.Nums[1]; index1++)
            {
                for (int step = 0; step < map.Nums[0]; step++)
                {
                    // Odd rows are walked backwards so the head carries on from where it was
                    int index0 = (index1 & 1) == 0 ? step : map.Nums[0] - 1 - step;
                    if (!map.CanProbePoint(index0, index1))
                    {
                        continue;
                    }

                    (float coord0, float coord1) = map.GetCoordinates(index0, index1);
                    await MoveToPointAsync(axis0, coord0 - probeOffsets[0], axis1, coord1 - probeOffsets[1],
                                           settings, cancellationToken);

                    // Grid probing never does fast-then-slow probing
                    ProbeTaps taps = new(settings.MaxTaps, settings.Tolerance, fastThenSlow: false);
                    (PointOutcome outcome, string? error, float triggerHeight) = await ProbeAtPointAsync(
                        code, probeNumber, settings, taps,
                        new PointProbe(IsGrid: true, SetsDatum: false, HeightOffset: 0.0f, PointIndex: -1),
                        cancellationToken);
                    settings = settings with { TriggerHeight = triggerHeight };
                    if (outcome == PointOutcome.Abandoned)
                    {
                        return new Message(MessageType.Error, error!);
                    }
                    firstError ??= error;
                    map.SetHeight(index0, index1, taps.HeightError);
                }
            }
        }
        finally
        {
            await RetractProbeAsync(code, probeNumber, cancellationToken);
        }

        map.ExtrapolateMissing();
        await bedCompensation.AdoptAsync(map, cancellationToken);

        if (firstError is not null)
        {
            return new Message(MessageType.Error, firstError);
        }

        (float mean, float deviation, float minError, float maxError) = map.GetStatistics();
        return new Message(MessageType.Success, string.Create(CultureInfo.InvariantCulture,
            $"{map.MeasuredPoints} points probed, min error {minError:F3}, max error {maxError:F3}, "
            + $"mean {mean:F3}, deviation {deviation:F3}"));
    }

    /// <summary>
    /// Move to a point on the bed at the probe's dive height
    /// </summary>
    /// <param name="axis0">First axis of the grid</param>
    /// <param name="coord0">Where to put it</param>
    /// <param name="axis1">Second axis of the grid</param>
    /// <param name="coord1">Where to put it</param>
    /// <param name="settings">What the probe is configured to do</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    private async ValueTask MoveToPointAsync(int axis0, float coord0, int axis1, float coord1,
                                             ProbeSettings settings, CancellationToken cancellationToken)
    {
        await planner.QueueAndWaitAsync(async () =>
        {
            using (await model.AccessReadWriteAsync(cancellationToken))
            using (planner.Lock())
            {
                // The grid's axes are moved directly, whatever the selected tool maps them to: the
                // probe is on the carriage, not on the tool
                RawMove move = moveInterpreter.StartGeneratedMove();
                move.FeedRateMmPerSec = settings.TravelSpeed;
                move.LinearAxesMentioned = true;
                if (axis0 >= 0)
                {
                    move.Coords[axis0] = coord0;
                }
                if (axis1 >= 0)
                {
                    move.Coords[axis1] = coord1;
                }

                // Travelling at the dive height rather than wherever the last tap left the head, so
                // the nozzle clears the bed on the way across
                move.Coords[settings.ZAxis] = settings.StartingHeight(firstTap: true);

                return QueueProbingMove(move);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Queue a probing move
    /// </summary>
    /// <param name="raw">
    /// The move, started by <see cref="MoveInterpreter.StartGeneratedMove"/> and given the probe
    /// coordinates it moves to
    /// </param>
    /// <returns>What became of it</returns>
    /// <remarks>
    /// <para>
    /// The coordinates are the probe's, written into the move with no tool transform. Once the move is
    /// queued the interpreter's position is brought into step with it, as a G1 brings it into step
    /// with where the G1 goes: RepRapFirmware's <c>SetMoveBufferDefaults</c> marks the position for
    /// re-reading, and the standstill that follows every probing move brings its user position into
    /// step with the motors (<c>LockMovementSystemAndWaitForStandstill</c>). So a macro run between
    /// probing moves, such as a BLTouch's <c>deployprobe.g</c>, and the <c>retractprobe.g</c> and the
    /// code after a probing code however it ends, start from where the head is. A dive that stops
    /// short is brought into step again where it stopped, by <c>RedefineMachinePosition</c>.
    /// </para>
    /// <para>
    /// What is published is where the motors were told to go. The caller must hold the object model
    /// write lock and the planner lock
    /// </para>
    /// </remarks>
    private MoveSubmitResult QueueProbingMove(RawMove raw)
    {
        moveInterpreter.FinishGeneratedMove(raw);
        MoveSubmitResult result = planner.QueueMove(raw);
        if (result is MoveSubmitResult.Queued or MoveSubmitResult.NoMovement)
        {
            moveInterpreter.SyncInterpreterToCoords();
            planner.PublishCommittedPosition();
        }
        return result;
    }
}
