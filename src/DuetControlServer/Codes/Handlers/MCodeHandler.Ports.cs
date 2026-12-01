using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Expansion;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using DuetControlServer.Ports;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// The M-codes that create and drive general-purpose I/O
/// </summary>
/// <remarks>
/// A layer rather than a feature: M42 sets an output, M280 addresses one as a servo, and a spindle is
/// three of them driven together. RepRapFirmware has no spindle message on the CAN bus, so this is
/// what a remote spindle is built out of
/// </remarks>
internal partial class MCodeHandler
{
    /// <summary>Shortest pulse a servo is driven with, and the value below which M280 S is an angle (in us)</summary>
    /// <remarks>RepRapFirmware's <c>GCodes::MinServoPulseWidth</c></remarks>
    private const float MinServoPulseWidth = 544.0f;

    /// <summary>Longest pulse a servo is driven with (in us)</summary>
    /// <remarks>RepRapFirmware's <c>GCodes::MaxServoPulseWidth</c></remarks>
    private const float MaxServoPulseWidth = 2400.0f;

    /// <summary>Angle the longest pulse stands for, and the most M280 S can ask for (in degrees)</summary>
    /// <remarks>RepRapFirmware's GCodes2.cpp case 280</remarks>
    private const float MaxServoAngle = 180.0f;

    /// <summary>Seconds in a microsecond, for turning a pulse width into a duty cycle</summary>
    private const float MicrosecondsToSeconds = 1.0e-6f;

    /// <summary>Lowest and highest PWM frequency a port can be given (in Hz)</summary>
    /// <remarks>RepRapFirmware's <c>GCodeBuffer::GetPwmFrequency</c>, which constrains to the range of a <c>PwmFrequency</c></remarks>
    private const uint MinPwmFrequency = 1, MaxPwmFrequency = ushort.MaxValue;

    /// <summary>
    /// Read a PWM frequency, clamped to the range a port can be given rather than refused
    /// </summary>
    /// <param name="code">The code</param>
    /// <param name="letter">Letter of the frequency</param>
    /// <param name="frequency">Receives the frequency in Hz</param>
    /// <returns>True if the code carries the letter</returns>
    /// <remarks>RepRapFirmware's <c>GCodeBuffer::GetPwmFrequency</c></remarks>
    private static bool TryGetPwmFrequency(Commands.Code code, char letter, out int frequency)
    {
        if (!code.TryGetUInt(letter, out uint value))
        {
            frequency = 0;
            return false;
        }
        frequency = (int)Math.Clamp(value, MinPwmFrequency, MaxPwmFrequency);
        return true;
    }

    /// <summary>
    /// M950 P or S: create, move, delete, change or report a general-purpose output or a servo
    /// </summary>
    /// <remarks>
    /// <c>GpOutputPort::Configure</c> (GpOutPort.cpp). The two differ only in how the value written to
    /// them is interpreted, so they are one port created two ways. The old pin is released before a new
    /// one is claimed, and a board that will not release it is a warning. An output with no pin takes a
    /// frequency without comment and reports that it has none
    /// </remarks>
    private async ValueTask<Message> HandleCreateOutputAsync(Commands.Code code, bool isServo,
                                                             CancellationToken cancellationToken)
    {
        char letter = isServo ? 'S' : 'P';
        int portNumber = (int)code.GetUInt(letter, max: GpioManager.MaxGpOutPorts - 1);
        bool seenFrequency = TryGetPwmFrequency(code, 'Q', out int frequency);

        if (IoPorts.TryGetPortName(code, 'C', out string? port))
        {
            if (!seenFrequency)
            {
                frequency = isServo ? GpOutputPort.DefaultServoFrequency : GpOutputPort.DefaultFrequency;
            }
            return await remoteDevices.AssignAsync(gpioManager, portNumber, port, "Output port",
                (claim, token) => gpioManager.SendM950Async(claim, claim.Port, frequency, isServo, token),
                () =>
                {
                    // Kept on this side as well, because M280 turns a pulse width into a duty cycle with it
                    GpOutputPort created = gpioManager.Create(portNumber);
                    created.Port = port;
                    created.Freq = frequency;
                    created.Servo = isServo;
                },
                cancellationToken);
        }

        if (seenFrequency)
        {
            return await remoteDevices.RequestAsync(gpioManager, portNumber, new Message(),
                (claim, token) => gpioManager.SendM950Async(claim, port: null, frequency, isServo: null, token),
                output => output.Freq = frequency,
                cancellationToken);
        }

        return await remoteDevices.RequestAsync(gpioManager, portNumber,
            new Message(MessageType.Success, $"GPIO/servo port {portNumber} has no pin"),
            (claim, token) => gpioManager.SendM950Async(claim, port: null, frequency: null, isServo: null, token),
            apply: null, cancellationToken);
    }

