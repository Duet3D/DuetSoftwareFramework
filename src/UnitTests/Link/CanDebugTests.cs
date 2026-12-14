using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace UnitTests.Link;

/// <summary>
/// Tests for the text of the CAN debug lines M111 P17 turns on
/// </summary>
[TestFixture]
public class CanDebugTests
{
    private static byte[] FanPayload()
    {
        CanMessageM950Fan fan = new() { F = 3, C = "out0" };
        byte[] payload = new byte[fan.GetActualDataLength()];
        CanMessageSerializer.Serialize(fan, payload);
        return payload;
    }

    [Test]
    public void ARequestShowsTheReplyItExpectsThePlaceholderRequestIdAndItsParameters()
    {
        byte[] payload = FanPayload();
        payload[0] = 0xFF;
        payload[1] |= 0x07;
        CanRequest request = new(CanMessageType.M950Fan, CanMessageType.StandardReply, 5, 1, false, payload);

        Assert.That(CanDebug.Request(request),
                    Is.EqualTo("M950Fan, reply StandardReply, request id 0x7FF for the controller to replace: {\"F\":3,\"C\":\"out0\"}"));
    }

    [Test]
    public void AResponseThatExpectsNoReplySaysSo()
    {
        CanRequest request = new(CanMessageType.M950Fan, CanMessageType.NoReply, 5, 1, true, FanPayload());

        Assert.That(CanDebug.Request(request), Does.StartWith("M950Fan (response), no reply: {"));
    }

    [Test]
    public void APayloadThatCannotBeDecodedIsShownInHex() =>
        Assert.That(CanDebug.Payload((CanMessageType)CanId.MessageTypeMask, [0x12, 0xab]), Is.EqualTo("raw 12ab"));

    [Test]
    public void AStandardReplyShowsTheTextOfAllItsFragments()
    {
        CanRequest request = new(CanMessageType.M950Fan, CanMessageType.StandardReply, 5, 1, false, FanPayload());
        request.AddFragment(new CanFragment(0, true, 4, CodeResult.Warning, "first \""u8));
        request.AddFragment(new CanFragment(1, false, 0, CodeResult.Warning, "line\nsecond"u8));
        request.AssembleReply(CanMessageType.StandardReply, 1);

        Assert.That(CanDebug.Reply(request),
                    Is.EqualTo("StandardReply complete, result Warning, extra 4, text \"first \\\"line\\nsecond\""));
    }

    [Test]
    public void AStandardReplyShowsItsTextWithoutTheFramesPadding()
    {
        CanRequest request = new(CanMessageType.M950Fan, CanMessageType.StandardReply, 5, 1, false, FanPayload());
        request.AddFragment(new CanFragment(0, false, 0, CodeResult.Ok, "fan created\0\0\0\0\0"u8));
        request.AssembleReply(CanMessageType.StandardReply, 1);

        Assert.That(CanDebug.Reply(request), Is.EqualTo("StandardReply complete, result Ok, extra 0, text \"fan created\""),
                    "the text the code's reply carries");
    }

    /// <summary>Accelerometer and closed loop data are shown by their length, not decoded</summary>
    /// <remarks>
    /// RRF's CanReceiverLoop prints every buffer it receives under M111 P17, accelerometer and closed loop
    /// data included (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L1053-L1056">CanInterface.cpp</see>).
    /// DSF logs each message on the link's event thread, where hundreds of these frames a second, each decoded
    /// to JSON, would hold up the replies behind them; the samples are in the file the collection writes
    /// (DECISIONS.md decision 24)
    /// </remarks>
    [TestCase(CanMessageType.AccelerometerData)]
    [TestCase(CanMessageType.ClosedLoopData)]
    [RrfDifference]
    public void BulkDataIsShownByItsLength(CanMessageType type) =>
        Assert.That(CanDebug.Payload(type, new byte[64]), Is.EqualTo("64 bytes"));

    [Test]
    public void AnyOtherReplyShowsItsResultOnly()
    {
        CanRequest request = new(CanMessageType.ReadInputsRequest, CanMessageType.ReadInputsReplyV1, 5, 1, false, [0, 0]);
        request.AddFragment(new CanFragment(0, false, 0, CodeResult.Ok, [1, 2, 3]));
        request.AssembleReply(CanMessageType.ReadInputsReplyV1, 1);

        Assert.That(CanDebug.Reply(request), Is.EqualTo("ReadInputsReplyV1 complete, result Ok"));
    }
}
