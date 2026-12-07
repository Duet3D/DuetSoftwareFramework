using System;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.LedStrips;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// The M-codes that create and drive the LED strips
/// </summary>
internal partial class MCodeHandler
{
    /// <summary>
    /// M950 E: create, replace, delete, change or report an LED strip
    /// </summary>
    /// <remarks>
    /// <c>LedStripManager::CreateStrip</c> (LedStripManager.cpp). C, T or U creates a strip, which needs C,
    /// and the code is passed on to the board its port names as written (<c>RemoteLedStrip::Configure</c>).
    /// Without them the code goes to the existing strip's board, which changes its minor parameters or
    /// reports it. Bit 0 of the board's reply says it drives the strip by DMA, so motion need not stop
    /// </remarks>
    private async ValueTask<Message> HandleCreateLedStripAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        int stripNumber = (int)code.GetUInt('E', max: LedStripManager.MaxLedStrips - 1);
        LedStripColorOrder? colorOrder = TryGetColorOrder(code);
        uint? frequency = code.TryGetUInt('Q', out uint hz) ? hz : null;

        if (!code.HasParameter('C') && !code.HasParameter('T') && !code.HasParameter('U'))
        {
            byte extra = 0;
            return await remoteDevices.RequestAsync(ledStripManager, stripNumber,
                new Message(MessageType.Error, $"LED strip {stripNumber} does not exist"),
                async (claim, token) =>
                {
                    CanResponse response = await ledStripManager.SendAsync(claim.Board, StripMessage(code), token);
                    extra = response.Extra;
                    return response.ToMessage();
                },
                strip =>
                {
                    strip.ColorOrder = colorOrder ?? strip.ColorOrder;
                    strip.Frequency = frequency ?? strip.Frequency;
                    strip.StopMovement = (extra & LedStripManager.UsesDma) == 0;
                },
                cancellationToken);
        }

        LedStripType type = code.TryGetEnum('T', out LedStripType given) ? given : LedStripType.NeoPixel_RGB;
        code.MustSee('C');
        IoPorts.TryGetPortName(code, 'C', out string? port);
        uint maxLeds = code.TryGetUInt('U', out uint leds) ? leds : LedStrip.DefaultMaxLeds;

        byte dma = 0;
        PortClaim created = default;
        return await remoteDevices.AssignAsync(ledStripManager, stripNumber, port!, "LED strip port",
            async (claim, token) =>
            {
                CanResponse response = await ledStripManager.SendAsync(claim.Board, StripMessage(code), token);
                dma = response.Extra;
                created = claim;
                return response.ToMessage();
            },
            () =>
            {
                LedStrip strip = ledStripManager.Create(stripNumber);
                strip.Board = created.Board;
                strip.Pin = created.Port;
                strip.Type = type;
                strip.ColorOrder = colorOrder ?? ((type == LedStripType.DotStar) ? LedStripColorOrder.BGR : LedStripColorOrder.GRB);
                strip.MaxLeds = maxLeds;
                strip.StopMovement = (dma & LedStripManager.UsesDma) == 0;
                strip.Frequency = frequency;
            },
            cancellationToken);
    }

    /// <summary>
    /// The M950 E a strip's board is sent: the code's own parameters, the port reduced and without its address
    /// </summary>
    /// <remarks><c>RemoteLedStrip::Configure</c>, which populates the message from the command</remarks>
    private static CanMessageM950Led StripMessage(Commands.Code code)
    {
        CanMessageM950Led message = default;
        message.FromCode(code);
        return message;
    }

    /// <summary>
    /// The colour order K names, or null if the code has none or names one that does not exist
    /// </summary>
    /// <remarks>
    /// <c>RemoteLedStrip::Configure</c> keeps K only when it names a colour order and ignores it otherwise:
    /// the board is what refuses or warns about it
    /// </remarks>
    private static LedStripColorOrder? TryGetColorOrder(Commands.Code code)
    {
        try
        {
            return code.TryGetUInt('K', out uint order) && Enum.IsDefined(typeof(LedStripColorOrder), (int)order)
                ? (LedStripColorOrder)order : null;
        }
        catch (DuetAPI.GCodeException)
        {
            return null;
        }
    }
}
