using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using Microsoft.Extensions.Logging;

namespace DuetControlServer.Link;

/// <summary>
/// One port a device holds on an expansion board
/// </summary>
/// <param name="Board">CAN address of the board</param>
/// <param name="Number">Number the board knows the device by</param>
/// <param name="Port">Port name as that board knows it, without the address</param>
public readonly record struct PortClaim(byte Board, int Number, string Port);

/// <summary>
/// How a kind of device gives back the ports it holds
/// </summary>
/// <remarks>
/// RepRapFirmware has two families of device, and they differ in exactly this: a fan, heater, sensor
/// or LED strip is an object whose destructor releases its port, and a general-purpose port is an
/// entry in a fixed table that is released only when it is reassigned
/// </remarks>
public enum PortRelease
{
    /// <summary>
    /// The port is released when the device is destroyed and the board's answer is not read, because
    /// a destructor cannot fail. A device whose port a board refused is destroyed too, so that board
    /// is told to release it as well (<c>~RemoteFan</c>, <c>~RemoteHeater</c>, <c>~RemoteLedStrip</c>)
    /// </summary>
    WithTheDevice,

    /// <summary>
    /// The port is released before it is reassigned, and a board that will not release it is a
    /// warning. A port a board refused was never held, so it is not released
    /// (<c>GpOutputPort::Configure</c>, <c>GpInputPort::Configure</c>)
    /// </summary>
    BeforeReassigning
}

/// <summary>
/// The numbered devices of one kind whose ports are on expansion boards
/// </summary>
/// <typeparam name="TDevice">Object model class of the device</typeparam>
/// <remarks>
/// What <see cref="RemoteDevices"/> needs to know about a kind of device. The object model methods
/// are called with the object model lock held
/// </remarks>
public interface IRemoteDeviceSet<TDevice> where TDevice : class
{
    /// <summary>
    /// How this kind of device gives back its ports
    /// </summary>
    PortRelease Release { get; }

    /// <summary>
    /// Find the device that holds a number
    /// </summary>
    /// <param name="number">Device number</param>
    /// <returns>The device, or null if there is none</returns>
    TDevice? Find(int number);

    /// <summary>
    /// The port a device was assigned, as the object model records it
    /// </summary>
    /// <param name="device">The device</param>
    /// <returns>Its port, or null if it has none</returns>
    string? PortOf(TDevice device);

    /// <summary>
    /// Take the device that holds a number out of the object model
    /// </summary>
    /// <param name="number">Device number</param>
    void Remove(int number);

    /// <summary>
    /// The ports a device holds on its board for a port name
    /// </summary>
    /// <param name="number">Device number</param>
    /// <param name="board">CAN address of the board the port name addressed</param>
    /// <param name="localPort">Port name as that board knows it</param>
    /// <returns>One claim per message the board is sent, in the order they are sent</returns>
    /// <remarks>
    /// One claim under the device's own number, unless the device is built out of several ports that
    /// the board holds separately
    /// </remarks>
    IReadOnlyList<PortClaim> ClaimsFor(int number, byte board, string localPort) => [new PortClaim(board, number, localPort)];

    /// <summary>
    /// Tell a board to release one port
    /// </summary>
    /// <param name="claim">The port</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said</returns>
    ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken);
}

/// <summary>
/// Creating, replacing, deleting, changing and reporting a device whose ports are on expansion boards
/// </summary>
/// <remarks>
/// <para>
/// The one flow every <c>M950</c> device follows, as RepRapFirmware's <c>ConfigureFanPort</c>,
/// <c>ConfigureHeater</c>, <c>GpOutputPort::Configure</c> and their counterparts do: the device that
/// held the number is deleted and its port released before the new one is claimed, so that a pin can
/// move from one device to another; <c>C"nil"</c> stops there; and the new device is recorded only
/// once every board has accepted its port, so a refusal leaves the number empty rather than holding a
/// device no board drives.
/// </para>
/// <para>
/// A device that exists is changed and reported by its board, which holds the pin table and the
/// configuration, and a change is recorded only when the board accepted it
/// </para>
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="logger">Logger</param>
public sealed class RemoteDevices(Model.ObjectModel model, ILogger<RemoteDevices> logger)
{
    /// <summary>
    /// Send one port of a device to its board
    /// </summary>
    /// <param name="claim">The port</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said</returns>
    public delegate ValueTask<Message> PortRequest(PortClaim claim, CancellationToken cancellationToken);

    /// <summary>
    /// Delete the device that holds a number and release its ports
    /// </summary>
    /// <param name="devices">The kind of device</param>
    /// <param name="number">Device number, which need not hold a device</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Empty, or a warning for each port a board would not release</returns>
    /// <remarks>
    /// The device leaves the object model whatever its boards say. A board that cannot be reached or
    /// has already forgotten the port must not keep a device alive here. Once the device is out of
    /// the object model every port is released, even if the code is cancelled
    /// </remarks>
    public async ValueTask<Message> DeleteAsync<TDevice>(IRemoteDeviceSet<TDevice> devices, int number,
                                                         CancellationToken cancellationToken) where TDevice : class
    {
        IReadOnlyList<PortClaim> claims;
        using (await model.AccessReadWriteAsync(cancellationToken))
        {
            if (devices.Find(number) is not TDevice device)
            {
                return new Message();
            }
            claims = ClaimsOf(devices, number, device);
            devices.Remove(number);
        }
        return await ReleaseAsync(devices, claims, claims.Count);
    }

