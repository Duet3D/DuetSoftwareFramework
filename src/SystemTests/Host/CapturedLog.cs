using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;

namespace SystemTests.Host;

/// <summary>
/// Collects DuetControlServer's log in memory instead of writing it to the console: a passing test
/// stays silent however the runner streams output, and a failing one gets the full debug-level log
/// - more than console logging ever showed - printed by <see cref="BenchFixture"/>'s teardown.
/// </summary>
/// <remarks>
/// The store is static because the host is disposed inside the test method while the outcome is
/// only known in teardown; the fixtures run sequentially, so one store per test is safe
/// </remarks>
internal sealed class CapturedLog : ILoggerProvider
{
    /// <summary>Most lines kept per test; older lines fall off the front</summary>
    private const int MaxLines = 5000;

    /// <summary>One line of the log</summary>
    /// <param name="Level">Its level</param>
    /// <param name="Message">What it says, without the time, level and category</param>
    /// <param name="Line">The whole line as printed</param>
    private readonly record struct Entry(LogLevel Level, string Message, string Line);

    private static readonly object _lock = new();
    private static readonly Queue<Entry> _entries = new();

    /// <summary>Forget the previous test's log</summary>
    public static void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    /// <summary>The captured log as one printable block</summary>
    public static string Dump()
    {
        lock (_lock)
        {
            return string.Join('\n', _entries.Select(entry => entry.Line));
        }
    }

    /// <summary>What the lines logged at one level say, oldest first</summary>
    /// <param name="level">The level</param>
    /// <returns>The messages, without their time, level and category</returns>
    public static List<string> Messages(LogLevel level)
    {
        lock (_lock)
        {
            return [.. _entries.Where(entry => entry.Level == level).Select(entry => entry.Message)];
        }
    }

    private static void Append(Entry entry)
    {
        lock (_lock)
        {
            _entries.Enqueue(entry);
            while (_entries.Count > MaxLines)
            {
                _entries.Dequeue();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            string message = formatter(state, exception);
            string line = $"{DateTime.Now:HH:mm:ss.fff} {LevelTag(logLevel)} {category}: {message}";
            if (exception is not null)
            {
                line += $"\n{exception}";
            }
            Append(new Entry(logLevel, message, line));
        }

        private static string LevelTag(LogLevel level) => level switch
        {
            LogLevel.Debug => "dbug",
            LogLevel.Information => "info",
            LogLevel.Warning => "warn",
            LogLevel.Error => "fail",
            LogLevel.Critical => "crit",
            _ => "trce"
        };
    }
}
