using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using DuetControlServer.Link.Protocol.Shared;

namespace DuetControlServer.Link.Protocol.CanMessages;

/// <summary>
/// Any CAN payload as the fields of its message, decoded with the message types generated from the CAN
/// schema, so that a log or capture can show what a frame says without the reader knowing its type
/// </summary>
/// <remarks>
/// The decoding of each message type is generated from the schema into CanFrameDecoder.g.cs
/// </remarks>
public static partial class CanFrameDecoder
{
    /// <summary>
    /// The payload as a message of the given type: a generic message's parameters by G-code letter, any
    /// other message's fields by name, or null for a type with no layout or a payload malformed for it
    /// </summary>
    /// <param name="type">Message type from the frame's CAN id</param>
    /// <param name="payload">Payload of the frame</param>
    public static JsonObject? Decode(CanMessageType type, ReadOnlySpan<byte> payload)
    {
        try
        {
            return DecodeMessage(type, payload);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            // A payload too short or malformed for its layout is shown raw only
            return null;
        }
    }

    private static JsonObject Parameters(ReadOnlySpan<byte> payload, ImmutableArray<CanParamDescriptor> table)
    {
        JsonObject parameters = [];
        CanMessageGeneric message = CanMessageSerializer.Deserialize<CanMessageGeneric>(payload);
        foreach ((char letter, object value) in CanGenericParser.GetParameters(message, table))
        {
            parameters[letter.ToString()] = value switch
            {
                long l => JsonValue.Create(l),
                float f => Number(f),
                char c => JsonValue.Create(c.ToString()),
                string s => JsonValue.Create(s),
                uint[] array => new JsonArray([.. array.Select(v => JsonValue.Create((long)v))]),
                float[] array => new JsonArray([.. array.Select(v => Number(v))]),
                _ => JsonValue.Create(value.ToString())
            };
        }
        return parameters;
    }

    // Where a value lies in the payload, and how long the payload is, so that what the payload does not carry is left out
    private readonly record struct Extent(int Offset, int PayloadLength)
    {
        public bool Holds(int size) => Offset + size <= PayloadLength;

        public Extent At(int offset) => this with { Offset = Offset + offset };
    }

    // A number, or its text when JSON cannot hold it (NaN and the infinities)
    private static JsonValue Number(double value) =>
        double.IsFinite(value) ? JsonValue.Create(value) : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));

    private static JsonValue Number(float value) =>
        float.IsFinite(value) ? JsonValue.Create(value) : JsonValue.Create(value.ToString(CultureInfo.InvariantCulture));
}