    /// <summary>
    /// Give a device number a port, replacing whatever held the number
    /// </summary>
    /// <param name="devices">The kind of device</param>
    /// <param name="number">Device number</param>
    /// <param name="port">Reduced port name, which may be <see cref="IoPorts.NoPortName"/> to delete the device</param>
    /// <param name="description">What the port is, for a refusal of the port name ("Fan port")</param>
    /// <param name="claimAsync">Sends a board the message that claims one port</param>
    /// <param name="record">Records the new device in the object model, with the write lock held</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the boards said</returns>
    /// <remarks>
    /// The parameters of the code are read before this is called, so that a bad value refuses it with
    /// the old device still whole. A port a board refuses stops the rest, and the ports already
    /// claimed for the device are released again. A claim that throws is a refusal too, and the
    /// exception is passed on once the ports are released. A claim that is cancelled may have reached
    /// its board, so its port is released as well. Once every board has accepted, the device is
    /// recorded even if the code is cancelled, because the boards hold its ports
    /// </remarks>
    public async ValueTask<Message> AssignAsync<TDevice>(IRemoteDeviceSet<TDevice> devices, int number, string port,
                                                         string description, PortRequest claimAsync, Action record,
                                                         CancellationToken cancellationToken) where TDevice : class
    {
        Message released = await DeleteAsync(devices, number, cancellationToken);
        if (IoPorts.IsNoPort(port))
        {
            return released;
        }

        if (!IoPorts.TrySplitPort(port, description, out byte board, out string localPort, out string? error))
        {
            return released.CombinedWith(new Message(MessageType.Error, error));
        }

        IReadOnlyList<PortClaim> claims = devices.ClaimsFor(number, board, localPort);
        List<Message> replies = [released];
        for (int index = 0; index < claims.Count; index++)
        {
            int held = (devices.Release == PortRelease.WithTheDevice) ? index + 1 : index;
            Message reply;
            try
            {
                reply = await claimAsync(claims[index], cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await ReleaseAsync(devices, claims, index + 1);
                throw;
            }
            catch
            {
                await ReleaseAsync(devices, claims, held);
                throw;
            }

            replies.Add(reply);
            if (!reply.Succeeded())
            {
                await ReleaseAsync(devices, claims, held);
                return replies.ToMessage();
            }
        }

        using (await model.AccessReadWriteAsync())
        {
            record();
        }
        return replies.ToMessage();
    }

    /// <summary>
    /// Send the board of an existing device a request about it: a change, or a request for a report
    /// </summary>
    /// <param name="devices">The kind of device</param>
    /// <param name="number">Device number</param>
    /// <param name="missing">The result if no device holds the number</param>
    /// <param name="requestAsync">Sends the request to the device's board</param>
    /// <param name="apply">Records the change in the object model with the write lock held, or null for a report</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said</returns>
    /// <remarks>
    /// The change is recorded only when the board accepted it, so the object model keeps what the
    /// board still has (<c>RemoteFan::SetFanParameters</c>, <c>GpOutputPort::Configure</c>), and then
    /// even if the code is cancelled
    /// </remarks>
    public async ValueTask<Message> RequestAsync<TDevice>(IRemoteDeviceSet<TDevice> devices, int number, Message missing,
                                                          PortRequest requestAsync, Action<TDevice>? apply,
                                                          CancellationToken cancellationToken) where TDevice : class
    {
        TDevice device;
        PortClaim claim;
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            if (devices.Find(number) is not TDevice found || ClaimsOf(devices, number, found) is not [PortClaim first, ..])
            {
                return missing;
            }
            device = found;
            claim = first;
        }

        Message reply = await requestAsync(claim, cancellationToken);
        if (apply is not null && reply.Succeeded())
        {
            using (await model.AccessReadWriteAsync())
            {
                if (ReferenceEquals(devices.Find(number), device))
                {
                    apply(device);
                }
            }
        }
        return reply;
    }

    /// <summary>
    /// The ports a device in the object model holds
    /// </summary>
    /// <remarks>The caller must hold the object model lock</remarks>
    private static IReadOnlyList<PortClaim> ClaimsOf<TDevice>(IRemoteDeviceSet<TDevice> devices, int number, TDevice device)
        where TDevice : class
    {
        if (devices.PortOf(device) is not string port)
        {
            return [];
        }

        byte board = IoPorts.RemoveBoardAddress(port, out string localPort);
        return CanAddresses.HasNoHardware(board) ? [] : devices.ClaimsFor(number, board, localPort);
    }

    /// <summary>
    /// Release the first ports of a list
    /// </summary>
    /// <param name="devices">The kind of device</param>
    /// <param name="claims">The ports</param>
    /// <param name="count">How many of them to release</param>
    /// <returns>Empty, or a warning for each port a board would not release if this kind reports them</returns>
    /// <remarks>
    /// Not cancellable: the ports are no longer in the object model, so a port left out here would
    /// stay held on its board with nothing to release it
    /// </remarks>
    private async ValueTask<Message> ReleaseAsync<TDevice>(IRemoteDeviceSet<TDevice> devices, IReadOnlyList<PortClaim> claims,
                                                           int count)
        where TDevice : class
    {
        List<Message> refusals = [];
        for (int index = 0; index < count; index++)
        {
            PortClaim claim = claims[index];
            Message reply;
            try
            {
                reply = await devices.SendReleaseAsync(claim, CancellationToken.None);
            }
            catch (Exception e)
            {
                reply = new Message(MessageType.Error, e.Message);
            }

            if (reply.Type == MessageType.Success)
            {
                continue;
            }
            if (devices.Release == PortRelease.BeforeReassigning)
            {
                refusals.Add(new Message(MessageType.Warning, reply.Content));
            }
            else
            {
                logger.LogDebug("Board {Board} did not release port {Port} of device {Number}: {Reply}",
                                claim.Board, claim.Port, claim.Number, reply.Content);
            }
        }
        return refusals.ToMessage();
    }
}
