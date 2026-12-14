using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using DuetControlServer.Link.Protocol.CanMessages;
using NUnit.Framework;

namespace UnitTests.Link;

/// <summary>
/// Tests for reading every parameter of a generic CAN message at once
/// </summary>
[TestFixture]
public class CanGenericParserTests
{
    private static readonly ImmutableArray<CanParamDescriptor> Scalars =
    [
        new('A', CanParamType.UInt64, 0),
        new('B', CanParamType.UInt32, 0),
        new('C', CanParamType.UInt16, 0),
        new('D', CanParamType.UInt8, 0),
        new('E', CanParamType.Int32, 0),
        new('F', CanParamType.Int16, 0),
        new('G', CanParamType.Int8, 0),
        new('H', CanParamType.Float, 0),
        new('I', CanParamType.Float16, 0),
        new('J', CanParamType.PwmFreq, 0),
        new('K', CanParamType.Char, 0),
        new('L', CanParamType.LocalDriver, 0),
        new('M', CanParamType.None, 0)
    ];

    private static readonly ImmutableArray<CanParamDescriptor> Variable =
    [
        new('S', CanParamType.String, 0),
        new('R', CanParamType.ReducedString, 0),
        new('U', CanParamType.UInt32Array, 3),
        new('V', CanParamType.UInt16Array, 3),
        new('W', CanParamType.UInt8Array, 3),
        new('X', CanParamType.FloatArray, 3)
    ];

    // The message as it goes on the bus: the request ID and parameter map, then the packed parameters
    private static byte[] Payload(in CanMessageGeneric message, ImmutableArray<CanParamDescriptor> table) =>
        MemoryMarshal.AsBytes(new ReadOnlySpan<CanMessageGeneric>(in message))[..(int)CanGenericLayout.ActualDataLength(message.Data, message.ParamMap, table)].ToArray();

    [Test]
    public void ReadsEveryScalarType()
    {
        CanMessageGeneric message = default;
        CanGenericWriter.SetUInt64(ref message, Scalars, 'A', 0x8000_0000_0000_0001UL);
        CanGenericWriter.SetUInt(ref message, Scalars, 'B', uint.MaxValue);
        CanGenericWriter.SetUInt(ref message, Scalars, 'C', 65535);
        CanGenericWriter.SetUInt(ref message, Scalars, 'D', 255);
        CanGenericWriter.SetInt(ref message, Scalars, 'E', int.MinValue);
        CanGenericWriter.SetInt(ref message, Scalars, 'F', -2);
        CanGenericWriter.SetInt(ref message, Scalars, 'G', -3);
        CanGenericWriter.SetFloat(ref message, Scalars, 'H', 1.5f);
        CanGenericWriter.SetFloat(ref message, Scalars, 'I', 0.25f);
        CanGenericWriter.SetUInt(ref message, Scalars, 'J', 25000);
        CanGenericWriter.SetChar(ref message, Scalars, 'K', 'x');
        CanGenericWriter.SetDriverId(ref message, Scalars, 'L', 4);

        IReadOnlyDictionary<char, object> parameters = CanGenericParser.GetParameters(Payload(message, Scalars), Scalars);

        Assert.That(parameters, Is.EquivalentTo(new Dictionary<char, object>
        {
            ['A'] = 0x8000_0000_0000_0001UL,
            ['B'] = (long)uint.MaxValue,
            ['C'] = 65535L,
            ['D'] = 255L,
            ['E'] = (long)int.MinValue,
            ['F'] = -2L,
            ['G'] = -3L,
            ['H'] = 1.5f,
            ['I'] = 0.25f,
            ['J'] = 25000L,
            ['K'] = 'x',
            ['L'] = 4L
        }));
    }

    [Test]
    public void ReadsStringsAndArrays()
    {
        CanMessageGeneric message = default;
        CanGenericWriter.SetString(ref message, Variable, 'S', "abc");
        CanGenericWriter.SetString(ref message, Variable, 'R', "out1");
        CanGenericWriter.SetUIntArray(ref message, Variable, 'U', [1, 70000]);
        CanGenericWriter.SetUIntArray(ref message, Variable, 'V', [2, 3, 4]);
        CanGenericWriter.SetUIntArray(ref message, Variable, 'W', [5]);
        CanGenericWriter.SetFloatArray(ref message, Variable, 'X', [0.5f, -1.0f]);

        IReadOnlyDictionary<char, object> parameters = CanGenericParser.GetParameters(Payload(message, Variable), Variable);

        Assert.That(parameters, Is.EquivalentTo(new Dictionary<char, object>
        {
            ['S'] = "abc",
            ['R'] = "out1",
            ['U'] = new uint[] { 1, 70000 },
            ['V'] = new uint[] { 2, 3, 4 },
            ['W'] = new uint[] { 5 },
            ['X'] = new[] { 0.5f, -1.0f }
        }));
    }

    [Test]
    public void LeavesOutWhatThePayloadDoesNotCarry()
    {
        CanMessageGeneric message = default;
        CanGenericWriter.SetUInt(ref message, Scalars, 'B', 7);
        CanGenericWriter.SetUInt(ref message, Scalars, 'D', 8);
        byte[] payload = Payload(message, Scalars);

        // The map says B and D are present, but the payload ends after B
        IReadOnlyDictionary<char, object> parameters = CanGenericParser.GetParameters(payload.AsSpan(0, payload.Length - 1), Scalars);

        Assert.That(parameters, Is.EquivalentTo(new Dictionary<char, object> { ['B'] = 7L }));
    }

    [Test]
    public void LeavesOutAStringThePayloadEndsInsideOf()
    {
        CanMessageGeneric message = default;
        CanGenericWriter.SetString(ref message, Variable, 'S', "abc");
        byte[] payload = Payload(message, Variable);

        // The payload ends before the string's terminator
        IReadOnlyDictionary<char, object> parameters = CanGenericParser.GetParameters(payload.AsSpan(0, payload.Length - 1), Variable);

        Assert.That(parameters, Is.Empty);
    }

    [Test]
    public void LeavesOutAnArrayThePayloadEndsInsideOf()
    {
        CanMessageGeneric message = default;
        CanGenericWriter.SetUIntArray(ref message, Variable, 'U', [1, 2]);
        byte[] payload = Payload(message, Variable);

        IReadOnlyDictionary<char, object> parameters = CanGenericParser.GetParameters(payload.AsSpan(0, payload.Length - 1), Variable);

        Assert.That(parameters, Is.Empty);
    }
}
