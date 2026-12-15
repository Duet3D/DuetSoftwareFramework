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
    public ProbeTaps(int maxTaps, float tolerance, bool fastThenSlow)
    {
        MaxTaps = maxTaps;
        Tolerance = tolerance;
        TapsDone = fastThenSlow ? -1 : 0;
    }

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
    }

    /// <summary>
    /// The tap triggered the probe: its height error is counted, unless it was the fast tap
    /// </summary>
    /// <param name="heightError">Where the probe stopped, less its trigger height</param>
    public void Triggered(float heightError)
    {
        if (TapsDone > 0)
        {
            HeightError = heightError;
            HeightErrorSum += heightError;
        }
    }

    /// <summary>The Z datum has just been set from this tap, so there is no longer any height error</summary>
    public void DatumSet() => HeightError = HeightErrorSum = 0.0f;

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
