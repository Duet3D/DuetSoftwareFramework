using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;
using TemperatureError = DuetAPI.ObjectModel.TemperatureError;

namespace UnitTests.Link;

/// <summary>
/// Tests for decoding a CAN payload into the fields of its message
/// </summary>
[TestFixture]
public class CanFrameDecoderTests
{
    // An EXP3HC reporting that its endstop handle 1.0.0 went high, as RepRapFirmware's bench recorded it
    private static readonly byte[] InputStateChanged = Convert.FromHexString("010001000010796dffffff7f");

    // The first bytes of a message as it lies in memory, for a payload of any length
    private static byte[] Payload<T>(in T message, int length) where T : struct =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in message))[..length].ToArray();

    [Test]
    public void ANestedStructIsDecodedIntoItsFields()
    {
        JsonObject message = CanFrameDecoder.Decode(CanMessageType.InputStateChangedV2, InputStateChanged)!;

        JsonNode handle = message["Results"]![0]!["Handle"]!;
        Assert.Multiple(() =>
        {
            Assert.That(handle["All"]!.GetValue<long>(), Is.EqualTo(0x1000));
            Assert.That(handle["Type"]!.GetValue<long>(), Is.EqualTo(1));
            Assert.That(handle["Major"]!.GetValue<long>(), Is.Zero);
            Assert.That(handle["Minor"]!.GetValue<long>(), Is.Zero);
            Assert.That(message["Results"]![0]!["Reading"]!.GetValue<long>(), Is.EqualTo(int.MaxValue));
        });
    }

    [Test]
    public void AnArrayHoldsOnlyTheElementsThePayloadCarries()
    {
        // NumHandles is 1, and the payload ends after the first of the seven results the layout has room for
        JsonObject message = CanFrameDecoder.Decode(CanMessageType.InputStateChangedV2, InputStateChanged)!;

        Assert.That(message["Results"]!.AsArray(), Has.Count.EqualTo(1));
    }

    [Test]
    public void AFieldPastTheEndOfThePayloadIsLeftOut()
    {
        // The same report cut short after its header: no result at all
        JsonObject message = CanFrameDecoder.Decode(CanMessageType.InputStateChangedV2, InputStateChanged.AsSpan(0, 4))!;

        Assert.Multiple(() =>
        {
            Assert.That(message["NumHandles"]!.GetValue<long>(), Is.EqualTo(1));
            Assert.That(message["Results"]!.AsArray(), Is.Empty);
        });
    }

    [Test]
    public void AHalfPrecisionValueIsDecodedAsANumber()
    {
        CanMessageBoardStatusV1 report = new();
        report.ShortValues[0].Current = (Half)24.0;
        byte[] data = new byte[Unsafe.SizeOf<CanMessageBoardStatusV1>()];
        CanMessageSerializer.Serialize(report, data);

        JsonObject message = CanFrameDecoder.Decode(CanMessageBoardStatusV1.MessageType, data)!;

        Assert.That(message["ShortValues"]![0]!["Current"]!.GetValue<float>(), Is.EqualTo(24.0f));
    }

    [Test]
    public void AGenericMessageIsDecodedIntoItsParametersByLetter()
    {
        CanMessageM950Fan fan = new() { F = 3, C = "out0", K = 2.0f };
        byte[] data = new byte[fan.GetActualDataLength()];
        CanMessageSerializer.Serialize(fan, data);

        JsonObject message = CanFrameDecoder.Decode(CanMessageM950Fan.MessageType, data)!;

        Assert.Multiple(() =>
        {
            Assert.That(message["F"]!.GetValue<long>(), Is.EqualTo(3));
            Assert.That(message["C"]!.GetValue<string>(), Is.EqualTo("out0"));
            Assert.That(message["K"]!.GetValue<float>(), Is.EqualTo(2.0f));
            Assert.That(message.ContainsKey("Q"), Is.False);
        });
    }

    [Test]
    public void AGenericParameterPastTheEndOfThePayloadIsLeftOut()
    {
        // M950FanParams is F:uint16, Q:pwmFreq, C:reducedString, K:float; the payload ends partway through C
        CanMessageM950Fan fan = new() { F = 3, C = "out0", K = 2.0f };
        byte[] data = new byte[fan.GetActualDataLength()];
        CanMessageSerializer.Serialize(fan, data);

        JsonObject message = CanFrameDecoder.Decode(CanMessageM950Fan.MessageType, data.AsSpan(0, 4 + 2 + 3))!;

        Assert.Multiple(() =>
        {
            Assert.That(message["F"]!.GetValue<long>(), Is.EqualTo(3));
            Assert.That(message.ContainsKey("C"), Is.False);
            Assert.That(message.ContainsKey("K"), Is.False);
        });
    }

    [Test]
    public void AFullM569Point6IsDecodedWithEveryParameter()
    {
        CanMessageM569Point6 tune = new() { P = 0, V = 1, S = 200.0f, A = 1000.0f };
        byte[] data = new byte[tune.GetActualDataLength()];
        CanMessageSerializer.Serialize(tune, data);

        JsonObject message = CanFrameDecoder.Decode(CanMessageM569Point6.MessageType, data)!;

        Assert.Multiple(() =>
        {
            Assert.That(message["P"]!.GetValue<long>(), Is.Zero);
            Assert.That(message["V"]!.GetValue<long>(), Is.EqualTo(1));
            Assert.That(message["S"]!.GetValue<float>(), Is.EqualTo(200.0f));
            Assert.That(message["A"]!.GetValue<float>(), Is.EqualTo(1000.0f));
        });
    }

    [Test]
    public void AStatusOnlyM569Point6IsDecodedWithTheFullTable()
    {
        // The status query shares M569.6's type and layout; only the full table names every parameter
        CanMessageM569Point6StatusOnly status = new() { P = 0, v = 1 };
        byte[] data = new byte[status.GetActualDataLength()];
        CanMessageSerializer.Serialize(status, data);

        JsonObject message = CanFrameDecoder.Decode(CanMessageM569Point6StatusOnly.MessageType, data)!;

        Assert.That(message, Has.Count.EqualTo(2));
        Assert.That(message["P"]!.GetValue<long>(), Is.Zero);
        Assert.That(message["V"]!.GetValue<long>(), Is.EqualTo(1));
    }

    [Test]
    public void AnEnumFieldIsDecodedAsItsName()
    {
        CanMessageSensorTemperatures report = new() { WhichSensors = 1 };
        report.TemperatureReports[0].ErrorCode = TemperatureError.OpenCircuit;
        byte[] data = Payload(report, 8 + Unsafe.SizeOf<CanSensorReport>());

        JsonObject message = CanFrameDecoder.Decode(CanMessageSensorTemperatures.MessageType, data)!;

        Assert.That(message["TemperatureReports"]![0]!["ErrorCode"]!.GetValue<string>(), Is.EqualTo(nameof(TemperatureError.OpenCircuit)));
    }

    [Test]
    public void AnEnumBitfieldAndAStringAreDecoded()
    {
        CanMessageStandardReply reply = new() { RequestId = 5, ResultCode = CodeResult.Warning };
        reply.Text[0] = (byte)'o';
        reply.Text[1] = (byte)'k';
        byte[] data = Payload(reply, 12);

        JsonObject message = CanFrameDecoder.Decode(CanMessageStandardReply.MessageType, data)!;

        Assert.Multiple(() =>
        {
            Assert.That(message["RequestId"]!.GetValue<long>(), Is.EqualTo(5));
            Assert.That(message["ResultCode"]!.GetValue<string>(), Is.EqualTo(nameof(CodeResult.Warning)));
            Assert.That(message["TextString"]!.GetValue<string>(), Is.EqualTo("ok"));
        });
    }

    [Test]
    public void ABitfieldOrStringPastTheEndOfThePayloadIsLeftOut()
    {
        CanMessageStandardReply reply = new() { RequestId = 5, ResultCode = CodeResult.Warning };
        byte[] data = Payload(reply, 2);

        JsonObject message = CanFrameDecoder.Decode(CanMessageStandardReply.MessageType, data)!;

        Assert.Multiple(() =>
        {
            // RequestId and ResultCode fill the first two bytes; FragmentNumber starts in the third
            Assert.That(message["RequestId"]!.GetValue<long>(), Is.EqualTo(5));
            Assert.That(message["ResultCode"]!.GetValue<string>(), Is.EqualTo(nameof(CodeResult.Warning)));
            Assert.That(message.ContainsKey("FragmentNumber"), Is.False);
            Assert.That(message.ContainsKey("TextString"), Is.False);
        });
    }

    [Test]
    public void ABitfieldPastTheEndOfAPlainMessageIsLeftOut()
    {
        // TimeSync's flags are bitfields at offset 8, after TimeSent and LastTimeSent
        CanMessageTimeSync sync = new() { TimeSent = 1234, IsPrinting = true };
        byte[] data = Payload(sync, Unsafe.SizeOf<CanMessageTimeSync>());

        JsonObject whole = CanFrameDecoder.Decode(CanMessageTimeSync.MessageType, data)!;
        JsonObject truncated = CanFrameDecoder.Decode(CanMessageTimeSync.MessageType, data.AsSpan(0, 4))!;

        Assert.Multiple(() =>
        {
            Assert.That(whole["IsPrinting"]!.GetValue<bool>(), Is.True);
            Assert.That(truncated["TimeSent"]!.GetValue<long>(), Is.EqualTo(1234));
            Assert.That(truncated.ContainsKey("IsPrinting"), Is.False);
            Assert.That(truncated.ContainsKey("LastTimeAcknowledgeDelay"), Is.False);
        });
    }

    [TestCase(float.NaN, "NaN")]
    [TestCase(float.PositiveInfinity, "Infinity")]
    [TestCase(float.NegativeInfinity, "-Infinity")]
    public void ANumberJsonCannotHoldIsDecodedAsText(float speed, string text)
    {
        CanMessageEnableStallEndstop enable = new() { Speed = speed };
        byte[] data = Payload(enable, Unsafe.SizeOf<CanMessageEnableStallEndstop>());

        JsonObject message = CanFrameDecoder.Decode(CanMessageEnableStallEndstop.MessageType, data)!;

        Assert.That(message["Speed"]!.GetValue<string>(), Is.EqualTo(text));
    }

    [Test]
    public void ATypeWithNoLayoutDecodesToNull() =>
        Assert.That(CanFrameDecoder.Decode((CanMessageType)CanId.MessageTypeMask, [0]), Is.Null);
}
