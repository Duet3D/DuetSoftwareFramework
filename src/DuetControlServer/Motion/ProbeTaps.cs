using System;
using System.Collections.Generic;

namespace DuetControlServer.Motion;

/// <summary>
/// The taps of a probe at one point: how many have been made, the height error they measured, and
/// whether another is needed
/// </summary>
/// <remarks>
/// RepRapFirmware's <c>tapsDone</c>, <c>g30zHeightError</c>, <c>g30zHeightErrorSum</c>,
/// <c>g30PrevHeightError</c> and <c>g30zHeightErrorLowestDiff</c>, set up by <c>InitialiseTaps</c> and
/// judged by <c>CheckIfMoreTapsNeeded</c> (GCodes6.cpp)
/// </remarks>
public sealed class ProbeTaps
{
    /// <summary>
    /// Start the taps at a point
    /// </summary>
    /// <param name="maxTaps">Most taps to make (M558 A)</param>
    /// <param name="tolerance">How closely two taps must agree to be accepted (M558 S)</param>
    /// <param name="fastThenSlow">
    /// Whether an uncounted fast tap comes first, which RepRapFirmware does when the second probing
    /// speed is slower than the first
    /// </param>
    /// <param name="heightOffset">G30 H, taken off the height each tap measures but not off where the head lifts to</param>
    public ProbeTaps(int maxTaps, float tolerance, bool fastThenSlow, float heightOffset = 0.0f)
    {
        MaxTaps = maxTaps;
        Tolerance = tolerance;
        TapsDone = fastThenSlow ? -1 : 0;
        _heightOffset = heightOffset;
    }

    /// <summary>G30 H</summary>
    private readonly float _heightOffset;

    /// <summary>Most taps to make</summary>
    public int MaxTaps { get; }

    /// <summary>How closely two taps must agree to be accepted</summary>
    public float Tolerance { get; }

    /// <summary>Taps made so far; −1 before the fast tap of fast-then-slow probing</summary>
    public int TapsDone { get; private set; }

    /// <summary>Height error of the last tap, or the accepted height error once <see cref="AcceptReading"/> is set</summary>
    public float HeightError { get; private set; }

    /// <summary>Sum of the height errors of the counted taps</summary>
    public float HeightErrorSum { get; private set; }

    /// <summary>Whether the last tap failed to trigger the probe</summary>
    public bool HadProbingError { get; private set; }

    /// <summary>Whether any tap so far failed to trigger the probe</summary>
    public bool AnyTapFailed { get; private set; }

    /// <summary>Whether the taps so far are enough, set by <see cref="CheckIfMoreTapsNeeded"/></summary>
    public bool AcceptReading { get; private set; }

    /// <summary>Height error of the tap before the last</summary>
    private float _previousHeightError;

    /// <summary>Smallest difference between two consecutive height errors so far</summary>
    private float _lowestDifference = 1000.0f;

    /// <summary>
    /// Whether a tap has found the bed, so that <see cref="Zero"/> is known
    /// </summary>
    public bool BedFound { get; private set; }

    /// <summary>
    /// The machine Z that lifts and later dives are measured from: where the Z datum set from a tap puts Z0, or
    /// would put it if the taps do not set the datum, and 0 until a tap has found the bed
    /// </summary>
    public float Zero { get; private set; }

    /// <summary>Height error of the last tap whatever counted it, without the height offset taken off</summary>
    private float _lastHeightError;

    /// <summary>Which of the probe's speeds and dive heights the next tap uses: 0 for the fast tap, 1 for the rest</summary>
    public int SpeedIndex => TapsDone < 0 ? 0 : 1;

    /// <summary>Count a tap that has just been made, whatever its outcome</summary>
    public void Tapped()
    {
        TapsDone++;
        HadProbingError = false;
    }

    /// <summary>The tap did not trigger the probe: it counts, with no height error</summary>
    public void Failed()
    {
        HadProbingError = AnyTapFailed = true;
        HeightError = HeightErrorSum = 0.0f;
        _lastHeightError = Zero;
    }

    /// <summary>
    /// The tap triggered the probe: its height error is counted, unless it was the fast tap
    /// </summary>
    /// <param name="heightError">Where the probe stopped, less its trigger height</param>
    public void Triggered(float heightError)
    {
        _lastHeightError = heightError;
        if (TapsDone > 0)
        {
            HeightError = heightError - _heightOffset;
            HeightErrorSum += HeightError;
        }
    }

