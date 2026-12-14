using System.Collections.Generic;
using DuetControlServer.Utility;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace UnitTests.Utility;

/// <summary>
/// The debug flags <c>M111</c> sets and the debug lines they gate
/// </summary>
[TestFixture]
public class DebugFlagsTests
{
    [Test]
    public void EveryModuleStartsOff()
    {
        DebugFlags flags = new();
        foreach (DebugModule module in DebugFlags.Modules)
        {
            Assert.That(flags.Get(module), Is.Zero, module.ToString());
            Assert.That(flags.IsEnabled(module), Is.False, module.ToString());
        }
    }

    [Test]
    public void ModulesAreNumberedAsRrf()
    {
        Assert.That(DebugFlags.Modules, Has.Length.EqualTo(19));
        Assert.That((int)DebugModule.Move, Is.EqualTo(4));
        Assert.That((int)DebugModule.CAN, Is.EqualTo(17));
        Assert.That((int)DebugModule.Expansion, Is.EqualTo(18));
    }

    [Test]
    public void SetChangesOnlyThatModule()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Move, 0x0102);
        Assert.Multiple(() =>
        {
            Assert.That(flags.Get(DebugModule.Move), Is.EqualTo(0x0102));
            Assert.That(flags.IsEnabled(DebugModule.Move), Is.True);
            Assert.That(flags.IsEnabled(DebugModule.Heat), Is.False);
        });
    }

    [Test]
    public void AMoveFlagIsItsBit()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Move, 1 << (int)MoveDebugFlag.ZProbing);
        Assert.Multiple(() =>
        {
            Assert.That(flags.IsEnabled(MoveDebugFlag.ZProbing), Is.True);
            Assert.That(flags.IsEnabled(MoveDebugFlag.PrintAllMoves), Is.False);
        });
    }

    [Test]
    public void MoveFlagsAreNotTakenFromOtherModules()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Gcodes, 0xFFFF);
        Assert.That(flags.IsEnabled(MoveDebugFlag.PrintAllMoves), Is.False);
    }

    [Test]
    public void ChangedIsRaisedForEachModuleSet()
    {
        DebugFlags flags = new();
        List<(DebugModule, ushort)> changes = [];
        flags.Changed += (module, value) => changes.Add((module, value));

        flags.Set(DebugModule.Move, DebugFlags.DefaultFlags);
        Assert.That(changes, Is.EqualTo(new[] { (DebugModule.Move, DebugFlags.DefaultFlags) }));

        changes.Clear();
        flags.Clear();
        Assert.Multiple(() =>
        {
            Assert.That(changes, Has.Count.EqualTo(DebugFlags.Modules.Length));
            Assert.That(changes, Has.All.Matches<(DebugModule Module, ushort Flags)>(change => change.Flags == 0));
            Assert.That(flags.IsEnabled(DebugModule.Move), Is.False);
        });
    }

    [Test]
    public void ALineIsWrittenAtInformationWhenItsFlagIsSet()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Move, 1 << (int)MoveDebugFlag.PrintAllMoves);
        RecordingLog<DebugFlagsTests> log = new();

        flags.Log(log, MoveDebugFlag.PrintAllMoves, $"Move {7} at {1.5F:F3}");
        flags.Log(log, DebugModule.Move, $"module {DebugModule.Move}");

        Assert.That(log.Messages(LogLevel.Information), Is.EqualTo(new[] { "Move 7 at 1.500", "module Move" }));
    }

    [Test]
    public void NumbersAreFormattedInTheInvariantCulture()
    {
        System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
        try
        {
            DebugFlags flags = new();
            flags.Set(DebugModule.Move, DebugFlags.DefaultFlags);
            RecordingLog<DebugFlagsTests> log = new();
            flags.Log(log, MoveDebugFlag.PrintAllMoves, $"{1.5F:F1}");
            Assert.That(log.Messages(LogLevel.Information), Is.EqualTo(new[] { "1.5" }));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Test]
    public void NothingIsWrittenOrEvaluatedWhileTheFlagIsClear()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Move, 1 << (int)MoveDebugFlag.Lookahead);
        RecordingLog<DebugFlagsTests> log = new();
        int evaluated = 0;

        flags.Log(log, MoveDebugFlag.PrintAllMoves, $"{++evaluated}");
        flags.Log(log, DebugModule.Heat, $"{++evaluated}");

        Assert.Multiple(() =>
        {
            Assert.That(evaluated, Is.Zero);
            Assert.That(log.Messages(LogLevel.Information), Is.Empty);
        });
    }

    [Test]
    public void NothingIsEvaluatedWhenTheLoggerHidesInformation()
    {
        DebugFlags flags = new();
        flags.Set(DebugModule.Move, DebugFlags.DefaultFlags);
        RecordingLog<DebugFlagsTests> log = new() { MinimumLevel = LogLevel.Warning };
        int evaluated = 0;

        flags.Log(log, MoveDebugFlag.PrintAllMoves, $"{++evaluated}");

        Assert.That(evaluated, Is.Zero);
    }
}
