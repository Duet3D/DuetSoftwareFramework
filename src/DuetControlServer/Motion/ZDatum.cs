using DuetAPI.ObjectModel;

namespace DuetControlServer.Motion;

/// <summary>
/// Whether Z's datum was last set by probing, and the one way an axis is marked not homed, which is what loses
/// that datum
/// </summary>
/// <remarks>
/// RepRapFirmware's <c>zDatumSetByProbing</c>: set by G30 and by auto-calibration, cleared by G92 naming Z and by Z
/// becoming not homed (<c>SetAxisNotHomed</c>, <c>SetAllAxesNotHomed</c>). Loading a height map warns while it is clear.
/// Transient state rather than configuration, so it is not in the object model. Z is the axis lettered Z
/// (rrf-differences.md section 5.1)
/// </remarks>
public sealed class ZDatum
{
    /// <summary>Whether Z's datum was last set by probing</summary>
    public bool SetByProbing { get; private set; }

    /// <summary>A probe has just set Z's datum</summary>
    public void SetByProbe() => SetByProbing = true;

    /// <summary>Z's position has been named, replacing any datum a probe set</summary>
    public void Named() => SetByProbing = false;

    /// <summary>
    /// Mark an axis not homed. Z's datum goes with it
    /// </summary>
    /// <param name="axis">The axis</param>
    public void MarkNotHomed(Axis axis)
    {
        axis.Homed = false;
        if (axis.Letter == 'Z')
        {
            SetByProbing = false;
        }
    }
}
