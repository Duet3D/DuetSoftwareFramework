using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetEmulation;
using DuetEmulation.Boards;
using DuetEmulation.Captures;
using NUnit.Framework;

namespace EmulationTests.Scenarios;

/// <summary>
/// A code that changes a value the object model reports live, such as <c>move.axes[].machinePosition</c>,
/// has the change recorded in its own step, after its reply, on both stacks. A stack republishes live
/// values on a timer that only emulated time moves on (<see cref="Bench.RefreshLiveValuesAsync"/>), and a
/// code that needs nothing from the controller takes no emulated time of its own
/// </summary>
/// <remarks>
/// On RepRapFirmware nothing waits for the refresh: the M409 reads of the object model take long enough
/// for <c>GCodes::Spin</c> to fetch the machine coordinates again (<c>MachineCoordinateRefreshMillis</c>).
/// These tests pin that, so that a faster read shows here rather than as a difference between the stacks
/// </remarks>
[TestFixture(Stack.Rrf, Category = nameof(Stack.Rrf))]
[TestFixture(Stack.Dsf, Category = nameof(Stack.Dsf))]
[Category("Emulation")]
public class LiveValueTests(Stack stack)
{
    private const string MachinePosition = "move.axes[0].machinePosition";

    // X on an expansion board, since under DSF the main board has no drivers of its own
    private static readonly Dictionary<int, BoardType> Boards = new() { [1] = BoardTypes.Exp3hc };

    private const string Axes = "M584 X1.0\nM564 H0 S0\n";

    [Test]
    public async Task AG92ChangesTheMachinePositionInItsOwnStep()
    {
        const string config = Axes;
        await using Bench bench = await Bench.StartAsync(stack, Boards, config, Runs.Directory(this));
        Recorder recorder = await Recorder.StartAsync(bench, Recorder.Header(nameof(AG92ChangesTheMachinePositionInItsOwnStep), stack, Boards, config));

        await recorder.SendCodeAsync("G92 X10");
        await recorder.SendCodeAsync("M115");

        List<CaptureEvent> step = StepOf(recorder.Capture, e => e is CodeSent { Code: "G92 X10" }, e => e is CodeSent);
        int replied = step.FindIndex(e => e is CodeReplied);
        int changed = step.FindIndex(e => e is ObjectModelChanged { Path: MachinePosition });
        Assert.That(changed, Is.GreaterThan(replied), $"the machine position changes in the G92 step, after its reply:\n{Describe(step)}");
        Assert.That(((ObjectModelChanged)step[changed]).New?.GetValue<double>(), Is.EqualTo(10.0).Within(1e-3));
    }

    [Test]
    public async Task AG92AtTheEndOfConfigChangesTheMachinePositionInTheConfigStep()
    {
        const string config = Axes + "G92 X5\n";
        await using Bench bench = await Bench.StartAsync(stack, Boards, config, Runs.Directory(this), holdConfig: true);
        Recorder recorder = await Recorder.StartAsync(bench, Recorder.Header(nameof(AG92AtTheEndOfConfigChangesTheMachinePositionInTheConfigStep), stack, Boards, config));

        await recorder.RunConfigAsync();

        // What the config step recorded, which is the snapshot the next step starts from. Under DSF the axis
        // only exists once config.g has made it, so its whole entry is the change rather than its position
        Assert.That(ObjectModelKey.Select(recorder.ObjectModel, MachinePosition)?.GetValue<double>(), Is.EqualTo(5.0).Within(1e-3),
                    $"the machine position is 5 by the end of the config step:\n{Describe(StepOf(recorder.Capture, e => e is ConfigStarted, _ => false))}");
    }

    // The events from the first that starts the step up to the next that starts another
    private static List<CaptureEvent> StepOf(MachineCapture capture, System.Func<CaptureEvent, bool> starts, System.Func<CaptureEvent, bool> next) =>
        [.. capture.Events.SkipWhile(e => !starts(e)).Take(1).Concat(capture.Events.SkipWhile(e => !starts(e)).Skip(1).TakeWhile(e => !next(e)))];

    private static string Describe(IEnumerable<CaptureEvent> events) => string.Join('\n', events.Select(e => e.ToString()));
}
