using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Ports;
using DuetControlServer.Spindles;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// The M-codes that create and drive the spindles
/// </summary>
internal partial class MCodeHandler
{
    /// <summary>
    /// M950 R: configure or report a spindle
    /// </summary>
    /// <remarks>
    /// <c>Spindle::Configure</c> (Spindle.cpp). C names up to three ports separated by <c>+</c>: the PWM
    /// output that sets the speed, the on/off (or forward) output and the direction (or reverse) output.
    /// Each is created as a general-purpose output on the board the first port names, and the old ports
    /// are released first. A spindle keeps its other settings when its ports change, and any parameter
    /// makes it configured and stopped. Every parameter is read before anything is changed
    /// </remarks>
    private async ValueTask<Message> HandleCreateSpindleAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int spindleNumber = (int)code.GetUInt('R', max: SpindleManager.MaxSpindles - 1);
        bool seenPort = IoPorts.TryGetPortName(code, 'C', out string? port);
        bool seenFrequency = TryGetPwmFrequency(code, 'Q', out int frequency);
        bool seenPwm = code.TryGetFloatArray('K', SpindleManager.MaxPorts, out float[]? pwmRange);
        bool seenRpm = code.TryGetUIntArray('L', 2, out uint[]? rpmRange);
        bool seenType = code.TryGetEnum('T', out SpindleType type);
        if (!seenPort && !seenFrequency && !seenPwm && !seenRpm && !seenType)
        {
            return await ReportSpindleAsync(spindleNumber, cancellationToken);
        }

        List<Message> replies = [];
        if (port is not null)
        {
            if (!IoPorts.IsNoPort(port) && SpindlePortsOnOtherBoards(port) is string error)
            {
                return new Message(MessageType.Error, error);
            }

            int pwmFrequency;
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                // The PWM output keeps its frequency when it is reassigned, as RepRapFirmware's PwmPort does
                int configured = spindleManager.Find(spindleNumber)?.Frequency ?? 0;
                pwmFrequency = seenFrequency ? frequency : (configured > 0) ? configured : GpOutputPort.DefaultFrequency;
            }

