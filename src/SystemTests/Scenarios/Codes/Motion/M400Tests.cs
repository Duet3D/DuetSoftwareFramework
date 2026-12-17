using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M400, waiting for the machine to stop</summary>
/// <remarks>
/// Partial: RRF's M400 (GCodes::ExecuteM400, GCodes5.cpp) also releases the axes and extruders the current motion system
/// owns that the current tool does not, unless S1 is given or a probing state is active. That only shows with more than
/// one motion system, so those scenarios wait for motion system locking (M596) to be done in DSF
/// </remarks>
[TestFixture]
[GCode("M400")]
public class M400Tests : BenchFixture
{
    /// <summary>
    /// M400 waits for the queued moves to finish, so afterwards the live machine position has
    /// reached the commanded target
    /// </summary>
    /// <remarks>RRF GCodes2.cpp case 400 locks the movement system and waits for standstill; the
    /// live position is Move.cpp machinePosition</remarks>
    [Test]
    public async Task M400WaitsForStandstill()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        await bench.Host.ExecuteCodeAsync("G91");
        await bench.Host.ExecuteCodeAsync("G1 X5 F6000");
        string reply = await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(reply, Reply.IsEmpty, "M400 executes without error (RRF GCodes2.cpp case 400)");

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(5 * Machines.XyStepsPerMm),
                    "after M400 the whole 5 mm move has been sent (RRF GCodes2.cpp case 400)");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(5.0).Within(1e-3),
                    "after M400 move.axes[0].userPosition is at the target (RRF Move.cpp userPosition)");
        await bench.WaitForMachinePositionAsync(0, 5.0);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition), Is.EqualTo(5.0).Within(1e-3),
                    "after M400 move.axes[0].machinePosition settles at the target (RRF Move.cpp machinePosition)");
    }

    /// <summary>M400 does not answer while a queued move is still to run</summary>
    /// <remarks>
    /// RRF truth: ExecuteM400 (GCodes5.cpp) returns notFinished until LockCurrentMovementSystemAndWaitForStandstill succeeds.
    /// Regression: m400-wait-for-moves-to-finish, whose M400 answers only after two seconds of travel
    /// </remarks>
    [Test]
    public async Task M400WaitsForAQueuedMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();

        (bool answeredWhileMoving, string reply) = await bench.RunWhileAMoveIsQueuedAsync(timeline, "M400");

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "M400 waited for the queued X move");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>M400 waits for the moves another channel queued, not only its own</summary>
    /// <remarks>
    /// RRF truth: LockCurrentMovementSystemAndWaitForStandstill (GCodes.cpp) waits until the motion system's whole queue has
    /// run, whichever input queued the moves; with one motion system that is every move. The emulation bench sends every step
    /// on one channel, so this rests on the source
    /// </remarks>
    [Test]
    public async Task M400WaitsForAnotherChannelsMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90", DuetAPI.CodeChannel.Telnet));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600", DuetAPI.CodeChannel.Telnet);

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileMoving = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "M400 on HTTP waited for the move Telnet queued");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>M400 waits for a move that only extrudes</summary>
    /// <remarks>
    /// RRF truth: the standstill M400 waits for covers every drive of the motion system, extruders included. Seen on the
    /// emulation bench: after G1 E20 F300, M400 answers once the extruder has reached 20
    /// </remarks>
    [Test]
    public async Task M400WaitsForAnExtruderOnlyMove()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, "M83", Machines.Xyze.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 E20 F300");

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileExtruding = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileExtruding, Is.False, "M400 waited for the extrusion");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>With nothing moving, M400 answers at once</summary>
    /// <remarks>
    /// RRF truth: LockCurrentMovementSystemAndWaitForStandstill succeeds at once when nothing is queued. Seen on the emulation
    /// bench: M400 with nothing moving answers with nothing
    /// </remarks>
    [Test]
    public async Task WithNothingMovingM400AnswersAtOnce()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));

        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredAtOnce = m400.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m400);

        Assert.Multiple(() =>
        {
            Assert.That(answeredAtOnce, Is.True, "nothing to wait for, so the frozen timeline does not hold M400 back");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>M400 takes S0 and S1, and ignores a parameter it does not use</summary>
    /// <remarks>
    /// RRF truth: ExecuteM400 reads S with TryGetLimitedUIValue('S', ..., 2), so 0 and 1 are taken, and a fraction is read as its
    /// whole part; P is never read. S1 keeps the axes the motion system owns, which only shows with several motion systems.
    /// Regression: m400-release-axes, where M400 S1 answers with nothing. Seen on the emulation bench: M400 S0, M400 S1,
    /// M400 S1.5 and M400 P3 all answer with nothing
    /// </remarks>
    [TestCase("M400 S0")]
    [TestCase("M400 S1")]
    [TestCase("M400 S1.5")]
    [TestCase("M400 P3")]
    public async Task M400TakesS0AndS1(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
    }

    /// <summary>M400 refuses an S above 1, and a negative one</summary>
    /// <remarks>
    /// RRF truth: TryGetLimitedUIValue('S', ..., 2) refuses 2 and above as too high, and reads S as unsigned, so a minus sign
    /// is not a number. Seen on the emulation bench: M400 S2 is "parameter 'S' too high" and M400 S-1 is "expected number
    /// after 'S'"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M400RefusesAnSOtherThan0Or1()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        string tooHigh = await bench.Host.ExecuteCodeAsync("M400 S2");
        string negative = await bench.Host.ExecuteCodeAsync("M400 S-1");

        Assert.Multiple(() =>
        {
            Assert.That(tooHigh, Reply.IsError(CodeErrors.ParameterTooHigh('S')));
            Assert.That(negative, Reply.IsError(CodeErrors.ExpectedNumber('S')));
        });
    }
}
