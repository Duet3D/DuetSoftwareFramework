using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;

namespace DuetControlServer.Ports;

/// <summary>
/// The general-purpose outputs a machine has, and what they are driven to
/// </summary>
/// <remarks>
/// <para>
/// Ported from the parts of RepRapFirmware's <c>IoPort</c> handling that a main board with no I/O of
/// its own still needs. A general-purpose output is a PWM pin on an expansion board: this side says
/// what it should be driven to and the board drives it.
/// </para>
/// <para>
/// It is a layer rather than a feature. M42 sets one directly, M280 addresses one as a servo, and a
/// spindle is three of them - RepRapFirmware has no spindle message on the CAN bus at all, so a
/// remote spindle is a PWM port, an on/off port and a direction port driven together
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="linkInterface">Link interface, for the CAN messages a port is driven with</param>
public sealed class GpioManager(Model.ObjectModel model, LinkInterface linkInterface) : IRemoteDeviceSet<GpOutputPort>
{
    /// <summary>
    /// Highest general-purpose output number a machine may have
    /// </summary>
    /// <remarks>CANlib's <c>MaxGpOutPorts</c>, through the CAN message schema</remarks>
    public const int MaxGpOutPorts = CanLimits.MaxGpOutPorts;

    /// <summary>
    /// Highest general-purpose input number a machine may have
    /// </summary>
    /// <remarks>CANlib's <c>MaxGpInPorts</c>, through the CAN message schema</remarks>
    public const int MaxGpInPorts = CanLimits.MaxGpInPorts;

    /// <summary>
    /// The board that carries an output
    /// </summary>
    /// <param name="portNumber">The output</param>
    /// <param name="board">Receives the CAN address</param>
    /// <returns>True if the output is on a board that can drive it</returns>
    /// <remarks>
    /// Read from <c>state.gpOut[].port</c>. The number the board knows the port by is the number this
    /// side addresses it by, because that is the number M950 gave it. The caller must hold the object
    /// model lock
    /// </remarks>
    public bool TryGetBoard(int portNumber, out byte board)
    {
        board = CanId.MasterAddress;
        GpOutputPort? port = portNumber >= 0 && portNumber < model.State.GpOut.Count
                             ? model.State.GpOut[portNumber]
                             : null;
        if (port?.Port is not string name)
        {
            return false;
        }

        board = IoPorts.RemoveBoardAddress(name, out _);
        return !CanAddresses.HasNoHardware(board);
    }

    /// <inheritdoc/>
    /// <remarks>An output is released before it is reassigned (<c>GpOutputPort::Configure</c>)</remarks>
    public PortRelease Release => PortRelease.BeforeReassigning;

    /// <summary>
    /// Find an output by number
    /// </summary>
    /// <param name="portNumber">The number</param>
    /// <returns>The output, or null if there is none</returns>
    /// <remarks>The caller must hold the object model lock</remarks>
    public GpOutputPort? Find(int portNumber) => portNumber >= 0 ? model.State.GpOut.GetAt(portNumber) : null;

    /// <inheritdoc/>
    public string? PortOf(GpOutputPort port) => port.Port;

    /// <summary>
    /// Take an output out of the object model
    /// </summary>
    /// <param name="portNumber">The number</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public void Remove(int portNumber) => model.State.GpOut.ClearAt(portNumber);

    /// <inheritdoc/>
    /// <remarks><c>GpOutputPort::Configure</c> sends the port number and <see cref="IoPorts.NoPortName"/></remarks>
    public ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
        => SendM950Async(claim, IoPorts.NoPortName, frequency: null, isServo: null, cancellationToken);

    /// <summary>
    /// Send a board the M950 that assigns, changes or reports one of its outputs
    /// </summary>
    /// <param name="claim">The output's port on its board, under the number the board knows it by</param>
    /// <param name="port">Port to assign, or null to leave the board's assignment alone</param>
    /// <param name="frequency">PWM frequency in Hz, or null not to change it</param>
    /// <param name="isServo">Whether the port is driven as a servo, or null not to say</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board replied</returns>
    /// <remarks>
    /// <c>GpOutputPort::Configure</c> sends P, Q, S and C to assign a port, P and Q to change its
    /// frequency and P alone to report it. The board reads P as the port number and S as the servo
    /// flag, so an <c>M950 S</c> cannot be passed through as written
    /// </remarks>
    public ValueTask<Message> SendM950Async(PortClaim claim, string? port, int? frequency, bool? isServo,
                                            CancellationToken cancellationToken)
    {
        CanMessageM950Gpio message = default;
        message.P = (ushort)claim.Number;
        message.Q = (ushort?)frequency;
        message.S = isServo is bool servo ? (byte)(servo ? 1 : 0) : null;
        message.C = port;
        return new(linkInterface.SendCanRequestAsync(claim.Board, in message, cancellationToken));
    }

    /// <summary>
    /// Make room for an output in the object model
    /// </summary>
    /// <param name="portNumber">The number</param>
    /// <returns>The port</returns>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public GpOutputPort Create(int portNumber)
    {
        return model.State.GpOut.SetAt(portNumber, new GpOutputPort());
    }

    /// <summary>
    /// Drive an output
    /// </summary>
    /// <param name="portNumber">The output</param>
    /// <param name="pwm">Duty cycle, 0 to 1</param>
    /// <param name="isServo">Whether the value is a servo position rather than a duty cycle</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said, or a refusal if the output could not be driven at all</returns>
    /// <remarks>
    /// A servo and a plain output are the same pin driven two ways, which is why one message carries
    /// both: RepRapFirmware distinguishes them so that a servo's pulse width is interpreted against
    /// its own range rather than as a fraction of full scale
    /// </remarks>
    public async ValueTask<Message> WriteAsync(int portNumber, float pwm, bool isServo,
                                               CancellationToken cancellationToken)
    {
        byte board;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (!TryGetBoard(portNumber, out board))
            {
                return new Message(MessageType.Error, $"Output {portNumber} is not configured");
            }
            model.State.GpOut[portNumber]!.Pwm = pwm;
        }

        CanMessageWriteGpio message = new()
        {
            PortNumber = (byte)portNumber,
            Pwm = pwm,
            IsServo = isServo
        };
        return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
    }
}
