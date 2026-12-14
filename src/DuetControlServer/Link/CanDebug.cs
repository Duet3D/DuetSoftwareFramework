using System;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;

namespace DuetControlServer.Link;

/// <summary>
/// The text of the CAN debug lines <c>M111 P17</c> turns on, which say what each message DSF sends or
/// receives contains
/// </summary>
/// <remarks>
/// Only called from the holes of <see cref="Utility.DebugFlags.Log(Microsoft.Extensions.Logging.ILogger, Utility.DebugModule, ref Utility.DebugMessage)"/>,
/// so nothing here runs while the flag is off
/// </remarks>
internal static class CanDebug
{
    // Escapes only what JSON requires, so that text such as a port name or a reply reads as it is
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// A request as it is handed to the controller
    /// </summary>
    /// <param name="request">The request</param>
    /// <returns>Its type, whether it is a response, the reply it expects and its payload</returns>
    /// <remarks>
    /// A request that expects a reply carries a placeholder request id, which the controller replaces
    /// with one it allocates; the payload is shown as sent, placeholder included
    /// </remarks>
    public static string Request(CanRequest request)
    {
        StringBuilder text = new();
        text.Append(request.MessageType);
        if (request.IsResponse)
        {
            text.Append(" (response)");
        }
        if (request.ExpectsReply)
        {
            text.Append($", reply {request.ReplyType}, request id 0x{RequestId(request.RequestPayload):X3} for the controller to replace");
        }
        else
        {
            text.Append(", no reply");
        }
        text.Append(": ").Append(Payload(request.MessageType, request.RequestPayload));
        return text.ToString();
    }

    /// <summary>
    /// A reply once all of its fragments are in
    /// </summary>
    /// <param name="request">The request the reply completed</param>
    /// <returns>Its type and result, and for a standard reply the extra byte and the text its fragments carried</returns>
    /// <remarks>
    /// Any other reply type is never fragmented, so its one fragment's line has already shown its fields
    /// </remarks>
    public static string Reply(CanRequest request)
    {
        string reply = $"{request.ResponseType} complete, result {request.ResultCode}";
        return request.ResponseType == CanMessageType.StandardReply
            ? $"{reply}, extra {request.Extra}, text {JsonValue.Create(CanResponse.FromRequest(request).Text).ToJsonString(JsonOptions)}"
            : reply;
    }

    /// <summary>
    /// A payload as the fields of its message in compact JSON, or in hex if it cannot be decoded
    /// </summary>
    /// <param name="type">Message type</param>
    /// <param name="payload">Payload</param>
    /// <returns>The fields, <c>raw</c> followed by the bytes, or the length of a bulk data message</returns>
    /// <remarks>
    /// Accelerometer and closed loop data arrive at hundreds of frames a second and are logged on the
    /// link's event thread, so only their length is shown; the samples go to the file the collection writes
    /// </remarks>
    public static string Payload(CanMessageType type, ReadOnlySpan<byte> payload)
        => type is CanMessageType.AccelerometerData or CanMessageType.ClosedLoopData
            ? $"{payload.Length} bytes"
            : CanFrameDecoder.Decode(type, payload)?.ToJsonString(JsonOptions) ?? $"raw {Convert.ToHexStringLower(payload)}";

    /// <summary>
    /// The request id in the first 12 bits of a payload
    /// </summary>
    private static int RequestId(ReadOnlySpan<byte> payload)
        => payload.Length >= 2 ? payload[0] | ((payload[1] & 0x0F) << 8) : 0;
}
