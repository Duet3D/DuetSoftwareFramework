using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;
using DuetControlServer.Motion.Native;
using DuetAPI;
using Microsoft.Extensions.Logging;

namespace DuetControlServer.Tools;

/// <summary>
/// The tools a machine has, and which one is selected
/// </summary>
/// <remarks>
/// <para>
/// Ported from RepRapFirmware's <c>Tool</c> and the tool half of <c>GCodes</c>. A tool is the thing a
/// coordinate is measured to: it collects a set of extruders, heaters and fans under one number, and
/// carries the offsets between where the machine thinks it is and where <em>that</em> nozzle is. So
/// nothing else in the move pipeline needs to know what a tool is - it asks for the offsets and the
/// axis mapping and gets numbers.
/// </para>
/// <para>
/// The object model is authoritative, as it is for anything that is a flat list of values with no
/// derived state. There is no second copy of a tool here; this is the operations on <c>tools[]</c>,
/// not a mirror of it
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="macroRunner">Runs the tfree/tpre/tpost macros a tool change is made of</param>
/// <param name="heatManager">Brings a tool's heaters to its active or standby temperatures</param>
/// <param name="spindleManager">Drives a tool's spindle</param>
/// <param name="eventLogger">Writes out what a heater said when a tool changed its state</param>
/// <param name="planner">Holds the restore points and the position a tool change moves the user position of</param>
/// <param name="moveInterpreter">Brings the user position into step with a new tool's offsets and axis map</param>
/// <param name="codeProcessor">Waits for the moves of each tool change macro to finish</param>
/// <param name="logger">Logger</param>
internal sealed class ToolManager(Model.ObjectModel model, MacroRunner macroRunner, Heat.HeatManager heatManager,
                                  Spindles.SpindleManager spindleManager, Utility.EventLogger eventLogger,
                                  Motion.MovePlanner planner, Motion.MoveInterpreter moveInterpreter,
                                  Codes.CodeProcessor codeProcessor, ILogger<ToolManager> logger)
{
    /// <summary>
    /// Highest tool number a machine may have
    /// </summary>
    /// <remarks>RepRapFirmware's <c>MaxTools</c>, which exists to bound the serialised object model</remarks>
    public const int MaxTools = 50;

    /// <summary>
    /// Extruders one tool may drive
    /// </summary>
    /// <remarks>RepRapFirmware's <c>MaxExtrudersPerTool</c> for a Duet 3 MB6HC</remarks>
    public const int MaxExtrudersPerTool = 12;

    /// <summary>
    /// Meaning "no tool", as <c>state.currentTool</c> uses it
    /// </summary>
    public const int NoTool = -1;

    /// <summary>
    /// Firmware retraction length a new tool starts with, in mm
    /// </summary>
    /// <remarks>RepRapFirmware's <c>DefaultRetractLength</c></remarks>
    public const float DefaultRetractLength = 2.0f;

    /// <summary>
    /// Firmware retraction and unretraction speed a new tool starts with, in mm/s
    /// </summary>
    /// <remarks>RepRapFirmware's <c>DefaultRetractSpeed</c>, which is 1000 mm/min</remarks>
    public const float DefaultRetractSpeed = 1000.0f / 60.0f;

    /// <summary>
    /// Lowest firmware retraction and unretraction speed, in mm/s
    /// </summary>
    /// <remarks>RepRapFirmware's <c>MinRetractSpeed</c>, which is 60 mm/min</remarks>
    public const float MinRetractSpeed = 1.0f;

    /// <summary>
    /// Find a tool by number
    /// </summary>
    /// <param name="toolNumber">The number</param>
    /// <returns>The tool, or null if there is none with that number</returns>
    /// <remarks>
    /// <c>tools[]</c> is indexed by tool number, with null where no tool has the number, as RepRapFirmware reports it.
    /// The caller must hold the object model lock
    /// </remarks>
    public Tool? Find(int toolNumber) => model.Tools.GetAt(toolNumber);

    /// <summary>
    /// The tool a code addresses: the one P names, or else the current tool
    /// </summary>
    /// <param name="code">The code</param>
    /// <returns>The tool</returns>
    /// <exception cref="GCodeException">There is no tool to address</exception>
    /// <remarks>RepRapFirmware's <c>GCodes::GetSpecifiedOrCurrentTool</c>. The caller must hold the object model lock</remarks>
    public Tool GetSpecifiedOrCurrent(Commands.Code code)
    {
        int toolNumber;
        if (code.TryGetUInt('P', out uint given))
        {
            toolNumber = (int)Math.Min(given, int.MaxValue);
        }
        else
        {
            toolNumber = model.State.CurrentTool;
            if (toolNumber < 0)
            {
                throw new GCodeException("No tool number given and no current tool");
            }
        }
        return Find(toolNumber) ?? throw new GCodeException("Invalid tool number");
    }

    /// <summary>
    /// Whether any tool uses a heater
    /// </summary>
    /// <remarks>RepRapFirmware's <c>Tool::IsHeaterAssignedToTool</c>. The caller must hold the object model lock</remarks>
    public bool IsHeaterAssignedToTool(int heaterNumber)
    {
        foreach (Tool? tool in model.Tools)
        {
            if (tool is not null && tool.Heaters.Contains(heaterNumber))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The tool that is currently selected, or null if none is
    /// </summary>
    /// <remarks>The caller must hold the object model lock</remarks>
    public Tool? Current => model.State.CurrentTool >= 0 ? Find(model.State.CurrentTool) : null;

    /// <summary>
    /// The tool that is currently selected, or else the lowest-numbered tool, or null if there are no tools
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's <c>MovementState::GetLockedCurrentOrDefaultTool</c>, which M104 and M109 address without T. The
    /// caller must hold the object model lock
    /// </remarks>
    public Tool? CurrentOrDefault
        => Current ?? model.Tools.FirstOrDefault(tool => tool is not null);

    /// <summary>
    /// Check if the specified heater is used by a current tool other than the specified one.
    /// </summary>
    /// <remarks>RepRapFirmware's <c>GCodes::IsHeaterUsedByDifferentCurrentTool</c>. The caller must hold the object model lock</remarks>
    public bool IsHeaterUsedByDifferentCurrentTool(int heaterNumber, int toolNumber)
        => Current is Tool current && current.Number != toolNumber && current.Heaters.Contains(heaterNumber);

    /// <summary>
    /// Set a tool's active or standby temperature for one of its heaters, and the heater's too unless another tool that
    /// is selected uses it
    /// </summary>
    /// <param name="toolNumber">The tool, which need not exist</param>
    /// <param name="heaterIndex">Index of the heater in the tool</param>
    /// <param name="temperature">The temperature, which at or below -273 switches the heater off</param>
    /// <param name="active">True for the active temperature, false for the standby temperature</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An error if the temperature is outside the heater's limits or the heater refused it</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::SetToolHeaterActiveOrStandbyTemperature</c>. The standby temperature also reaches a heater
    /// that another selected tool uses when this tool, or no tool, last put it on standby. The caller must not hold the
    /// object model lock
    /// </remarks>
    public async ValueTask<Message> SetToolHeaterTemperatureAsync(int toolNumber, int heaterIndex, float temperature, bool active,
                                                                  CancellationToken cancellationToken)
    {
        int heaterNumber;
        bool setHeater;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(toolNumber) is not Tool tool || heaterIndex >= tool.Heaters.Count)
            {
                return new Message();
            }
            heaterNumber = tool.Heaters[heaterIndex];
            int lastStandbyTool = heatManager.GetLastStandbyTool(heaterNumber);
            setHeater = !IsHeaterUsedByDifferentCurrentTool(heaterNumber, toolNumber)
                        || (!active && (lastStandbyTool == NoTool || lastStandbyTool == toolNumber));

            if (temperature > Heat.HeatManager.NearlyAbsoluteZero)
            {
                Heater? heater = heatManager.Find(heaterNumber);
                float lowest = (heater is null) ? Heat.HeatManager.AbsoluteZero : Heat.HeatManager.GetLowestTemperatureLimit(heater);
                float highest = (heater is null) ? Heat.HeatManager.BadErrorTemperature : Heat.HeatManager.GetHighestTemperatureLimit(heater);
                if (temperature <= lowest || temperature >= highest)
                {
                    return new Message(MessageType.Error, "Requested temperature out of range");
                }
            }
            SetToolTemperature(active ? tool.Active : tool.Standby, heaterIndex,
                               (temperature <= Heat.HeatManager.NearlyAbsoluteZero) ? 0.0f : temperature);
        }

        if (!setHeater)
        {
            return new Message();
        }
        if (temperature <= Heat.HeatManager.NearlyAbsoluteZero)
        {
            await heatManager.SwitchOffAsync(heaterNumber, cancellationToken);
            return new Message();
        }
        return await heatManager.SetActiveOrStandbyTemperatureAsync(heaterNumber, temperature, active, cancellationToken);
    }

    /// <summary>
    /// Store one of a tool's per-heater temperatures, growing the list to hold it
    /// </summary>
    private static void SetToolTemperature(IList<float> temperatures, int heaterIndex, float temperature)
    {
        while (temperatures.Count <= heaterIndex)
        {
            temperatures.Add(0.0f);
        }
        temperatures[heaterIndex] = temperature;
    }

    /// <summary>
    /// Switch a tool's heaters to its active or standby temperatures, except any that another selected tool uses
    /// </summary>
    /// <param name="toolNumber">The tool, which need not exist</param>
    /// <param name="active">True for the active temperatures, false for the standby temperatures</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::HeatersToActiveOrStandby</c>, which reports what a heater refused as a message of its own.
    /// The caller must not hold the object model lock
    /// </remarks>
    public async ValueTask HeatersToActiveOrStandbyAsync(int toolNumber, bool active, CancellationToken cancellationToken)
    {
        List<(int Heater, float Temperature)> heaters = [];
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (Find(toolNumber) is not Tool tool)
            {
                return;
            }
            IList<float> temperatures = active ? tool.Active : tool.Standby;
            for (int index = 0; index < tool.Heaters.Count; index++)
            {
                int heaterNumber = tool.Heaters[index];
                if (!IsHeaterUsedByDifferentCurrentTool(heaterNumber, toolNumber))
                {
                    heaters.Add((heaterNumber, (index < temperatures.Count) ? temperatures[index] : 0.0f));
                }
            }
        }

        foreach ((int heaterNumber, float temperature) in heaters)
        {
            Message reply = await heatManager.SetActiveOrStandbyTemperatureAsync(heaterNumber, temperature, active, cancellationToken);
            if (reply.Succeeded())
            {
                reply = await heatManager.SetActiveOrStandbyAsync(heaterNumber, active, cancellationToken, toolNumber);
            }
            if (reply.Type != MessageType.Success)
            {
                await eventLogger.LogOutputAsync(reply, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Switch a tool's heaters off, except any that another selected tool uses
    /// </summary>
    /// <remarks>RepRapFirmware's <c>Tool::HeatersToOff</c>. The caller must not hold the object model lock</remarks>
    public async ValueTask HeatersToOffAsync(int toolNumber, CancellationToken cancellationToken)
    {
        List<int> heaters = [];
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (Find(toolNumber) is Tool tool)
            {
                heaters.AddRange(tool.Heaters.Where(heaterNumber => !IsHeaterUsedByDifferentCurrentTool(heaterNumber, toolNumber)));
            }
        }
        foreach (int heaterNumber in heaters)
        {
            await heatManager.SwitchOffAsync(heaterNumber, cancellationToken);
        }
    }

    /// <summary>
    /// Switch a tool's heaters to their active temperatures and make the tool active
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::Activate</c>, which also stops the tool's spindle and gives it the tool's RPM to start
    /// at. The tool must already be the selected tool. The caller must not hold the object model lock
    /// </remarks>
    public async ValueTask ActivateAsync(int toolNumber, CancellationToken cancellationToken)
    {
        await HeatersToActiveOrStandbyAsync(toolNumber, true, cancellationToken);
        await StopSpindleAsync(toolNumber, restoreToolRpm: true, cancellationToken);
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(toolNumber) is Tool tool)
            {
                tool.State = ToolState.Active;
            }
        }
    }

    /// <summary>
    /// Switch a tool's heaters to their standby temperatures and put the tool on standby
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::Standby</c>, which also stops the tool's spindle. The caller must not hold the object
    /// model lock
    /// </remarks>
    public async ValueTask StandbyAsync(int toolNumber, CancellationToken cancellationToken)
    {
        await HeatersToActiveOrStandbyAsync(toolNumber, false, cancellationToken);
        await StopSpindleAsync(toolNumber, restoreToolRpm: false, cancellationToken);
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(toolNumber) is Tool tool)
            {
                tool.State = ToolState.Standby;
            }
        }
    }

    /// <summary>
    /// Stop a tool's spindle, if it has one, as a tool change does
    /// </summary>
    /// <param name="toolNumber">The tool</param>
    /// <param name="restoreToolRpm">Whether the spindle then takes the tool's RPM as the speed it starts at</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// <c>Tool::Activate</c> and <c>Tool::Standby</c>, following the NIST M6 rule that the spindle is stopped once a
    /// tool change is complete. What the spindle's boards say is reported rather than failing the tool change, as a
    /// heater's is. The caller must not hold the object model lock
    /// </remarks>
    private async ValueTask StopSpindleAsync(int toolNumber, bool restoreToolRpm, CancellationToken cancellationToken)
    {
        int spindleNumber, toolRpm;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (Find(toolNumber) is not Tool { Spindle: >= 0 } tool)
            {
                return;
            }
            spindleNumber = tool.Spindle;
            toolRpm = tool.SpindleRpm;
        }

        Message reply = await spindleManager.StopAsync(spindleNumber, cancellationToken);
        if (reply.Succeeded() && restoreToolRpm)
        {
            reply = await spindleManager.SetConfiguredRpmAsync(spindleNumber, toolRpm, updateCurrentRpm: false, cancellationToken);
        }
        if (reply.Type != MessageType.Success)
        {
            await eventLogger.LogOutputAsync(reply, cancellationToken);
        }
    }

    /// <summary>
    /// Check a tool definition, as RepRapFirmware's <c>Tool::Create</c> does before it builds the tool
    /// </summary>
    /// <param name="definition">What M563 asked for</param>
    /// <returns>Why the tool cannot be created, or null if it can</returns>
    /// <remarks>
    /// Heaters and fans are only range-checked, so a tool may name ones config.g has not created yet. The caller must
    /// hold the object model lock
    /// </remarks>
    public string? Validate(ToolDefinition definition)
    {
        foreach (int extruder in definition.Extruders)
        {
            if (extruder < 0 || extruder >= model.Move.Extruders.Count)
            {
                return "bad drive number";
            }
        }

        foreach (int heaterNumber in definition.Heaters)
        {
            if (heaterNumber < 0 || heaterNumber >= Heat.HeatManager.MaxHeaters)
            {
                return "bad heater number";
            }
            HeaterFunction function = heatManager.GetHeaterFunction(heaterNumber);
            if (function is HeaterFunction.Bed or HeaterFunction.Chamber)
            {
                return $"heater {heaterNumber} is already assigned as a {((function == HeaterFunction.Bed) ? "bed" : "chamber")} heater";
            }
        }

        if (definition.Spindle > -1)
        {
            if (definition.Spindle >= Spindles.SpindleManager.MaxSpindles)
            {
                return "bad spindle number";
            }
            if (spindleManager.Find(definition.Spindle) is null)
            {
                return "unconfigured spindle";
            }
        }
        return null;
    }

    /// <summary>
    /// Create a tool and add it to <c>tools[]</c>, giving its heaters the tool function
    /// </summary>
    /// <param name="definition">What M563 asked for</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Why the tool was refused, or null if it was created</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::Create</c> and <c>Tool::AddTool</c>. Any tool with the same number must already have
    /// been deleted. The caller must not hold the object model lock, and must have brought the machine to standstill
    /// </remarks>
    public async ValueTask<string?> CreateAsync(ToolDefinition definition, CancellationToken cancellationToken)
    {
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Validate(definition) is string refusal)
            {
                return refusal;
            }

            Tool tool = new()
            {
                Number = definition.Number,
                Name = definition.Name ?? string.Empty,
                FilamentExtruder = (definition.FilamentExtruder >= 0 && definition.FilamentExtruder < MotionLimits.MaxExtruders)
                                   ? definition.FilamentExtruder : -1,
                Spindle = definition.Spindle,
                SpindleRpm = 0,
                State = ToolState.Off
            };
            tool.Retraction.Length = DefaultRetractLength;
            tool.Retraction.Speed = tool.Retraction.UnretractSpeed = DefaultRetractSpeed;

            // The initial mix ratio is 1:0:0
            for (int index = 0; index < definition.Extruders.Count; index++)
            {
                tool.Extruders.Add(definition.Extruders[index]);
                tool.Mix.Add((index == 0) ? 1.0f : 0.0f);
            }
            foreach (int heaterNumber in definition.Heaters)
            {
                tool.Heaters.Add(heaterNumber);
                tool.Active.Add(Heat.HeatManager.AbsoluteZero);
                tool.Standby.Add(Heat.HeatManager.AbsoluteZero);
                tool.FeedForwardPwm.Add(0.0f);
                tool.FeedForwardTemp.Add(0.0f);
            }
            foreach (int fan in definition.Fans)
            {
                tool.Fans.Add(fan);
            }

            // The axis maps in the order the object model documents: X, then Y, then Z
            tool.Axes.Add([.. definition.XMap]);
            tool.Axes.Add([.. definition.YMap]);
            tool.Axes.Add([.. definition.ZMap]);

            // One offset per axis, so that the transform can index it by axis without a bounds check on every move
            for (int axis = 0; axis < model.Move.Axes.Count; axis++)
            {
                tool.Offsets.Add(0.0f);
            }

            // TODO RRF's Tool::Create also gives the filament extruder the filament loaded in it, from the Filament
            // instance shared by every tool on that extruder (filaments.csv); that needs the filament subsystem (M701-M703)
            model.Tools.SetAt(definition.Number, tool);
        }

        // Heat::SetAsToolHeater
        foreach (int heaterNumber in definition.Heaters)
        {
            await heatManager.SetFunctionAsync(heaterNumber, HeaterFunction.Tool, cancellationToken);
        }
        return null;
    }

    /// <summary>
    /// Delete a tool, deselecting it first if it is the current tool and then switching its heaters off
    /// </summary>
    /// <param name="toolNumber">The tool, which need not exist</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <remarks>
    /// <para>
    /// RepRapFirmware's <c>GCodes::ManageTool</c>, which deselects the tool without running any tool change macro
    /// (<c>MovementState::SelectTool(-1)</c>, which puts it on standby), and <c>Tool::DeleteTool</c>, which switches
    /// off every heater of the tool. <c>tools[]</c> then ends at the highest-numbered tool left.
    /// </para>
    /// <para>
    /// The caller must not hold the object model lock, and must have brought the machine to standstill: the offsets a
    /// tool carries are part of the transform every queued move was planned against
    /// </para>
    /// </remarks>
    public async ValueTask DeleteAsync(int toolNumber, CancellationToken cancellationToken)
    {
        bool selected;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            selected = model.State.CurrentTool == toolNumber;
        }
        if (selected)
        {
            await SelectToolAsync(NoTool, simulating: false, cancellationToken);
        }

        List<int> heaters = [];
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(toolNumber) is not Tool tool)
            {
                return;
            }
            heaters.AddRange(tool.Heaters);
            model.Tools.ClearAt(toolNumber, trim: true);
        }

        foreach (int heaterNumber in heaters)
        {
            await heatManager.SwitchOffAsync(heaterNumber, cancellationToken);
        }
    }

    /// <summary>
    /// Set the speed a tool's spindle turns at, and the running spindle's speed if the tool is the current one
    /// </summary>
    /// <param name="toolNumber">The tool, which need not exist</param>
    /// <param name="rpm">The speed, where 0 stops the spindle</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An error if the speed is outside the spindle's range or a board refused it</returns>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::SetSpindleRpm</c>, which does nothing for a tool without a spindle. The caller must not
    /// hold the object model lock
    /// </remarks>
    public async ValueTask<Message> SetSpindleRpmAsync(int toolNumber, int rpm, CancellationToken cancellationToken)
    {
        int spindleNumber;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(toolNumber) is not Tool { Spindle: > -1 } tool)
            {
                return new Message();
            }
            spindleNumber = tool.Spindle;

            if (rpm != 0)
            {
                if (spindleManager.Find(spindleNumber) is not Spindle spindle || !Spindles.SpindleManager.IsValidRpm(spindle, rpm))
                {
                    return new Message(MessageType.Error, "Requested spindle RPM out of range");
                }
                tool.SpindleRpm = rpm;
                if (model.State.CurrentTool != toolNumber)
                {
                    return new Message();
                }
            }
            else
            {
                tool.SpindleRpm = 0;
            }
        }

        if (rpm != 0)
        {
            return await spindleManager.SetConfiguredRpmAsync(spindleNumber, rpm, updateCurrentRpm: true, cancellationToken);
        }

        // Stopping applies to the spindle whichever tool is current, and clears the speed it would start at
        Message reply = await spindleManager.StopAsync(spindleNumber, cancellationToken);
        return reply.Succeeded()
            ? await spindleManager.SetConfiguredRpmAsync(spindleNumber, 0, updateCurrentRpm: false, cancellationToken)
            : reply;
    }

    /// <summary>
    /// Set or report a tool's offsets, temperatures, spindle speed and heater state, as G10 and M568 do
    /// </summary>
    /// <param name="code">The code, whose P names the tool, or the current tool without it</param>
    /// <param name="which">Which of the two codes it is, which decides what it may set and what it reports</param>
    /// <param name="simulating">Whether the code is part of a simulation, which sets the offsets and heater states only</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The report, or an error if a setting was refused</returns>
    /// <remarks>
    /// <para>
    /// RepRapFirmware's <c>GCodes::SetOrReportOffsets</c>. Only G10 sets offsets, from the visible axis letters, and
    /// only M568 sets the spindle speed (F) and the heater state (A); both set the standby (R) and active (S)
    /// temperatures, one per heater of the tool, a single value standing for all of them. With none of these it reports.
    /// </para>
    /// <para>
    /// Every parameter is read before anything is set, so a code refused while reading changes nothing. The offsets
    /// move what the selected tool's position is called, not the machine. The caller must not hold the object model lock
    /// </para>
    /// </remarks>
    public async ValueTask<Message> SetOrReportSettingsAsync(Commands.Code code, ToolSettingsCode which, bool simulating, CancellationToken cancellationToken)
    {
        int toolNumber;
        float[]? active = null, standby = null;
        uint? spindleRpm = null;
        ToolHeaterState? heaterState = null;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Tool tool = GetSpecifiedOrCurrent(code);
            toolNumber = tool.Number;

            List<(int Axis, float Offset)> offsets = [];
            if (which == ToolSettingsCode.G10)
            {
                float unitScale = Motion.MoveInterpreter.UnitScale(model.Inputs[code.Channel]);
                for (int axis = 0; axis < Motion.AxisIndices.VisibleCount(model.Move); axis++)
                {
                    Axis axisConfig = model.Move.Axes[axis];
                    if (code.TryGetFloat(axisConfig.Letter, out float offset))
                    {
                        // An offset follows G20 as a workplace origin does (rrf-differences.md)
                        offsets.Add((axis, axisConfig.Rotational ? offset : offset * unitScale));
                    }
                }
            }

            // A simulation leaves the temperatures and the spindle speed alone, though they still count as set
            bool seen = offsets.Count > 0;
            int hCount = tool.Heaters.Count;
            if (hCount > 0)
            {
                seen |= simulating ? code.HasParameter('R') : code.TryGetFloatArray('R', hCount, out standby, pad: true);
                seen |= simulating ? code.HasParameter('S') : code.TryGetFloatArray('S', hCount, out active, pad: true);
            }
            if (which == ToolSettingsCode.M568)
            {
                if (tool.Spindle > -1 && code.HasParameter('F'))
                {
                    spindleRpm = simulating ? null : code.GetUInt('F');
                    seen = true;
                }
                if (code.TryGetEnum('A', out ToolHeaterState requested))
                {
                    heaterState = requested;
                    seen = true;
                }
            }

            if (!seen)
            {
                return new Message(MessageType.Success, DescribeSettings(tool, which));
            }

            if (offsets.Count > 0)
            {
                SetOffsets(tool, offsets, fromConfigOverride: code.Flags.HasFlag(DuetAPI.Commands.CodeFlags.IsFromConfigOverride));
            }
        }

        // TODO RRF also writes the command to the event log at LogInfo level once it has changed a setting
        for (int index = 0; standby is not null && index < standby.Length; index++)
        {
            Message reply = await SetToolHeaterTemperatureAsync(toolNumber, index, standby[index], false, cancellationToken);
            if (!reply.Succeeded())
            {
                return reply;
            }
        }
        for (int index = 0; active is not null && index < active.Length; index++)
        {
            Message reply = await SetToolHeaterTemperatureAsync(toolNumber, index, active[index], true, cancellationToken);
            if (!reply.Succeeded())
            {
                return reply;
            }
        }

        if (spindleRpm is uint rpmToSet)
        {
            Message reply = await SetSpindleRpmAsync(toolNumber, (int)Math.Min(rpmToSet, int.MaxValue), cancellationToken);
            if (!reply.Succeeded())
            {
                return reply;
            }
        }

        // A sets the heaters, not the tool's state
        switch (heaterState)
        {
            case ToolHeaterState.Off:
                await HeatersToOffAsync(toolNumber, cancellationToken);
                break;
            case ToolHeaterState.Standby:
                await HeatersToActiveOrStandbyAsync(toolNumber, false, cancellationToken);
                break;
            case ToolHeaterState.Active:
                await HeatersToActiveOrStandbyAsync(toolNumber, true, cancellationToken);
                break;
        }
        return new Message();
    }

    /// <summary>
    /// Set some of a tool's offsets, and bring the user position into step if it is the selected tool
    /// </summary>
    /// <param name="tool">The tool</param>
    /// <param name="offsets">Each axis and its offset, in mm or degrees</param>
    /// <param name="fromConfigOverride">Whether config-override.g set them, which M500 then has to write back</param>
    /// <remarks>
    /// RepRapFirmware's <c>Tool::SetOffset</c>, then <c>ToolOffsetInverseTransform</c>: the machine has not moved, so it
    /// is what its position is called that follows. The caller must hold the object model write lock
    /// </remarks>
    private void SetOffsets(Tool tool, IEnumerable<(int Axis, float Offset)> offsets, bool fromConfigOverride)
    {
        using (planner.Lock())
        {
            while (tool.Offsets.Count < model.Move.Axes.Count)
            {
                tool.Offsets.Add(0.0f);
            }
            foreach ((int axis, float offset) in offsets)
            {
                tool.Offsets[axis] = offset;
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

    /// <summary>
    /// Report a tool's settings, as G10 P and M568 P with nothing else do
    /// </summary>
    /// <remarks>RepRapFirmware's report from <c>GCodes::SetOrReportOffsets</c>. The caller must hold the object model lock</remarks>
    private string DescribeSettings(Tool tool, ToolSettingsCode which)
    {
        StringBuilder builder = new();
        builder.Append(CultureInfo.InvariantCulture, $"Tool {tool.Number}");
        char separator = ':';
        if (which == ToolSettingsCode.G10)
        {
            builder.Append(": offsets");
            for (int axis = 0; axis < Motion.AxisIndices.VisibleCount(model.Move); axis++)
            {
                float offset = (axis < tool.Offsets.Count) ? tool.Offsets[axis] : 0.0f;
                builder.Append(CultureInfo.InvariantCulture, $" {model.Move.Axes[axis].Letter}{offset:F3}");
            }
            separator = ',';
        }
        if (tool.Heaters.Count > 0)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{separator} active/standby temperature(s)");
            separator = ',';
            for (int heater = 0; heater < tool.Heaters.Count; heater++)
            {
                float activeTemperature = (heater < tool.Active.Count) ? tool.Active[heater] : 0.0f;
                float standbyTemperature = (heater < tool.Standby.Count) ? tool.Standby[heater] : 0.0f;
                builder.Append(CultureInfo.InvariantCulture, $" {activeTemperature:F1}/{standbyTemperature:F1}");
            }
        }
        if (which == ToolSettingsCode.M568 && tool.Spindle > -1)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{separator} spindle {tool.Spindle}@{tool.SpindleRpm}rpm");
        }
        return builder.ToString();
    }

    /// <summary>
    /// Change the tool, as a T-code does: run the tool change macros around deselecting the old tool and selecting the new one
    /// </summary>
    /// <param name="channel">Channel the T-code came from</param>
    /// <param name="toolNumber">Tool to select; one that does not exist leaves no tool selected</param>
    /// <param name="parameters">Which of the three macros to run</param>
    /// <param name="simulating">Whether the code is part of a simulation, which selects the tool and does nothing else</param>
    /// <param name="startCode">The code, so the macros inherit its state</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// <para>
    /// RepRapFirmware's <c>GCodes::HandleTcode</c> once the tool number is known, then its <c>toolChange0</c> to
    /// <c>toolChangeComplete</c> states, which M109 shares. The machine's own macros are what know how to change a tool -
    /// park the old one, pick up the new one, purge it - and this sequences them:
    /// </para>
    /// <list type="number">
    /// <item>restore point 2 records the position, the feed rate, the old tool and the fan speed, and the old tool
    /// becomes <c>previousTool</c>, whatever P says; then <c>tfree&lt;n&gt;.g</c> runs for the old tool, with its offsets;</item>
    /// <item>the old tool goes to standby and no tool is selected, so <c>tpre&lt;n&gt;.g</c> runs for the new tool, if
    /// it exists, with no tool's offsets;</item>
    /// <item>the new tool is selected and activated, and <c>tpost&lt;n&gt;.g</c> runs with its offsets;</item>
    /// <item>the channel gets back the feed rate restore point 2 recorded.</item>
    /// </list>
    /// <para>
    /// Each macro falls back to <c>tfree.g</c>, <c>tpre.g</c> or <c>tpost.g</c>, and the machine is brought to a stop
    /// after each. The user position follows each change of tool; the machine does not move. Selecting the tool that is
    /// selected runs none of this and switches its heaters on again, as after a heater fault was cleared
    /// </para>
    /// </remarks>
    public async ValueTask<Message> ChangeToolAsync(DuetAPI.CodeChannel channel, int toolNumber, ToolChangeParameters parameters,
                                                    bool simulating, Commands.Code? startCode, CancellationToken cancellationToken)
    {
        int oldTool;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            oldTool = model.State.CurrentTool;
            SetNextTool(toolNumber);
        }

        // TODO RRF only records the tool in nextTool while the current object is cancelled (M486)
        if (oldTool == toolNumber)
        {
            await SelectToolAsync(toolNumber, simulating, cancellationToken);
            return new Message();
        }
        if (simulating)
        {
            parameters = ToolChangeParameters.None;
        }

        // toolChange0
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            float feedRate = model.Inputs[channel]?.FeedRate ?? DuetAPI.ObjectModel.InputChannel.DefaultFeedRate;
            using (planner.Lock())
            {
                planner.State.SavePosition(Motion.RestorePoint.ToolChangeNumber, planner.Parameters.SharedAxisCount(model.Move),
                                           feedRate, oldTool, filePosition: null);
                planner.PublishRestorePoints();
            }
            SetPreviousTool(oldTool);
        }

        // TODO RRF takes the Z hop of a firmware-retracted tool off the user position here, which needs G10/G11 retraction
        if (oldTool != NoTool && parameters.HasFlag(ToolChangeParameters.RunFree))
        {
            await RunToolMacroAsync(channel, "tfree", oldTool, startCode, cancellationToken);
        }
        await WaitForStandstillAsync(channel, cancellationToken);

        // toolChange1
        if (oldTool != NoTool)
        {
            if (!simulating)
            {
                await StandbyAsync(oldTool, cancellationToken);
            }
            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                SetCurrentTool(NoTool);
                UpdateCurrentUserPosition();
            }
        }

        bool newToolExists;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            newToolExists = Find(toolNumber) is not null;
        }
        if (newToolExists && parameters.HasFlag(ToolChangeParameters.RunPre))
        {
            await RunToolMacroAsync(channel, "tpre", toolNumber, startCode, cancellationToken);
        }
        await WaitForStandstillAsync(channel, cancellationToken);

        // toolChange2
        bool selected = await SelectToolAsync(toolNumber, simulating, cancellationToken);
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            UpdateCurrentUserPosition();
        }
        if (selected && parameters.HasFlag(ToolChangeParameters.RunPost))
        {
            await RunToolMacroAsync(channel, "tpost", toolNumber, startCode, cancellationToken);
        }
        await WaitForStandstillAsync(channel, cancellationToken);

        // toolChangeComplete restores the feed rate and deliberately leaves the fan speed for the new tool
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            float feedRate;
            using (planner.Lock())
            {
                feedRate = planner.State.RestorePoints[Motion.RestorePoint.ToolChangeNumber].FeedRate;
            }
            if (model.Inputs[channel] is InputChannel input)
            {
                input.FeedRate = feedRate;
            }
        }
        return new Message();
    }

    /// <summary>
    /// Make a tool the selected one, putting the one it replaces on standby and activating it
    /// </summary>
    /// <param name="toolNumber">The tool; one that does not exist leaves no tool selected</param>
    /// <param name="simulating">Whether only the selection changes, leaving the heaters, spindles and tool states alone</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Whether a tool is now selected</returns>
    /// <remarks>
    /// RepRapFirmware's <c>MovementState::SelectTool</c>, which runs no macro, records no restore point and leaves the
    /// user position to the caller. The caller must not hold the object model lock
    /// </remarks>
    public async ValueTask<bool> SelectToolAsync(int toolNumber, bool simulating, CancellationToken cancellationToken)
    {
        int oldTool;
        bool exists;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            oldTool = model.State.CurrentTool;
            exists = Find(toolNumber) is not null;
        }

        if (!simulating && oldTool != NoTool && oldTool != toolNumber)
        {
            await StandbyAsync(oldTool, cancellationToken);
        }

        // Selected before it is activated, so that its heaters count as the current tool's
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            SetCurrentTool(exists ? toolNumber : NoTool);
        }
        if (!simulating && exists)
        {
            await ActivateAsync(toolNumber, cancellationToken);
        }
        return exists;
    }

    /// <summary>
    /// Say which tool is selected, in <c>state</c> and in the motion system
    /// </summary>
    /// <remarks>The caller must hold the object model write lock</remarks>
    private void SetCurrentTool(int toolNumber)
    {
        model.State.CurrentTool = toolNumber;
        model.GetOrCreateMotionSystem().CurrentTool = toolNumber;
    }

    /// <summary>
    /// Say which tool a tool change is selecting, in the motion system and in the deprecated <c>state.nextTool</c>
    /// </summary>
    /// <remarks>RepRapFirmware's <c>ms.newToolNumber</c>. The caller must hold the object model write lock</remarks>
    private void SetNextTool(int toolNumber)
    {
#pragma warning disable CS0618
        model.State.NextTool = toolNumber;
#pragma warning restore CS0618
        model.GetOrCreateMotionSystem().NextTool = toolNumber;
    }

    /// <summary>
    /// Say which tool the last tool change replaced, in the motion system and in the deprecated <c>state.previousTool</c>
    /// </summary>
    /// <remarks>RepRapFirmware's <c>MovementState::SetPreviousToolNumber</c>. The caller must hold the object model write lock</remarks>
    private void SetPreviousTool(int toolNumber)
    {
#pragma warning disable CS0618
        model.State.PreviousTool = toolNumber;
#pragma warning restore CS0618
        model.GetOrCreateMotionSystem().PreviousTool = toolNumber;
    }

    /// <summary>
    /// Bring the user position into step with the selected tool's offsets and axis map
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's <c>GCodes::UpdateCurrentUserPosition</c> after a change of tool: the machine has not moved, so
    /// what its position is called follows the tool. The caller must hold the object model write lock
    /// </remarks>
    private void UpdateCurrentUserPosition()
    {
        using (planner.Lock())
        {
            moveInterpreter.SyncInterpreterToCoords();
            planner.PublishCommittedPosition();
        }
    }

    /// <summary>
    /// Wait for the moves a tool change macro made to finish
    /// </summary>
    /// <remarks>RepRapFirmware's <c>LockCurrentMovementSystemAndWaitForStandstill</c> between the tool change states</remarks>
    private async ValueTask WaitForStandstillAsync(DuetAPI.CodeChannel channel, CancellationToken cancellationToken)
    {
        if (!await codeProcessor.WaitForStandstillAsync(channel, cancellationToken))
        {
            throw new OperationCanceledException();
        }
    }

    /// <summary>
    /// Run one of the tool change macros, or the generic one where the tool has none of its own
    /// </summary>
    /// <remarks>
    /// RepRapFirmware tries <c>tfree&lt;n&gt;.g</c> and then <c>tfree.g</c>, and the same for tpre and tpost. Neither being
    /// there is not an error: a machine with one tool and nothing to park has no use for tfree.g
    /// </remarks>
    private async ValueTask RunToolMacroAsync(DuetAPI.CodeChannel channel, string prefix, int toolNumber,
                                              Commands.Code? startCode, CancellationToken cancellationToken)
    {
        if (!await macroRunner.TryRunAsync(channel, $"{prefix}{toolNumber}.g", startCode, cancellationToken: cancellationToken)
            && !await macroRunner.TryRunAsync(channel, $"{prefix}.g", startCode, cancellationToken: cancellationToken))
        {
            logger.LogDebug("No {Prefix} macro for tool {Tool}", prefix, toolNumber);
        }
    }
}
