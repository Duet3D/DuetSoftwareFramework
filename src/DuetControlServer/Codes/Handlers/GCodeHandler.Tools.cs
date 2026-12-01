using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Model;
using DuetControlServer.Motion;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// The G-codes that belong to a tool
/// </summary>
internal sealed partial class GCodeHandler
{
    /// <summary>The form of G10 its L parameter selects, numbered as RepRapFirmware's GCodes2.cpp case 10 reads it</summary>
    internal enum G10Form
    {
        /// <summary>Set a tool's offsets</summary>
        ToolOffsets = 1,

        /// <summary>Set a workplace's origin</summary>
        WorkplaceOrigin = 2,

        /// <summary>Set a workplace's origin such that the current position has the given coordinates</summary>
        WorkplaceOriginAtPosition = 20
    }

    /// <summary>
    /// G10: set tool offsets or workplace coordinates, or retract
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// G10 is several codes wearing one number, as in RepRapFirmware's GCodes2.cpp case 10. L chooses among them: L1
    /// sets a tool's offsets, L2 a workplace's origin and L20 a workplace's origin such that the current position has
    /// the given coordinates. Without L, a P, R, S or visible axis letter makes it a tool's offsets, of the current tool
    /// when P is not given, and nothing of these is firmware retraction, the older meaning and the one a slicer emits
    /// </remarks>
    private async ValueTask<Message> HandleToolOffsetsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (code.TryGetEnum('L', out G10Form form))
        {
            return form switch
            {
                G10Form.ToolOffsets => await SetOrReportToolOffsetsAsync(code, cancellationToken),
                G10Form.WorkplaceOrigin => await SetWorkplaceOffsetsAsync(code, relativeToPosition: false, cancellationToken),
                _ => await SetWorkplaceOffsetsAsync(code, relativeToPosition: true, cancellationToken)
            };
        }