    /// <summary>The Z datum has just been set from this tap, so there is no longer any height error</summary>
    public void DatumSet()
    {
        HeightError = HeightErrorSum = 0.0f;
        FoundBed(0.0f);
    }

    /// <summary>
    /// This tap found the bed without the Z datum being set from it: lifts and later dives are measured from
    /// where the datum would have put Z0, as if it had been set
    /// </summary>
    /// <param name="zero">The machine Z the datum would have made Z0: where the probe stopped, less its trigger height</param>
    public void FoundBed(float zero)
    {
        BedFound = true;
        Zero = _lastHeightError = zero;
    }

    /// <summary>
    /// Decide whether the taps so far are enough, setting <see cref="AcceptReading"/> and, once they are,
    /// the accepted <see cref="HeightError"/>
    /// </summary>
    /// <returns>
    /// True if the readings are accepted only because the taps ran out, which RepRapFirmware reports as
    /// "Z probe readings not consistent"
    /// </returns>
    public bool CheckIfMoreTapsNeeded()
    {
        if (MaxTaps < 2 && TapsDone == 1)
        {
            AcceptReading = true;
            return false;
        }

        if (TapsDone >= 2)
        {
            _lowestDifference = MathF.Min(_lowestDifference, MathF.Abs(HeightError - _previousHeightError));
            if (Tolerance > 0.0f && _lowestDifference <= Tolerance)
            {
                HeightError = (HeightError + _previousHeightError) / 2.0f;
                AcceptReading = true;
                return false;
            }
        }

        if (TapsDone == MaxTaps)
        {
            AcceptReading = true;
            HeightError = HeightErrorSum / TapsDone;
            return Tolerance > 0.0f;
        }

        AcceptReading = false;
        return false;
    }

    /// <summary>Another tap is to be made: the last height error becomes the one it is compared with</summary>
    public void NextTap() => _previousHeightError = HeightError;

    /// <summary>
    /// Where the head lifts to after the last tap: <see cref="StartingHeight"/> measured from <see cref="Zero"/>
    /// </summary>
    /// <param name="diveHeights">The probe's two dive heights (M558 H)</param>
    /// <param name="triggerHeight">The probe's trigger height (G31 Z)</param>
    /// <returns>The machine Z coordinate</returns>
    public float LiftHeight(IReadOnlyList<float> diveHeights, float triggerHeight)
        => Zero + StartingHeight(diveHeights, triggerHeight, AcceptReading, _lastHeightError - Zero);

    /// <summary>
    /// The lowest the next dive goes once a tap has found the bed: the second dive height below where the probe
    /// triggered, measured from <see cref="Zero"/>
    /// </summary>
    /// <param name="diveHeights">The probe's two dive heights (M558 H)</param>
    /// <param name="triggerHeight">The probe's trigger height (G31 Z)</param>
    /// <returns>The machine Z coordinate, or negative infinity before a tap has found the bed</returns>
    public float LowestDive(IReadOnlyList<float> diveHeights, float triggerHeight)
        => BedFound ? Zero + triggerHeight - diveHeights[diveHeights.Count > 1 ? 1 : 0] : float.NegativeInfinity;

    /// <summary>
    /// Where the head lifts to after a tap, measured from Z0: the first dive height above the trigger
    /// height once the reading is accepted, and before another tap the second dive height plus the
    /// last height error above it if that is the lower
    /// </summary>
    /// <param name="diveHeights">The probe's two dive heights (M558 H)</param>
    /// <param name="triggerHeight">The probe's trigger height (G31 Z)</param>
    /// <param name="firstTap">Whether the next tap is the first, or the reading has been accepted</param>
    /// <param name="previousHeightError">Height error of the last tap</param>
    /// <returns>The Z coordinate</returns>
    /// <remarks>RepRapFirmware's <c>ZProbe::GetStartingHeight</c></remarks>
    public static float StartingHeight(IReadOnlyList<float> diveHeights, float triggerHeight, bool firstTap,
                                       float previousHeightError = 0.0f)
    {
        float first = diveHeights[0], second = diveHeights.Count > 1 ? diveHeights[1] : first;
        return ((!firstTap && second < first) ? second + previousHeightError : first) + triggerHeight;
    }
}
