using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;

namespace DuetControlServer.LedStrips;

/// <summary>
/// The LED strips a machine has
/// </summary>
/// <remarks>
/// Ported from RepRapFirmware's <c>LedStripManager</c> and <c>RemoteLedStrip</c>. A strip is driven by the
/// expansion board its pin is on, which is told the strip's settings as M950 E gave them
/// </remarks>
/// <param name="model">Object model</param>
/// <param name="linkInterface">Link interface, for the M950 messages a strip is configured with</param>
public sealed class LedStripManager(Model.ObjectModel model, LinkInterface linkInterface) : IRemoteDeviceSet<LedStrip>
{
    /// <summary>
    /// Highest LED strip number a machine may have
    /// </summary>
    /// <remarks>CANlib's <c>MaxLedStrips</c>, through the CAN message schema</remarks>
    public const int MaxLedStrips = CanLimits.MaxLedStrips;

    /// <summary>
    /// Bit of a board's reply to M950 E that says it drives the strip by DMA, so motion need not stop to update it
    /// </summary>
    /// <remarks>RepRapFirmware's <c>RemoteLedStrip::remoteProperties</c></remarks>
    public const byte UsesDma = 0x01;

    /// <inheritdoc/>
    /// <remarks>A strip is released by <c>~RemoteLedStrip</c></remarks>
    public PortRelease Release => PortRelease.WithTheDevice;

    /// <summary>
    /// Find a strip by number
    /// </summary>
    /// <param name="stripNumber">The number</param>
    /// <returns>The strip, or null if there is none</returns>
    /// <remarks>The caller must hold the object model lock</remarks>
    public LedStrip? Find(int stripNumber) => model.LedStrips.GetAt(stripNumber);

    /// <inheritdoc/>
    /// <remarks><c>ledStrips[]</c> records the board and the pin as that board knows it</remarks>
    public string? PortOf(LedStrip strip)
        => string.IsNullOrEmpty(strip.Pin) ? null : IoPorts.AddBoardAddress((byte)strip.Board, strip.Pin);

    /// <summary>
    /// Take a strip out of the object model
    /// </summary>
    /// <param name="stripNumber">The number</param>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public void Remove(int stripNumber) => model.LedStrips.ClearAt(stripNumber);

    /// <summary>
    /// Make room for a strip in the object model
    /// </summary>
    /// <param name="stripNumber">The number</param>
    /// <returns>The strip</returns>
    /// <remarks>The caller must hold the object model write lock</remarks>
    public LedStrip Create(int stripNumber) => model.LedStrips.SetAt(stripNumber, new LedStrip());

    /// <inheritdoc/>
    /// <remarks><c>~RemoteLedStrip</c> sends the strip number and <see cref="IoPorts.NoPortName"/></remarks>
    public async ValueTask<Message> SendReleaseAsync(PortClaim claim, CancellationToken cancellationToken)
    {
        CanMessageM950Led message = default;
        message.E = (ushort)claim.Number;
        message.C = IoPorts.NoPortName;
        return (await SendAsync(claim.Board, message, cancellationToken)).ToMessage();
    }

    /// <summary>
    /// Send a strip's board an M950 E
    /// </summary>
    /// <param name="board">CAN address of the board</param>
    /// <param name="message">The message, naming the strip</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>What the board said, whose extra byte holds <see cref="UsesDma"/></returns>
    public Task<CanResponse> SendAsync(byte board, CanMessageM950Led message, CancellationToken cancellationToken)
        => linkInterface.SendCanMessageAsync(board, in message, CanMessageType.StandardReply, cancellationToken: cancellationToken);
}
