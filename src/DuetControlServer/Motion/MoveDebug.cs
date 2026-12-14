using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Motion.Native;

namespace DuetControlServer.Motion;

/// <summary>
/// The pieces of the move debug lines that <c>M111 P4</c> turns on, which several components write
/// </summary>
/// <remarks>
/// Each caller decides whether to write a line with <see cref="Utility.DebugFlags.Log(Microsoft.Extensions.Logging.ILogger, Utility.MoveDebugFlag, ref Utility.DebugMessage)"/>,
/// which does not evaluate these at all while the flag is clear
/// </remarks>
internal static class MoveDebug
{
    /// <summary>
    /// What a drive is called in a debug line: its axis letter, or its number if it is not an axis
    /// </summary>
    /// <param name="move">The move subsystem of the object model</param>
    /// <param name="numAxes">Number of axes being planned for</param>
    /// <param name="drive">Logical drive</param>
    /// <returns>The name</returns>
    public static string DriveName(Move move, int numAxes, int drive)
        => drive < numAxes && drive < move.Axes.Count
           ? move.Axes[drive].Letter.ToString()
           : $"drive {drive}";

    /// <summary>
    /// Axis positions, such as "X0.000 Y12.500"
    /// </summary>
    /// <param name="move">The move subsystem of the object model</param>
    /// <param name="numAxes">Number of axes being planned for</param>
    /// <param name="coordinates">Position of each axis, in mm or degrees</param>
    /// <returns>The positions</returns>
    public static string Positions(Move move, int numAxes, ReadOnlySpan<float> coordinates)
    {
        StringBuilder text = new();
        for (int axis = 0; axis < numAxes && axis < coordinates.Length; axis++)
        {
            if (text.Length > 0)
            {
                text.Append(' ');
            }
            text.Append(CultureInfo.InvariantCulture, $"{DriveName(move, numAxes, axis)}{coordinates[axis]:F3}");
        }
        return text.ToString();
    }

    /// <summary>
    /// How fast a move goes, such as "at 50.0 mm/s", or "in 1.500 s" for an inverse-time move
    /// </summary>
    /// <param name="move">The move</param>
    /// <returns>The rate</returns>
    public static string Rate(RawMove move)
        => move.InverseTimeMode
           ? string.Create(CultureInfo.InvariantCulture, $"in {move.DurationSec:F3} s")
           : string.Create(CultureInfo.InvariantCulture, $"at {move.FeedRateMmPerSec:F1} mm/s");

    /// <summary>
    /// Motor positions in microsteps, such as "[0 -20000 0]"
    /// </summary>
    /// <param name="steps">Position of each drive</param>
    /// <returns>The positions</returns>
    public static string Steps(ReadOnlySpan<int> steps)
    {
        StringBuilder text = new("[");
        for (int drive = 0; drive < steps.Length; drive++)
        {
            if (drive > 0)
            {
                text.Append(' ');
            }
            text.Append(CultureInfo.InvariantCulture, $"{steps[drive]}");
        }
        return text.Append(']').ToString();
    }

    /// <summary>
    /// What each drive of a move watches, such as "X: endstop 0.0 on board 1 stops Group 0", or
    /// "nothing" for a move that watches nothing
    /// </summary>
    /// <param name="move">The move subsystem of the object model</param>
    /// <param name="numAxes">Number of axes being planned for</param>
    /// <param name="stopOnInput">The move's stop input of each drive</param>
    /// <returns>The description</returns>
    public static string StopInputs(Move move, int numAxes, IReadOnlyList<MoveStopInput> stopOnInput)
    {
        List<string> watched = [];
        for (int drive = 0; drive < stopOnInput.Count; drive++)
        {
            if (stopOnInput[drive].NumSwitches > 0)
            {
                watched.Add($"{DriveName(move, numAxes, drive)}: {stopOnInput[drive]}");
            }
        }
        return watched.Count > 0 ? string.Join(", ", watched) : "nothing";
    }

    /// <summary>
    /// A probe and its reading, such as "probe 0 type Digital on 1.io2.in, reading 0 against threshold 500"
    /// </summary>
    /// <param name="probe">The probe</param>
    /// <param name="probeNumber">Its number</param>
    /// <returns>The description</returns>
    public static string ProbeState(Probe probe, int probeNumber)
    {
        string value = probe.Value.Count > 0 ? probe.Value[0].ToString(CultureInfo.InvariantCulture) : "none";
        return string.Create(CultureInfo.InvariantCulture,
            $"probe {probeNumber} type {probe.Type} on {probe.Port ?? "no port"}, reading {value} against threshold {probe.Threshold}");
    }

    /// <summary>
    /// The endstop an axis is being armed on and its state at that moment
    /// </summary>
    /// <param name="move">The move subsystem of the object model</param>
    /// <param name="numAxes">Number of axes being planned for</param>
    /// <param name="plan">What the axis watches</param>
    /// <param name="closedSwitches">Which of the endstop's switches are closed, as a bitmap</param>
    /// <returns>Such as "X: InputPin endstop at the low end, not triggered; switch 0 on 1.io0.in active high, open"</returns>
    public static string Arming(Move move, int numAxes, EndstopPlan plan, uint closedSwitches)
    {
        Endstop endstop = plan.Endstop;
        StringBuilder text = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $"{DriveName(move, numAxes, plan.Axis)}: {plan.Kind} endstop at the {(endstop.HighEnd ? "high" : "low")} end, "
            + $"{(endstop.Triggered ? "triggered" : "not triggered")}");

        switch (plan.Kind)
        {
            case EndstopType.InputPin:
                string[] ports = RemoteEndstops.PortsOf(endstop);
                for (int switchIndex = 0; switchIndex < ports.Length; switchIndex++)
                {
                    // The switch reads as triggered when its pin is high, or low if the port is inverted
                    string port = ports[switchIndex];
                    text.Append(CultureInfo.InvariantCulture,
                        $"; switch {switchIndex} on {port} active {(port.Contains('!') ? "low" : "high")}, "
                        + $"{(((closedSwitches >> switchIndex) & 1) != 0 ? "closed" : "open")}");
                }
                break;

            case EndstopType.ZProbeAsEndstop:
                text.Append("; ").Append(plan.Probe is Probe probe
                                         ? ProbeState(probe, endstop.Probe ?? 0)
                                         : string.Create(CultureInfo.InvariantCulture, $"probe {endstop.Probe ?? 0}, which does not exist"));
                if (plan.ProbeMonitor is ProbeArming.ProbeMonitor monitor)
                {
                    text.Append(CultureInfo.InvariantCulture, $", watched by board {monitor.Board}");
                }
                break;

            default:
                if (plan.DriversWatched.Count > 0)
                {
                    text.Append("; drivers ").AppendJoin(", ", plan.DriversWatched.Select(driver =>
                        string.Create(CultureInfo.InvariantCulture,
                                      $"{driver.Driver} at {driver.StepsPerSecond:F0} steps/s{(driver.UseEncoder ? " by encoder" : string.Empty)}")));
                }
                break;
        }
        return text.ToString();
    }
}
