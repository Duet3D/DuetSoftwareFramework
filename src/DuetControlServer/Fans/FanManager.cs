using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;

namespace DuetControlServer.Fans;

/// <summary>
/// The fans a machine has, and what they are asked to run at
/// </summary>
/// <remarks>
/// <para>
/// Ported from the parts of RepRapFirmware's <c>FansManager</c> that deal with remote fans. A fan
/// is a PWM output on an expansion board, and the board is what drives it - including thermostatic
/// control, which is a rule the board applies to sensors it already reads rather than something this
/// side polls and acts on.
/// </para>
/// <para>
/// So this is the configuration and the requested speed. What comes back - the actual PWM and the
/// tacho reading - is written to <c>fans[]</c> by <c>ExpansionBoardManager</c> as the boards report
/// it
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="linkInterface">Link interface, for the CAN messages a fan is driven with</param>
public sealed class FanManager(Model.ObjectModel model, LinkInterface linkInterface) : IRemoteDeviceSet<Fan>
{
    /// <summary>
    /// Highest fan number a machine may have
    /// </summary>
    /// <remarks>
    /// CANlib's <c>MaxFans</c>, through the CAN message schema. A fan number travels the bus inside a
    /// bitmap, so what a board can be told about is what bounds this
    /// </remarks>
    public const int MaxFans = CanLimits.MaxFans;

    /// <summary>
    /// Find a fan by number
    /// </summary>
    /// <param name="fanNumber">The number</param>
    /// <returns>The fan, or null if there is none</returns>
    /// <remarks>The caller must hold the object model lock</remarks>
    public Fan? Find(int fanNumber)
        => model.Fans.GetAt(fanNumber);

    /// <summary>
    /// Make room for a fan number in the object model
    /// </summary>
    /// <param name="fanNumber">The number</param>
    /// <returns>The fan</returns>
    /// <remarks>
    /// The collection is indexed by fan number, so a machine that defines fan 3 and nothing below it
    /// still has four entries. The caller must hold the object model write lock
    /// </remarks>
    public Fan Create(int fanNumber)
    {
        return model.Fans.SetAt(fanNumber, new Fan());
    }

    /// <inheritdoc/>
    /// <remarks>A fan is released by <c>~RemoteFan</c></remarks>
    public PortRelease Release => PortRelease.WithTheDevice;

    /// <inheritdoc/>
    public string? PortOf(Fan fan) => fan.Port;

    /// <summary>
    /// Take a fan out of the object model
    /// </summary>
    /// <param name="fanNumber">The number</param>
    /// <remarks>
    /// The slot is emptied rather than removed, because the collection is indexed by fan number and
    /// closing the gap would renumber every fan above it. RepRapFirmware does the same:
    /// <c>DeleteObject(fans[fanNum])</c> leaves a null in an array of fixed length (FansManager.cpp).
    /// The caller must hold the object model write lock
    /// </remarks>
    public void Remove(int fanNumber)
    {
        model.Fans.ClearAt(fanNumber);
    }

    /// <inheritdoc/>
    /// <remarks><c>~RemoteFan</c> sends the fan number and <see cref="IoPorts.NoPortName"/></remarks>
    public ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
        => SendPortAsync(claim, IoPorts.NoPortName, frequency: null, pulsesPerRev: null, cancellationToken);

    /// <summary>
    /// Send a board the M950 that assigns, changes or reports one of its fans
    /// </summary>
    /// <param name="claim">The fan's port on its board</param>
    /// <param name="port">Port to assign, or null to leave the board's assignment alone</param>
    /// <param name="frequency">PWM frequency in Hz, or null not to change it</param>
    /// <param name="pulsesPerRev">Tacho pulses per revolution, or null not to change it</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board replied</returns>
    /// <remarks>
    /// <c>RemoteFan::ConfigurePort</c> states the whole configuration, defaults included, so the board
    /// runs the fan at what <c>fans[]</c> reports. <c>SetFanParameters</c> carries only what changed
    /// and <c>ReportPortDetails</c> the fan number alone
    /// </remarks>
    public ValueTask<Message> SendPortAsync(PortClaim claim, string? port, int? frequency, float? pulsesPerRev,
                                            CancellationToken cancellationToken)
    {
        CanMessageM950Fan message = default;
        message.F = (ushort)claim.Number;
        message.Q = (ushort?)frequency;
        message.C = port;
        message.K = pulsesPerRev;
        return new(linkInterface.SendCanRequestAsync(claim.Board, in message, cancellationToken));
    }

    /// <summary>
    /// The board that carries a fan
    /// </summary>
    /// <param name="fanNumber">The fan</param>
    /// <param name="board">Receives the CAN address</param>
    /// <returns>True if the fan is on a board that can drive it</returns>
    /// <remarks>
    /// Read from <c>fans[].port</c>, which is where the machine's description of itself lives, so a
    /// fan is addressable for as long as the object model says where it is. The caller must hold the
    /// object model lock
    /// </remarks>
    public bool TryGetBoard(int fanNumber, out byte board)
    {
        board = CanId.MasterAddress;
        if (Find(fanNumber)?.Port is not string port)
        {
            return false;
        }

        board = IoPorts.RemoveBoardAddress(port, out _);
        return !CanAddresses.HasNoHardware(board);
    }

    /// <summary>
    /// Ask a fan to run at a speed
    /// </summary>
    /// <param name="fanNumber">The fan</param>
    /// <param name="pwm">Requested PWM, 0 to 1</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said, or a refusal if the fan could not be driven at all</returns>
    /// <remarks>
    /// An empty success means the fan is running at the speed and there is nothing to report. A
    /// warning means it is running and the board had something to say about it, which the caller
    /// carries back: it is the only sign the user gets
    /// </remarks>
    public async ValueTask<Message> SetSpeedAsync(int fanNumber, float pwm, CancellationToken cancellationToken)
    {
        byte board;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (Find(fanNumber) is not Fan fan)
            {
                return new Message(MessageType.Error, $"Fan {fanNumber} not found");
            }
            if (!TryGetBoard(fanNumber, out board))
            {
                return new Message(MessageType.Error, $"Fan {fanNumber} is not on an expansion board");
            }
            fan.RequestedValue = pwm;
        }

        CanMessageSetFanSpeed message = new()
        {
            FanNumber = (ushort)fanNumber,
            Pwm = pwm
        };
        return await linkInterface.SendCanRequestAsync(board, in message, cancellationToken);
    }
}
