using System;
using System.Globalization;
using System.Text;

namespace DuetControlServer.Motion;

/// <summary>
/// The bed probe points <c>G30 P</c> records, for <c>G32</c> and the calibration that follows it
/// </summary>
/// <remarks>RepRapFirmware's <c>RandomProbePointSet</c></remarks>
public sealed class ProbePointSet
{
    /// <summary>Number of points, RepRapFirmware's <c>MaxProbePoints</c></summary>
    public const int MaxProbePoints = 32;

    [Flags]
    private enum PointState
    {
        Unset = 0,
        XySet = 1,
        ZSet = 2,
        XyCorrected = 4,
        ProbeError = 8
    }

    private readonly float[] _x = new float[MaxProbePoints], _y = new float[MaxProbePoints], _z = new float[MaxProbePoints];
    private readonly PointState[] _state = new PointState[MaxProbePoints];

    /// <summary>Record where a point is</summary>
    /// <param name="index">The point</param>
    /// <param name="x">Its X coordinate, the probe's position rather than the nozzle's</param>
    /// <param name="y">Its Y coordinate</param>
    public void SetXy(int index, float x, float y)
    {
        _x[index] = x;
        _y[index] = y;
        _state[index] |= PointState.XySet;
    }

    /// <summary>Record the height error at a point</summary>
    /// <param name="index">The point</param>
    /// <param name="z">Its height error</param>
    /// <param name="wasXyCorrected">Whether the head was moved to put the probe over the point</param>
    /// <param name="wasError">Whether probing the point failed</param>
    public void SetZ(int index, float z, bool wasXyCorrected, bool wasError)
    {
        _z[index] = z;
        _state[index] |= PointState.ZSet;
        _state[index] = wasXyCorrected ? _state[index] | PointState.XyCorrected : _state[index] & ~PointState.XyCorrected;
        _state[index] = wasError ? _state[index] | PointState.ProbeError : _state[index] & ~PointState.ProbeError;
    }

    /// <summary>X coordinate of a point</summary>
    public float GetX(int index) => _x[index];

    /// <summary>Y coordinate of a point</summary>
    public float GetY(int index) => _y[index];

    /// <summary>Number of points from the first that have both their position and their height</summary>
    public int NumberOfProbePoints()
    {
        for (int i = 0; i < MaxProbePoints; i++)
        {
            if ((_state[i] & (PointState.XySet | PointState.ZSet)) != (PointState.XySet | PointState.ZSet))
            {
                return i;
            }
        }
        return MaxProbePoints;
    }

    /// <summary>Forget every point's height, so the next set of points starts afresh</summary>
    public void ClearProbeHeights()
    {
        for (int i = 0; i < MaxProbePoints; i++)
        {
            _state[i] &= ~PointState.ZSet;
        }
    }

    /// <summary>Whether the first points have all been set and probed without error</summary>
    /// <param name="numPoints">Number of points</param>
    public bool GoodProbePoints(int numPoints)
    {
        for (int i = 0; i < numPoints; i++)
        {
            if ((_state[i] & (PointState.XySet | PointState.ZSet | PointState.ProbeError)) != (PointState.XySet | PointState.ZSet))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The heights of the first points, their mean and their deviation from it</summary>
    /// <param name="numPoints">Number of points</param>
    /// <returns>The report, RepRapFirmware's <c>ReportProbeHeights</c></returns>
    public string ReportProbeHeights(int numPoints)
    {
        StringBuilder reply = new("G32 bed probe heights:");
        float sum = 0.0f, sumOfSquares = 0.0f;
        for (int i = 0; i < numPoints; i++)
        {
            if ((_state[i] & (PointState.XySet | PointState.ZSet)) != (PointState.XySet | PointState.ZSet))
            {
                reply.Append(" not set");
            }
            else if ((_state[i] & PointState.ProbeError) != 0)
            {
                reply.Append(" probing failed");
            }
            else
            {
                reply.Append(CultureInfo.InvariantCulture, $" {_z[i]:F3}");
                sum += _z[i];
                sumOfSquares += _z[i] * _z[i];
            }
        }

        // With one point rounding can make the variance slightly negative
        float mean = sum / numPoints;
        float deviation = MathF.Sqrt(MathF.Max(sumOfSquares / numPoints - mean * mean, 0.0f));
        reply.Append(CultureInfo.InvariantCulture, $", mean {mean:F3}, deviation from mean {deviation:F3}");
        return reply.ToString();
    }
}
