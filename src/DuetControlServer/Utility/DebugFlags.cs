using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace DuetControlServer.Utility;

/// <summary>
/// The debug flags <c>M111</c> sets, one bitmap per <see cref="DebugModule"/>, and the one way to write
/// a debug line that a module or flag gates
/// </summary>
/// <remarks>
/// <para>
/// RepRapFirmware's <c>debugMaps</c>. They are diagnostic state rather than machine configuration, so
/// they are kept here and not in the object model, which RepRapFirmware does not show them in either.
/// </para>
/// <para>
/// Debug lines are written at <see cref="LogLevel.Information"/>, so that they show at the log level
/// DuetControlServer runs at by default. <c>NativeLink</c> passes the flags on to the native library
/// when <see cref="Changed"/> is raised, and the library's debug output comes back at the same level
/// as <c>Log</c> events, which <c>LinkService.HandleLog</c> writes
/// </para>
/// </remarks>
public sealed class DebugFlags
{
    /// <summary>
    /// What <c>M111 S1</c> sets, which is the lower eight flags
    /// </summary>
    public const ushort DefaultFlags = 0x00FF;

    /// <summary>
    /// Every module, in number order
    /// </summary>
    public static readonly DebugModule[] Modules = Enum.GetValues<DebugModule>();

    private readonly ushort[] _flags = new ushort[Modules.Length];

    /// <summary>
    /// Raised after a module's flags are set, with the module and its new flags
    /// </summary>
    public event Action<DebugModule, ushort>? Changed;

    /// <summary>
    /// The flags of one module
    /// </summary>
    /// <param name="module">The module</param>
    /// <returns>Its flags</returns>
    public ushort Get(DebugModule module) => Volatile.Read(ref _flags[(int)module]);

    /// <summary>
    /// Replace the flags of one module
    /// </summary>
    /// <param name="module">The module</param>
    /// <param name="flags">Its new flags</param>
    public void Set(DebugModule module, ushort flags)
    {
        Volatile.Write(ref _flags[(int)module], flags);
        Changed?.Invoke(module, flags);
    }

    /// <summary>
    /// Turn every module's debugging off
    /// </summary>
    public void Clear()
    {
        foreach (DebugModule module in Modules)
        {
            Set(module, 0);
        }
    }

    /// <summary>
    /// Whether any flag of a module is set, which is RepRapFirmware's <c>reprap.Debug(module)</c>
    /// </summary>
    /// <param name="module">The module</param>
    /// <returns>True if debugging is on for it</returns>
    public bool IsEnabled(DebugModule module) => Get(module) != 0;

    /// <summary>
    /// Whether one <see cref="DebugModule.Move"/> flag is set
    /// </summary>
    /// <param name="flag">The flag</param>
    /// <returns>True if it is set</returns>
    public bool IsEnabled(MoveDebugFlag flag) => (Get(DebugModule.Move) & (1 << (int)flag)) != 0;

    /// <summary>
    /// Write a debug line if any flag of a module is set
    /// </summary>
    /// <param name="logger">Logger of the component writing it</param>
    /// <param name="module">The module that gates it</param>
    /// <param name="message">The line, which is only formatted if it is written</param>
    public void Log(ILogger logger, DebugModule module,
                    [InterpolatedStringHandlerArgument("", "logger", "module")] ref DebugMessage message)
        => Write(logger, ref message);

    /// <summary>
    /// Write a debug line if a <see cref="DebugModule.Move"/> flag is set
    /// </summary>
    /// <param name="logger">Logger of the component writing it</param>
    /// <param name="flag">The flag that gates it</param>
    /// <param name="message">The line, which is only formatted if it is written</param>
    public void Log(ILogger logger, MoveDebugFlag flag,
                    [InterpolatedStringHandlerArgument("", "logger", "flag")] ref DebugMessage message)
        => Write(logger, ref message);

    private static void Write(ILogger logger, ref DebugMessage message)
    {
        if (message.IsEnabled)
        {
            logger.LogInformation("{Message}", message.ToStringAndClear());
        }
    }
}

/// <summary>
/// A debug line for <see cref="DebugFlags.Log(ILogger, MoveDebugFlag, ref DebugMessage)"/>, formatted
/// only when the flag that gates it is set
/// </summary>
/// <remarks>
/// The expressions in the line are not evaluated at all when it is not written, so a line may be
/// built from loops over the machine without costing anything while debugging is off. Numbers are
/// formatted in the invariant culture
/// </remarks>
[InterpolatedStringHandler]
public ref struct DebugMessage
{
    private DefaultInterpolatedStringHandler _builder;

    /// <summary>
    /// Whether the line is to be written
    /// </summary>
    public bool IsEnabled { get; }

    /// <summary>
    /// Start a line gated by a module
    /// </summary>
    /// <param name="literalLength">Length of the literal text</param>
    /// <param name="formattedCount">Number of expressions</param>
    /// <param name="flags">The debug flags</param>
    /// <param name="logger">Logger it would be written to</param>
    /// <param name="module">The module that gates it</param>
    /// <param name="isEnabled">Whether the expressions are to be evaluated</param>
    public DebugMessage(int literalLength, int formattedCount, DebugFlags flags, ILogger logger, DebugModule module,
                        out bool isEnabled)
        : this(literalLength, formattedCount, flags.IsEnabled(module) && logger.IsEnabled(LogLevel.Information), out isEnabled)
    {
    }

    /// <summary>
    /// Start a line gated by a <see cref="DebugModule.Move"/> flag
    /// </summary>
    /// <param name="literalLength">Length of the literal text</param>
    /// <param name="formattedCount">Number of expressions</param>
    /// <param name="flags">The debug flags</param>
    /// <param name="logger">Logger it would be written to</param>
    /// <param name="flag">The flag that gates it</param>
    /// <param name="isEnabled">Whether the expressions are to be evaluated</param>
    public DebugMessage(int literalLength, int formattedCount, DebugFlags flags, ILogger logger, MoveDebugFlag flag,
                        out bool isEnabled)
        : this(literalLength, formattedCount, flags.IsEnabled(flag) && logger.IsEnabled(LogLevel.Information), out isEnabled)
    {
    }

    private DebugMessage(int literalLength, int formattedCount, bool enabled, out bool isEnabled)
    {
        IsEnabled = isEnabled = enabled;
        _builder = enabled
                   ? new DefaultInterpolatedStringHandler(literalLength, formattedCount, CultureInfo.InvariantCulture)
                   : default;
    }

    /// <summary>
    /// Add literal text
    /// </summary>
    /// <param name="value">The text</param>
    public void AppendLiteral(string value) => _builder.AppendLiteral(value);

    /// <summary>
    /// Add a value
    /// </summary>
    /// <typeparam name="T">Its type</typeparam>
    /// <param name="value">The value</param>
    public void AppendFormatted<T>(T value) => _builder.AppendFormatted(value);

    /// <summary>
    /// Add a value with a format
    /// </summary>
    /// <typeparam name="T">Its type</typeparam>
    /// <param name="value">The value</param>
    /// <param name="format">The format</param>
    public void AppendFormatted<T>(T value, string? format) => _builder.AppendFormatted(value, format);

    /// <summary>
    /// The line, which empties the builder
    /// </summary>
    /// <returns>The line</returns>
    internal string ToStringAndClear() => _builder.ToStringAndClear();
}