    /// <summary>
    /// M950 J: create, move, delete or report a general-purpose input
    /// </summary>
    /// <remarks>
    /// <c>GpInputPort::Configure</c> (GpInPort.cpp). A physical input is a pin its board watches and
    /// reports changes of, and the board answers the request to watch it with the pin's state. A
    /// virtual input follows a Z probe or a filament monitor and needs no board. The old pin is
    /// released before anything else, a virtual input included
    /// </remarks>
    private async ValueTask<Message> HandleCreateInputAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int inputNumber = (int)code.GetUInt('J', max: GpioManager.MaxGpInPorts - 1);

        if (!IoPorts.TryGetPortName(code, 'C', out string? port))
        {
            return await ReportInputAsync(inputNumber, cancellationToken);
        }

        if (GpInputManager.TryParseVirtual(port, out GpInputManager.VirtualInput virtualInput, out string? error))
        {
            Message released = await remoteDevices.DeleteAsync(gpInputManager, inputNumber, cancellationToken);
            if (error is not null)
            {
                return released.CombinedWith(new Message(MessageType.Error, error));
            }

            using (await model.AccessReadWriteAsync(cancellationToken))
            {
                GpInputPort created = gpInputManager.Create(inputNumber);
                created.Port = port;
                created.Value = GpInputManager.GetState(model, virtualInput) ? 1.0f : 0.0f;
            }
            return released;
        }

