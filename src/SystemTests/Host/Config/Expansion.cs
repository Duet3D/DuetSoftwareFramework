namespace SystemTests.Host.Config;

/// <summary>Drivers and ports of an expansion board as config.g names them</summary>
internal static class Expansion
{
    /// <summary>A driver, e.g. 1.0</summary>
    public static string Driver(byte board, int driver) => $"{board}.{driver}";

    /// <summary>A temperature sensor input, e.g. 1.temp0</summary>
    public static string Temp(byte board, int input) => $"{board}.temp{input}";

    /// <summary>An output, e.g. 1.out3</summary>
    public static string Out(byte board, int output) => $"{board}.out{output}";

    /// <summary>An output with no board address, e.g. out5, which takes the board of the first port in a list such as a spindle's</summary>
    public static string LocalOut(int output) => $"out{output}";

    /// <summary>An IO connector's input with no board address, e.g. io1.in, which takes the board of the first port in a list such as a fan's</summary>
    public static string LocalGpioIn(int io) => $"io{io}.in";

    /// <summary>An IO connector's input, e.g. 1.io0.in</summary>
    public static string GpioIn(byte board, int io) => $"{board}.io{io}.in";

    /// <summary>An IO connector's output, e.g. 1.io0.out</summary>
    public static string GpioOut(byte board, int io) => $"{board}.io{io}.out";

    /// <summary>An SPI chip select, the port of an SPI sensor, e.g. 1.spi.cs0</summary>
    public static string SpiCs(byte board, int cs) => $"{board}.spi.cs{cs}";

    /// <summary>The placeholder port that puts a pinless sensor (mcu-temp, drivers) on a board, e.g. 1.dummy</summary>
    public static string Dummy(byte board) => $"{board}.dummy";

    /// <summary>The source of a current sensor, the heater current a tool board measures, e.g. 1.heater</summary>
    public static string HeaterCurrent(byte board) => $"{board}.heater";

    /// <summary>An additional output of a sensor on a board, e.g. 1.s2.1 for output 1 of sensor 2</summary>
    public static string SensorOutput(byte board, int sensor, int output) => $"{board}.s{sensor}.{output}";
}
