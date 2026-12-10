using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace UnitTests.Utility;

/// <summary>A logger that keeps what it is given, for a test to assert what a component logged</summary>
/// <typeparam name="T">The component the log belongs to</typeparam>
internal sealed class RecordingLog<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    /// <summary>The lowest level this logger says it is enabled for</summary>
    public LogLevel MinimumLevel { get; init; } = LogLevel.Trace;

    /// <summary>The warnings logged, oldest first</summary>
    public List<string> Warnings => Messages(LogLevel.Warning);

    /// <summary>The messages logged at one level, oldest first</summary>
    /// <param name="level">The level</param>
    /// <returns>The messages</returns>
    public List<string> Messages(LogLevel level) => [.. _entries.Where(entry => entry.Level == level).Select(entry => entry.Message)];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= MinimumLevel;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                            Func<TState, Exception?, string> formatter)
    {
        if (IsEnabled(logLevel))
        {
            _entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
