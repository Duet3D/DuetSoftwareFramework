namespace DuetAPI.ObjectModel;

/// <summary>
/// Tacho monitoring parameters of a fan
/// </summary>
public partial class FanMonitor : ModelObject, IStaticModelObject
{
    /// <summary>
    /// Highest RPM allowed while the fan is running or 0 if there is no upper limit
    /// </summary>
    public int Max
    {
        get => _max;
        set => SetPropertyValue(ref _max, value);
    }
    private int _max;

    /// <summary>
    /// Lowest RPM allowed while the fan is running
    /// </summary>
    public int Min
    {
        get => _min;
        set => SetPropertyValue(ref _min, value);
    }
    private int _min;

    /// <summary>
    /// Time the fan is given to get into the allowed RPM range after it is turned on (in s)
    /// </summary>
    public float SpinUpTime
    {
        get => _spinUpTime;
        set => SetPropertyValue(ref _spinUpTime, value);
    }
    private float _spinUpTime = 3F;
}
