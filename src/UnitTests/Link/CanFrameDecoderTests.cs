using System;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace UnitTests.Link;

/// <summary>
/// Tests for decoding a CAN payload into the fields of its message
/// </summary>
[TestFixture]
public class CanFrameDecoderTests
{
    // An EXP3HC reporting that its endstop handle 1.0.0 went high, as RepRapFirmware's bench recorded it
    private static readonly byte[] InputStateChanged = Convert.FromHexString("010001000010796dffffff7f");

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
    public void ATypeWithNoLayoutDecodesToNull() =>
        Assert.That(CanFrameDecoder.Decode((CanMessageType)CanId.MessageTypeMask, [0]), Is.Null);
}
