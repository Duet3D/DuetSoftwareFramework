using DuetAPI.ObjectModel;

namespace DuetControlServer.Motion;

/// <summary>
/// The one way an axis is marked not homed, and whether Z's datum was last set by probing, which Z losing its
/// homed state clears
/// </summary>
/// <remarks>
/// RepRapFirmware's <c>SetAxisNotHomed</c> and <c>zDatumSetByProbing</c>. The flag is set by G30 and by
/// auto-calibration, cleared by G92 naming Z and by Z becoming not homed, and loading a height map warns while it is
/// clear. Transient state rather than configuration, so it is not in the object model. Z is the axis lettered Z
/// (rrf-differences.md section 5.1)
/// </remarks>
public sealed class HomingState
{
    /// <summary>Whether Z's datum was last set by probing</summary>
    public bool ZDatumSetByProbing { get; private set; }

    /// <summary>A probe has just set Z's datum</summary>
    public void ProbeSetZDatum() => ZDatumSetByProbing = true;

    /// <summary>Z's position has been named, replacing any datum a probe set</summary>
    public void ZPositionNamed() => ZDatumSetByProbing = false;

    /// <summary>
    /// Mark an axis not homed. If it is Z, its probed datum goes with it
    /// </summary>
    /// <param name="axis">The axis</param>
    public void MarkNotHomed(Axis axis)
    {
        axis.Homed = false;
        if (axis.Letter == 'Z')
        {
            ZDatumSetByProbing = false;
        }
    }
}
