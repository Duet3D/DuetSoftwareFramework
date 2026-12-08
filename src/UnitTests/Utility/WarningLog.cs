using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace UnitTests.Utility;

/// <summary>A logger that keeps the warnings it is given, for a test to assert what a component warned about</summary>
/// <typeparam name="T">The component the log belongs to</typeparam>
internal sealed class WarningLog<T> : ILogger<T>
{
    /// <summary>The warnings logged, oldest first</summary>
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                            Func<TState, Exception?, string> formatter)
    {
        if (logLevel == LogLevel.Warning)
        {
            Warnings.Add(formatter(state, exception));
        }
    }
}
