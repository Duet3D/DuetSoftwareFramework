using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DuetAPI.Utility;

/// <summary>
/// Class representing a driver identifier
/// </summary>
[JsonConverter(typeof(DriverIdJsonConverter))]
public sealed class DriverId : ICloneable
{
    /// <summary>
    /// Default constructor of this class
    /// </summary>
    public DriverId() { }

    /// <summary>
    /// Constructor for creating a new instance from an unsigned integer
    /// </summary>
    /// <param name="value">Unsigned integer</param>
    public DriverId(uint value)
    {
        Board = (int)((value >> 16) & 0xFFFF);
        Port = (int)(value & 0xFFFF);
    }

    /// <summary>
    /// Constructor for creating a new instance from a board and a port
    /// </summary>
    /// <param name="board">Board number</param>
    /// <param name="port">Port number</param>
    public DriverId(int board, int port)
    {
        Board = board;
        Port = port;
    }

    /// <summary>
    /// Constructor for creating a new instance from a string
    /// </summary>
    /// <param name="value">String value</param>
    /// <exception cref="ArgumentException">Driver ID could not be parsed</exception>
    public DriverId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            // Empty driver argument - keep defaults
            return;
        }

        string[] segments = value!.Split('.');
        if (segments.Length == 1)
        {
            Port = ParsePort(segments[0]);
        }
        else if (segments.Length == 2)
        {
            if (!ushort.TryParse(segments[0], out ushort board))
            {
                throw new ArgumentException($"Failed to parse board number");
            }
            if (board > MaxBoard)
            {
                throw new ArgumentException("Board number out of range");
            }
            Board = board;
            Port = ParsePort(segments[1]);
        }
        else
        {
            throw new ArgumentException($"Invalid driver value {value}");
        }
    }

    /// <summary>
    /// Highest board address RepRapFirmware accepts in a driver ID
    /// </summary>
    private const int MaxBoard = 126;

    /// <summary>
    /// Highest driver number RepRapFirmware accepts in a driver ID
    /// </summary>
    private const int MaxPort = 255;

    /// <summary>
    /// Parse the driver number of a driver ID
    /// </summary>
    /// <param name="value">String value</param>
    /// <returns>Driver number</returns>
    /// <exception cref="ArgumentException">Driver number could not be parsed or is out of range</exception>
    private static int ParsePort(string value)
    {
        if (!ushort.TryParse(value, out ushort port))
        {
            throw new ArgumentException("Failed to parse driver number");
        }
        if (port > MaxPort)
        {
            throw new ArgumentException("Driver number out of range");
        }
        return port;
    }

    /// <summary>
    /// Board of this driver identifier
    /// </summary>
    public int Board { get; set; }

    /// <summary>
    /// Port of this driver identifier
    /// </summary>
    public int Port { get; set; }

    /// <summary>
    /// Convert an instance to an unsigned integer as expected by RepRapFirmware
    /// </summary>
    /// <param name="id">Driver ID to convert</param>
    public static implicit operator uint(DriverId id) => (uint)((id.Board << 16) | id.Port);

    /// <summary>
    /// Convert an instance to a string
    /// </summary>
    /// <param name="id">Driver ID to convert</param>
    public static implicit operator string(DriverId id) => id.ToString();

    /// <inheritdoc />
    public override int GetHashCode() => Board.GetHashCode() ^ Port.GetHashCode();

    /// <inheritdoc />
    public override string ToString() => $"{Board}.{Port}";

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is DriverId other && Board == other.Board && Port == other.Port;

    /// <inheritdoc />
    public object Clone()
    {
        return new DriverId()
        {
            Board = Board,
            Port = Port
        };
    }
}

/// <summary>
/// Converter for <see cref="DriverId"/> instances
/// </summary>
public sealed class DriverIdJsonConverter : JsonConverter<DriverId>
{
    /// <inheritdoc />
    public override DriverId? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => new DriverId(reader.GetString()),
            _ => throw new JsonException("Invalid token type for DriverId"),
        };
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DriverId? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value.ToString());
        }
    }
}