        bool modifyingTool = code.HasParameter('P') || code.HasParameter('R') || code.HasParameter('S');
        if (!modifyingTool)
        {
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                for (int axis = 0; axis < AxisIndices.VisibleCount(model.Move) && !modifyingTool; axis++)
                {
                    modifyingTool = code.HasParameter(model.Move.Axes[axis].Letter);
                }
            }
        }

        if (!modifyingTool)
        {
            // TODO firmware retraction (G10 with no P, and G11) needs tools[].retraction acting on a
            // move rather than only being stored - M207 sets it and nothing reads it yet
            return new Message(MessageType.Warning,
                               "Firmware retraction is not supported yet; G10 without P does nothing");
        }

        // A simulated job does not change its tools (RRF GCodes2.cpp case 10)
        if (jobController.IsSimulating(code) && !SetsTemperatures(code))
        {
            return new Message();
        }
        return await SetOrReportToolOffsetsAsync(code, cancellationToken);
    }

    /// <summary>
    /// Whether a G10 asks for a tool's temperatures, which only M568 sets (rrf-differences.md)
    /// </summary>
    private static bool SetsTemperatures(Commands.Code code) => code.HasParameter('R') || code.HasParameter('S');

    /// <summary>
    /// G10 P or G10 L1: set or report a tool's offsets
    /// </summary>
    /// <param name="code">The code, whose P names the tool, or the current tool without it</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The report, or an error if the code was refused</returns>
    /// <remarks>
    /// RepRapFirmware's <c>GCodes::SetOrReportOffsets</c> for code 10, without the temperatures. The offsets move what
    /// the selected tool's position is called, not the machine: <c>Tool::SetOffset</c>, then
    /// <c>ToolOffsetInverseTransform</c>
    /// </remarks>
    private async ValueTask<Message> SetOrReportToolOffsetsAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (SetsTemperatures(code))
        {
            return new Message(MessageType.Error, "G10 does not set tool temperatures, use M568");
        }

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Tool tool = toolManager.GetSpecifiedOrCurrent(code);
            int numVisibleAxes = AxisIndices.VisibleCount(model.Move);
            float unitScale = MoveInterpreter.UnitScale(model.Inputs[code.Channel]);
            bool fromConfigOverride = code.Flags.HasFlag(CodeFlags.IsFromConfigOverride);

            // Every offset is read before any is set, so a code refused while reading changes nothing
            List<(int Axis, float Offset)> offsets = [];
            for (int axis = 0; axis < numVisibleAxes; axis++)
            {
                Axis axisConfig = model.Move.Axes[axis];
                if (code.TryGetFloat(axisConfig.Letter, out float offset))
                {
                    // An offset follows G20 as a workplace origin does (rrf-differences.md)
                    offsets.Add((axis, axisConfig.Rotational ? offset : offset * unitScale));
                }
            }

            if (offsets.Count == 0)
            {
                StringBuilder report = new();
                report.Append(CultureInfo.InvariantCulture, $"Tool {tool.Number}: offsets");
                for (int axis = 0; axis < numVisibleAxes; axis++)
                {
                    float offset = (axis < tool.Offsets.Count) ? tool.Offsets[axis] : 0.0f;
                    report.Append(CultureInfo.InvariantCulture, $" {model.Move.Axes[axis].Letter}{offset:F3}");
                }
                return new Message(MessageType.Success, report.ToString());
            }

            using (planner.Lock())
            {
                while (tool.Offsets.Count < model.Move.Axes.Count)
                {
                    tool.Offsets.Add(0.0f);
                }
                foreach ((int axis, float offset) in offsets)
                {
                    tool.Offsets[axis] = offset;

                    // An offset config-override.g sets is one M500 has to write back, as RRF's runningM501 marks it
                    if (fromConfigOverride)
                    {
                        tool.OffsetsProbed |= 1 << axis;
                    }
                }

                if (model.State.CurrentTool == tool.Number)
                {
                    moveInterpreter.SyncInterpreterToCoords();
                    planner.PublishCommittedPosition();
                }
            }
        }

        // TODO RRF also writes the command to the event log at LogInfo level once it has changed an offset
        return new Message();
    }

    /// <summary>
    /// G10 L2 or L20: set or report the origin of a workplace
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="relativeToPosition">Whether the axis values are what the current position is to
    /// be called in the workplace (L20) rather than its origin (L2)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// RepRapFirmware's <c>GCodes::GetSetWorkplaceCoordinates</c>. P numbers the workplaces from one
    /// as G54 to G59.3 do, and P0 or no P is the current one. Only the visible axes are addressed
    /// </remarks>
    private async ValueTask<Message> SetWorkplaceOffsetsAsync(Commands.Code code, bool relativeToPosition,
                                                              CancellationToken cancellationToken)
    {
        uint workplaceNumber = code.GetUInt('P', defaultValue: 0, max: MachineLimits.NumWorkplaces);
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            int workplace = workplaceNumber == 0 ? moveInterpreter.WorkplaceNumber : (int)workplaceNumber - 1;
            float unitScale = MoveInterpreter.UnitScale(model.Inputs[code.Channel]);

            bool seen = false;
            using (planner.Lock())
            {
                int numAxes = planner.Parameters.SharedAxisCount(model.Move);
                for (int axis = 0; axis < numAxes; axis++)
                {
                    Axis axisConfig = model.Move.Axes[axis];
                    if (!axisConfig.Visible || !code.TryGetFloat(axisConfig.Letter, out float value))
                    {
                        continue;
                    }

                    // A rotary axis is in degrees whatever G20 says, as it is for a move
                    float coordinate = axisConfig.Rotational ? value : value * unitScale;
                    while (axisConfig.WorkplaceOffsets.Count <= workplace)
                    {
                        axisConfig.WorkplaceOffsets.Add(0.0f);
                    }
                    axisConfig.WorkplaceOffsets[workplace] = relativeToPosition
                        ? planner.State.CurrentUserPosition[axis] - coordinate
                        : coordinate;
                    seen = true;
                }

                if (seen && workplace == moveInterpreter.WorkplaceNumber)
                {
                    // The machine has not moved, but what its position is called in this workplace has
                    planner.PublishCommittedPosition();
                }
            }

            if (!seen)
            {
                StringBuilder builder = new();
                builder.Append(CultureInfo.InvariantCulture, $"Origin of workplace {workplace + 1}:");
                foreach (Axis axis in model.Move.Axes)
                {
                    if (axis.Visible)
                    {
                        float offset = MoveInterpreter.WorkplaceOffset(axis, workplace);
                        builder.Append(CultureInfo.InvariantCulture,
                                       $" {axis.Letter}{(axis.Rotational ? offset : offset / unitScale):F2}");
                    }
                }
                return new Message(MessageType.Success, builder.ToString());
            }
        }
        return new Message();
    }
}