        bool active = false;
        ExpansionBoardManager.MonitorCreation? creation = null;
        try
        {
            return await remoteDevices.AssignAsync(gpInputManager, inputNumber, port, "Input port",
                async (claim, token) =>
                {
                    creation = expansionBoardManager.BeginMonitorCreation(claim.Board, GpInputManager.HandleFor(claim.Number));
                    CanResponse response = await gpInputManager.SendCreateAsync(claim, token);
                    active = response.Severity == MessageType.Success && response.Extra != 0;
                    return response.ToMessage();
                },
                () =>
                {
                    GpInputPort created = gpInputManager.Create(inputNumber);
                    created.Port = port;
                    created.Value = creation!.CurrentState(active) ? 1.0f : 0.0f;
                },
                cancellationToken);
        }
        finally
        {
            creation?.Dispose();
        }
    }

    /// <summary>
    /// Report one input, as M950 J with no C does
    /// </summary>
    /// <remarks>
    /// <c>GpInputPort::Configure</c>: the names of a physical input's pin come from its board
    /// (<c>CanInterface::GetHandlePinName</c>), which answers with the pin's state too, and a refusal or
    /// warning from the board is the reply as it is. RepRapFirmware names no pin with nothing at all;
    /// <see cref="IoPorts.NoPortName"/> is what it calls one everywhere else
    /// </remarks>
    private async ValueTask<Message> ReportInputAsync(int inputNumber, CancellationToken cancellationToken)
    {
        Message local;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            GpInputPort? input = gpInputManager.Find(inputNumber);
            if (input?.Port is string port && GpInputManager.TryParseVirtual(port, out GpInputManager.VirtualInput virtualInput, out _))
            {
                string name = virtualInput.Source switch
                {
                    GpInputManager.VirtualSource.Probe => $"probe{virtualInput.Number}",
                    GpInputManager.VirtualSource.FilamentMotion => $"fm{virtualInput.Number}.motion",
                    _ => $"fm{virtualInput.Number}.switch"
                };
                return new Message(MessageType.Success,
                    $"Pin {(virtualInput.Inverted ? "!" : string.Empty)}{name}, active: {FormatActive(GpInputManager.GetState(model, virtualInput))}");
            }
            local = new Message(MessageType.Success, $"Pin {IoPorts.NoPortName}, active: {FormatActive(false)}");
        }

        bool active = false;
        Message reply = await remoteDevices.RequestAsync(gpInputManager, inputNumber, local,
            async (claim, token) =>
            {
                CanResponse response = await gpInputManager.SendReturnPinNameAsync(claim, token);
                active = response.Extra != 0;
                return response.ToMessage();
            },
            input => input.Value = active ? 1.0f : 0.0f,
            cancellationToken);
        return (ReferenceEquals(reply, local) || reply.Type != MessageType.Success)
            ? reply
            : new Message(MessageType.Success, $"Pin {reply.Content}, active: {FormatActive(active)}");

        static string FormatActive(bool state) => state ? "true" : "false";
    }

    /// <summary>
    /// Report one output, as M950 P with no C does
    /// </summary>
    private async ValueTask<Message> ReportOutputAsync(int portNumber, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            GpOutputPort? port = portNumber < model.State.GpOut.Count ? model.State.GpOut[portNumber] : null;
            return port is null
                ? new Message(MessageType.Success, $"Output {portNumber} is not configured")
                : new Message(MessageType.Success, string.Create(CultureInfo.InvariantCulture,
                    $"Output {portNumber} frequency {port.Freq}Hz, PWM {port.Pwm:F2}"));
        }
    }

    /// <summary>
    /// M42: set the value of a general-purpose output
    /// </summary>
    /// <remarks>
    /// S is read the way a fan speed is: at most 1 is a fraction and anything above it is out of
    /// 255, so <c>M42 P0 S255</c> and <c>M42 P0 S1</c> both mean fully on
    /// </remarks>
    private async ValueTask<Message> HandleSetOutputAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (!code.TryGetInt('P', out int portNumber))
        {
            return new Message(MessageType.Error, "Missing output number");
        }
        if (!code.TryGetFloat('S', out float value))
        {
            return await ReportOutputAsync(portNumber, cancellationToken);
        }

        return await gpioManager.WriteAsync(portNumber, GetPwmValue(value), isServo: false, cancellationToken);
    }

    /// <summary>
    /// M280: set a servo position
    /// </summary>
    /// <remarks>
    /// GCodes2.cpp case 280. The value is a pulse width in microseconds where it is large enough to
    /// be one, and an angle otherwise - RepRapFirmware's own rule. What reaches the board is the duty
    /// cycle that width amounts to at the port's refresh frequency, and the servo flag travels with it
    /// so the board drives the pin as a servo rather than as a plain PWM output
    /// </remarks>
    private async ValueTask<Message> HandleServoAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int portNumber = code.GetInt('P', min: 0, max: GpioManager.MaxGpInPorts - 1);
        if (!code.TryGetFloat('S', out float value))
        {
            return await ReportOutputAsync(portNumber, cancellationToken);
        }

        // An S small enough to be an angle is one, and anything else is a pulse width in microseconds
        float pulseWidth;
        if (value < 0.0f)
        {
            // Negative disables the servo, which is a pulse width of nothing at all
            pulseWidth = 0.0f;
        }
        else if (value < MinServoPulseWidth)
        {
            pulseWidth = MathF.Min(value, MaxServoAngle) * ((MaxServoPulseWidth - MinServoPulseWidth) / MaxServoAngle)
                         + MinServoPulseWidth;
        }
        else
        {
            pulseWidth = MathF.Min(value, MaxServoPulseWidth);
        }

        int frequency;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            GpOutputPort? servo = portNumber >= 0 && portNumber < model.State.GpOut.Count
                                  ? model.State.GpOut[portNumber]
                                  : null;
            if (servo is null)
            {
                return new Message(MessageType.Error, $"Output {portNumber} is not configured");
            }
            frequency = servo.Freq;
        }

        // What the port is driven to is the fraction of each refresh period the pulse takes up, which
        // is why the servo's own refresh frequency has to be known on this side
        return await gpioManager.WriteAsync(portNumber, pulseWidth * MicrosecondsToSeconds * frequency,
                                            isServo: true, cancellationToken);
    }
}
