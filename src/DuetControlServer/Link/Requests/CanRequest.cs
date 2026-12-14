using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace DuetControlServer.Link;

/// <summary>
/// Represents a request sent over the CAN bus and the expected reply.
/// </summary>
/// <param name="messageType">Type of the CAN message</param>
/// <param name="replyType">Type of the expected reply (<see cref="CanMessageType.NoReply"/> if none)</param>
/// <param name="txToken">Token used to map the response back to this request</param>
/// <param name="dstAddress">CAN destination address (0..126, or 127 for broadcast)</param>
/// <param name="isResponse">Is the CAN message a response to an expansion board</param>
/// <param name="requestPayload">Serialized CAN message payload to send</param>
/// <remarks>
/// If no reply is expected then the task is completed once the controller reports what became of the
/// message. If a reply is expected then the task is completed once the (possibly fragmented) reply has
/// been fully received, or once the controller reports that the board never answered. Either kind is
/// failed by a send the controller could not make, and by the connection being lost.
/// </remarks>
public class CanRequest(CanMessageType messageType, CanMessageType replyType, ushort txToken, byte dstAddress, bool isResponse, byte[] requestPayload)
{
    /// <summary>
    /// Type of the CAN message
    /// </summary>
    public CanMessageType MessageType { get; } = messageType;

    /// <summary>
    /// Type of the expected reply (<see cref="CanMessageType.NoReply"/> if none)
    /// </summary>
    public CanMessageType ReplyType { get; } = replyType;

    /// <summary>
    /// Token used to map the response back to this request
    /// </summary>
    public ushort TxToken { get; } = txToken;

    /// <summary>
    /// CAN destination address (0..126, or 127 for broadcast)
    /// </summary>
    public byte DstAddress { get; } = dstAddress;

    /// <summary>
    /// If the request is a response to another CAN message
    /// </summary>
    public bool IsResponse { get; } = isResponse;

    /// <summary>
    /// Serialized CAN message payload to send
    /// </summary>
    public byte[] RequestPayload { get; } = requestPayload;

    /// <summary>
    /// Whether a reply is expected for this request
    /// </summary>
    public bool ExpectsReply => ReplyType != CanMessageType.NoReply;

    /// <summary>
    /// Source address of the board that sent the reply
    /// </summary>
    public byte SrcAddress { get; private set; }

    /// <summary>
    /// Actual type of the received reply, which stays <see cref="CanMessageType.NoReply"/> for a request
    /// that never expected one
    /// </summary>
    public CanMessageType ResponseType { get; private set; } = CanMessageType.NoReply;

    /// <summary>
    /// Reassembled payload of the reply (concatenated content of all fragments)
    /// </summary>
    public byte[] ResponsePayload { get; private set; } = [];

    /// <summary>
    /// The reply's <c>extra</c> byte, which a few requests answer in rather than in the text
    /// </summary>
    /// <remarks>Taken from the first fragment, which is where the answer is when there is one</remarks>
    public byte Extra { get; private set; }

    /// <summary>
    /// What became of the request: what the board answered, or why it got no answer
    /// </summary>
    /// <remarks>
    /// Taken from the first fragment of a reply. Every fragment repeats it, but only the first one is
    /// guaranteed to have arrived when a later fragment is being added. A request that the controller
    /// expired instead carries <see cref="CodeResult.CanResponseTimeout"/>, which is the same value
    /// RepRapFirmware returns for it, so that one field answers the question either way
    /// </remarks>
    public CodeResult ResultCode { get; private set; } = CodeResult.Ok;

    /// <summary>
    /// Received reply fragments, keyed by fragment number to handle out-of-order delivery
    /// </summary>
    private readonly SortedDictionary<int, byte[]> _fragments = [];

    /// <summary>
    /// Internal TCS for the task
    /// </summary>
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Task that completes when the request has been fulfilled
    /// </summary>
    public Task Task => _tcs.Task;

    /// <summary>
    /// Add a received reply fragment. Duplicate fragment numbers are ignored.
    /// </summary>
    /// <param name="fragment">Decoded reply fragment</param>
    public void AddFragment(in CanFragment fragment)
    {
        if (!_fragments.ContainsKey(fragment.Number))
        {
            _fragments[fragment.Number] = fragment.Content.ToArray();
            if (fragment.Number == 0)
            {
                Extra = fragment.Extra;
                ResultCode = fragment.ResultCode;
            }
        }
    }

    /// <summary>
    /// Store the reply metadata and assemble the buffered fragments, without completing the task
    /// </summary>
    /// <param name="responseType">Actual type of the reply</param>
    /// <param name="srcAddress">Source address of the replying board</param>
    /// <remarks>
    /// <see cref="SetResult()"/> completes it, so that whatever the receiver does with the whole reply,
    /// such as logging it, happens before the code waiting on it carries on
    /// </remarks>
    public void AssembleReply(CanMessageType responseType, byte srcAddress)
    {
        ResponseType = responseType;
        SrcAddress = srcAddress;

        using MemoryStream assembled = new();
        foreach (byte[] fragment in _fragments.Values)
        {
            assembled.Write(fragment);
        }
        ResponsePayload = assembled.ToArray();
    }

    /// <summary>
    /// Complete the request: one for which no reply is expected, or one whose reply
    /// <see cref="AssembleReply"/> has put together
    /// </summary>
    public void SetResult() => _tcs.TrySetResult();

    /// <summary>
    /// Complete a request whose board was given its time and did not answer
    /// </summary>
    /// <remarks>
    /// Not a failure of the request: a board that does not answer is something the operator is told
    /// about, so this resolves the request and <see cref="CanResponse.FromTimeout"/> turns it into the
    /// reply the caller sees.
    /// </remarks>
    public void SetTimedOut()
    {
        ResultCode = CodeResult.CanResponseTimeout;
        _tcs.TrySetResult();
    }

    /// <summary>
    /// Set the task to canceled
    /// </summary>
    public void SetCanceled() => _tcs.TrySetCanceled();

    /// <summary>
    /// Set an exception for the task
    /// </summary>
    /// <param name="exception">Exception to set</param>
    public void SetException(Exception exception) => _tcs.TrySetException(exception);
}