            Message assigned = await remoteDevices.AssignAsync(spindleManager, spindleNumber, port, "Spindle port",
                (claim, token) => gpioManager.SendM950Async(claim, claim.Port,
                    (claim.Number == SpindleManager.PortNumberFor(spindleNumber, 0)) ? pwmFrequency : GpOutputPort.DefaultFrequency,
                    isServo: false, token),
                () =>
                {
                    byte board = IoPorts.RemoveBoardAddress(port, out string localPort);
                    spindleManager.RecordPorts(spindleNumber, port, spindleManager.ClaimsFor(spindleNumber, board, localPort), pwmFrequency);
                },
                cancellationToken);
            if (!assigned.Succeeded())
            {
                return assigned;
            }
            replies.Add(assigned);
        }
        else if (seenFrequency)
        {
            // The PWM output, if the spindle has one, is told the new frequency (PwmPort::SetFrequency)
            Message changed = await remoteDevices.RequestAsync(gpioManager, SpindleManager.PortNumberFor(spindleNumber, 0), new Message(),
                (claim, token) => gpioManager.SendM950Async(claim, port: null, frequency, isServo: null, token),
                output => output.Freq = frequency,
                cancellationToken);
            if (!changed.Succeeded())
            {
                return changed;
            }
            replies.Add(changed);
        }

        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            Spindle spindle = spindleManager.GetOrCreate(spindleNumber);
            if (seenFrequency)
            {
                spindle.Frequency = frequency;
            }
            if (pwmRange is not null)
            {
                if (pwmRange.Length >= 2)
                {
                    spindle.MinPwm = Math.Clamp(pwmRange[0], 0.0f, 1.0f);
                    spindle.MaxPwm = Math.Clamp(pwmRange[1], Math.Max(pwmRange[0], spindle.MinPwm.Value), 1.0f);
                }
                else
                {
                    spindle.MinPwm = SpindleManager.DefaultMinPwm;
                    spindle.MaxPwm = Math.Clamp(pwmRange[0], 0.0f, 1.0f);
                }
                spindle.IdlePwm = (pwmRange.Length == 3) ? Math.Clamp(pwmRange[2], 0.0f, 1.0f) : SpindleManager.DefaultIdlePwm;
            }
            if (rpmRange is not null)
            {
                spindle.Min = (rpmRange.Length == 2) ? (int)Math.Min(rpmRange[0], int.MaxValue) : SpindleManager.DefaultMinRpm;
                spindle.Max = (int)Math.Min(rpmRange[^1], int.MaxValue);
            }
            if (seenType)
            {
                spindle.Type = type;
            }
            spindle.State = SpindleState.Stopped;
        }
        return replies.ToMessage();
    }

    /// <summary>
    /// Why a spindle's ports cannot be used together, or null if they can
    /// </summary>
    /// <param name="ports">Reduced port names</param>
    /// <remarks>
    /// Every port of a spindle is on the board the first one names, and a later port without an
    /// address takes that board. RepRapFirmware puts them all on the main board, which here has no
    /// ports (rrf-differences.md section 1)
    /// </remarks>
    private static string? SpindlePortsOnOtherBoards(string ports)
    {
        string[] names = ports.Split(IoPorts.PortSeparator);
        byte board = IoPorts.RemoveBoardAddress(names[0], out _);
        foreach (string name in names.Skip(1).Take(SpindleManager.MaxPorts - 1))
        {
            byte other = IoPorts.RemoveBoardAddress(name, out string localPort);
            if (localPort.Length == name.Length)
            {
                continue;
            }
            if (!IoPorts.TrySplitPort(name, "Spindle port", out _, out _, out string? error))
            {
                return error;
            }
            if (other != board)
            {
                return $"Spindle port '{name}' is not on board {board}, which the first port names";
            }
        }
        return null;
    }

    /// <summary>
    /// Report one spindle, as M950 R with no other parameter does
    /// </summary>
    /// <remarks>
    /// <c>Spindle::Configure</c>. The ports are named as M950 R gave them, and the PWM output's frequency is
    /// the one it was created with
    /// </remarks>
    private async ValueTask<Message> ReportSpindleAsync(int spindleNumber, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (spindleManager.Find(spindleNumber) is not Spindle { State: not SpindleState.Unconfigured } spindle)
            {
                return new Message(MessageType.Success, $"Spindle {spindleNumber} is not configured");
            }

            StringBuilder builder = new($"Spindle {spindleNumber}: ");
            if (spindle.State is SpindleState.Forward or SpindleState.Reverse)
            {
                builder.Append(CultureInfo.InvariantCulture,
                               $"running {JsonNamingPolicy.CamelCase.ConvertName(spindle.State.ToString())} at {spindle.Current} rpm, ");
            }
            SpindleType type = spindle.Type ?? SpindleType.EnaDir;
            builder.Append(CultureInfo.InvariantCulture, $"type {JsonNamingPolicy.CamelCase.ConvertName(type.ToString())}");

            string[] ports = spindle.Port?.Split(IoPorts.PortSeparator) ?? [];
            bool isEnaDir = type == SpindleType.EnaDir;
            if (ports.Length > 1)
            {
                builder.Append(CultureInfo.InvariantCulture, $", {(isEnaDir ? "enable" : "forward")} pin {ports[1]}");
            }
            if (ports.Length > 2)
            {
                builder.Append(CultureInfo.InvariantCulture, $", {(isEnaDir ? "direction" : "reverse")} pin {ports[2]}");
            }
            if (ports.Length > 0 && gpioManager.Find(SpindleManager.PortNumberFor(spindleNumber, 0)) is GpOutputPort pwm)
            {
                builder.Append(CultureInfo.InvariantCulture, $", rpm pin {ports[0]} frequency {pwm.Freq}Hz");
            }
            builder.Append(CultureInfo.InvariantCulture, $", rpm min {spindle.Min}, max {spindle.Max}");
            return new Message(MessageType.Success, builder.ToString());
        }
    }

    /// <summary>
    /// M3 and M4: start a spindle, or set the laser power
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="reverse">True for M4, which turns counter-clockwise</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The result</returns>
    /// <remarks>
    /// In laser mode M3 sets the power rather than starting a spindle, which is why RepRapFirmware
    /// branches on the machine mode here. Laser mode is not ported, so this is the CNC reading
    /// </remarks>
    private async ValueTask<Message> HandleSpindleOnAsync(Commands.Code code, bool reverse,
                                                          CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (model.State.MachineMode == MachineMode.Laser)
            {
                // M3 in laser mode is a different code sharing a number: S is the beam power for the
                // moves that follow, not a spindle speed
                // TODO set the laser power once there is somewhere for it to go - RawMove has no
                // field for it and the wire format no slot, so accepting S here would record a
                // number that never reaches a move
                return new Message(MessageType.Warning,
                    "Laser power is not supported yet; M3 does nothing in laser mode");
            }
        }

        if (await SpindleForCodeAsync(code, cancellationToken) is not int spindleNumber)
        {
            return new Message(MessageType.Error, "No P parameter and no active tool with spindle");
        }

        Message reply = new();
        if (code.TryGetUInt('S', out uint requested))
        {
            int rpm = (int)Math.Min(requested, int.MaxValue);
            int currentToolNumber;
            using (await model.AccessReadOnlyAsync(cancellationToken))
            {
                currentToolNumber = (toolManager.Current is Tool { Spindle: int toolSpindle } tool && toolSpindle == spindleNumber)
                                    ? tool.Number : -1;
            }

            // The current tool's spindle takes the speed through the tool, which keeps it (Tool::SetSpindleRpm)
            reply = (currentToolNumber >= 0)
                ? await toolManager.SetSpindleRpmAsync(currentToolNumber, rpm, cancellationToken)
                : await spindleManager.SetConfiguredRpmAsync(spindleNumber, rpm, updateCurrentRpm: false, cancellationToken);
            if (!reply.Succeeded())
            {
                return reply;
            }
        }

        return reply.CombinedWith(await spindleManager.SetStateAsync(spindleNumber,
            reverse ? SpindleState.Reverse : SpindleState.Forward, cancellationToken));
    }

    /// <summary>
    /// M5: stop a spindle, the current tool's, or every one
    /// </summary>
    /// <remarks>GCodes2.cpp case 5, which leaves a spindle that is not configured alone</remarks>
    private async ValueTask<Message> HandleSpindleOffAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (await SpindleForCodeAsync(code, cancellationToken) is not int spindleNumber)
        {
            await spindleManager.StopAllAsync(cancellationToken);
            return new Message();
        }

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (spindleManager.Find(spindleNumber) is not { State: not SpindleState.Unconfigured })
            {
                return new Message();
            }
        }
        return await spindleManager.StopAsync(spindleNumber, cancellationToken);
    }

    /// <summary>
    /// The spindle a code addresses: the one P names, or the current tool's
    /// </summary>
    /// <returns>The spindle, or null if P is missing and the current tool has none</returns>
    /// <remarks>GCodes2.cpp cases 3, 4 and 5: <c>GetLimitedUIValue('P', MaxSpindles)</c></remarks>
    private async ValueTask<int?> SpindleForCodeAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (code.TryGetUInt('P', out uint spindleNumber, max: SpindleManager.MaxSpindles - 1))
        {
            return (int)spindleNumber;
        }

        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            return toolManager.Current?.Spindle is int spindle and >= 0 ? spindle : null;
        }
    }
}
