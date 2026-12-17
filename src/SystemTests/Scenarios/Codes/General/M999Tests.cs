using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M999, restarting the machine or an expansion board</summary>
/// <remarks>
/// RRF truth (GCodes2.cpp case 999, 3.7-dev): B naming another board sends it a reset request; A naming an enabled PanelDue
/// port resets the PanelDue; anything else, B naming the main board included, answers, waits a second for the reply to get
/// out, then resets the main board (with P"ERASE", into its bootloader). On the SBC the main board's reset is the reset
/// request across the link, after which this program stops and is restarted. The bench has no serial port, so what a
/// PanelDue receives is not seen; that the machine is left running is
/// </remarks>
[TestFixture]
[GCode("M999")]
public class M999Tests : BenchFixture
{
    /// <summary>Start a bench and return it with a task that completes when this program begins to stop</summary>
    private static async Task<(Bench Bench, Task Stopping)> StartWatchingStopAsync()
    {
        Bench bench = await Bench.StartAsync();
        TaskCompletionSource stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bench.Host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(stopping.SetResult);
        return (bench, stopping.Task);
    }

    /// <summary>
    /// M999 B restarts an expansion board and expects no reply from it
    /// </summary>
    /// <remarks>
    /// The board goes away without answering, so what a regression would look like is the main board
    /// starting to expect a reply - which would turn every board restart into a spurious timeout
    /// error. The regression cases are <c>testcases/can/m999-restart-expansion-6hc.yaml</c> and
    /// <c>m999-restart-expansion-1hcl.yaml</c>, which list the code under <c>no_reply</c> for that
    /// reason and dwell fifteen seconds afterwards so the board is back before the next case runs
    /// </remarks>
    [Test]
    public async Task M999RestartsAnExpansionBoard()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M999 B{Machines.DriverBoard}");
        Assert.That(reply, Reply.IsNotError, "restarting a board is not an error");

        (byte board, _) = bench.CanMaster.LastCanMessage<CanMessageReset>();
        Assert.That(board, Is.EqualTo(Machines.DriverBoard), "the reset goes to the board B named");
    }

    /// <summary>Restarting an expansion board leaves the main board and this program running</summary>
    /// <remarks>
    /// RRF truth: with B naming another board, case 999 breaks after ExpansionManager::ResetRemote and never reaches the main
    /// board's own reset
    /// </remarks>
    [Test]
    public async Task RestartingAnExpansionBoardLeavesTheMachineRunning()
    {
        (Bench bench, Task stopping) = await StartWatchingStopAsync();
        await using (bench)
        {
            await bench.Host.ExecuteCodeAsync($"M999 B{Machines.DriverBoard}");
            await Task.Delay(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Empty, "the main board was not reset");
                Assert.That(stopping.IsCompleted, Is.False, "and this program carries on");
            });
        }
    }

    /// <summary>M999 B answers with what the board said before it went</summary>
    /// <remarks>
    /// RRF truth: ExpansionManager::ResetRemote returns CanInterface::SendRequestAndGetStandardReply, which copies the text
    /// of the board's standard reply into the code's reply. Regression: m999-restart-expansion-6hc, where board 1 answers
    /// the reset with result ok and "Board 1 resetting". The emulation bench has no expansion board to ask
    /// </remarks>
    [Test]
    public async Task TheBoardsAnswerIsPassedOn()
    {
        await using Bench bench = await Bench.StartAsync();
        bench.CanMaster.AnswerWith<CanMessageReset>(_ => (CodeResult.Ok, $"Board {Machines.DriverBoard} resetting"));

        string reply = await bench.Host.ExecuteCodeAsync($"M999 B{Machines.DriverBoard}");

        Assert.That(reply, Reply.IsSuccess($"Board {Machines.DriverBoard} resetting"));
    }

    /// <summary>A board that does not answer the reset request is reported as a timeout</summary>
    /// <remarks>
    /// RRF truth: ExpansionManager::ResetRemote sends the request with CanInterface::SendRequestAndGetStandardReply, which
    /// reports a response timeout when no reply comes. Regression: m999-restart-expansion-6hc, where the board answers
    /// "Board 1 resetting" before it goes
    /// </remarks>
    [Test]
    public async Task ABoardThatDoesNotAnswerTheResetIsReported()
    {
        await using Bench bench = await Bench.With().WithController(fake => fake.NeverAnswer<CanMessageReset>()).StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync($"M999 B{Machines.DriverBoard}");

        Assert.That(reply, Reply.IsError(CodeErrors.CanResponseTimeout(Machines.DriverBoard)));
    }

    /// <summary>B must name a CAN address</summary>
    /// <remarks>
    /// RRF truth: GCodeBuffer::GetCanAddress reads B with GetLimitedUIValue('B', MaxCanAddress + 1), MaxCanAddress being
    /// 126, and reads it as unsigned. So B127 is too high and B-1 is not a number. Seen on the emulation bench: M999 B127
    /// is "parameter 'B' too high" and M999 B-1 is "expected number after 'B'", and the machine stays idle. The second
    /// is checked only as an error, as its wording is the parser's
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task BMustNameACanAddress()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M999 B127"), Reply.IsError(CodeErrors.ParameterTooHigh('B')));
            Assert.That(await bench.Host.ExecuteCodeAsync("M999 B-1"), Reply.IsError());
            Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Empty, "nothing was reset");
        });
    }

    /// <summary>A must name a PanelDue port</summary>
    /// <remarks>
    /// RRF truth: case 999 reads A with GetLimitedUIValue('A', FirstAuxChannel, NumSerialChannels); on a Duet 3 MB6HC the
    /// PanelDue ports are serial channels 2 and 3. Seen on the emulation bench: M999 A1 is "parameter 'A' too low" and
    /// M999 A4 is "parameter 'A' too high", and the machine stays idle
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AMustNameAPanelDuePort()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M999 A1"), Reply.IsError(CodeErrors.ParameterTooLow('A')));
            Assert.That(await bench.Host.ExecuteCodeAsync("M999 A4"), Reply.IsError(CodeErrors.ParameterTooHigh('A')));
            Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Empty, "nothing was reset");
        });
    }

    /// <summary>B may name the address an expansion board takes while its firmware is updated</summary>
    /// <remarks>
    /// RRF truth: case 999 reads B with GetCanAddress('B', true, true), whose last argument allows addresses up to
    /// MaxCanAddress, 126, the address a 3HC takes for a firmware update. So M999 B126 sends the reset request there.
    /// No board answers at that address on the bench, so the reply is not checked
    /// </remarks>
    [Test]
    public async Task BMayNameTheFirmwareUpdateAddress()
    {
        await using Bench bench = await Bench.StartAsync();

        await bench.Host.ExecuteCodeAsync($"M999 B{CanId.Exp3HCFirmwareUpdateAddress}");

        (byte board, _) = bench.CanMaster.LastCanMessage<CanMessageReset>();
        Assert.That(board, Is.EqualTo(CanId.Exp3HCFirmwareUpdateAddress));
    }

    /// <summary>M999 A naming an enabled PanelDue port resets the PanelDue and leaves the machine running</summary>
    /// <remarks>
    /// RRF truth: when the port A names is enabled, case 999 sends the PanelDue {"controlCommand":"reset"}, or with
    /// P"ERASE" the command that also erases its firmware, and breaks before the main board's reset. Any other P sends the
    /// PanelDue nothing, and still breaks there. Seen on the emulation bench: after M575 P2 S1 B57600, M999 A2, M999 A2
    /// P"ERASE" and M999 A2 P"FOO" answer nothing and the board's up time carries on; on A3, the port the emulator itself
    /// talks on, M999 A3 answers with the reset command and M999 A3 P"FOO" with nothing
    /// </remarks>
    [TestCase("M999 A2")]
    [TestCase("M999 A2 P\"ERASE\"")]
    [TestCase("M999 A2 P\"FOO\"")]
    [Category("KnownGap")]
    public async Task AnEnabledPanelDuePortIsResetInsteadOfTheMachine(string code)
    {
        (Bench bench, Task stopping) = await StartWatchingStopAsync();
        await using (bench)
        {
            await bench.Host.ExecuteCodeAsync("M575 P2 S1 B57600");

            string reply = await bench.Host.ExecuteCodeAsync(code);
            await Task.Delay(TimeSpan.FromSeconds(2));

            Assert.Multiple(() =>
            {
                Assert.That(reply, Reply.IsEmpty);
                Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Empty, "the main board was not reset");
                Assert.That(stopping.IsCompleted, Is.False, "and this program carries on");
            });
        }
    }

    /// <summary>
    /// M999 answers first, then resets the main board across the link and stops this program, so that it can be started
    /// again against the restarted board
    /// </summary>
    /// <remarks>
    /// RRF truth: case 999 dwells a second so that the reply gets out, then resets. Regression: m999-restart-mainboard,
    /// where the board stops answering for the whole of its boot
    /// </remarks>
    [Test]
    public async Task M999ResetsTheMainBoardAndStopsTheProgram()
    {
        (Bench bench, Task stopping) = await StartWatchingStopAsync();
        await using (bench)
        {
            string reply = await bench.Host.ExecuteCodeAsync("M999");
            bool stoppedBeforeTheReply = stopping.IsCompleted;
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Multiple(() =>
            {
                Assert.That(reply, Reply.IsEmpty);
                Assert.That(stoppedBeforeTheReply, Is.False, "the reply came before the program stopped");
                Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Not.Empty, "the reset reached the controller");
            });
        }
    }

    /// <summary>
    /// M999 B naming the main board's own address, M999 P"ERASE", and M999 with a parameter it does not use all reset the
    /// main board as M999 does
    /// </summary>
    /// <remarks>
    /// RRF truth: B is acted on only when it names another board; P"ERASE" changes only the reset reason, sending the board
    /// to its bootloader; any other parameter is not read. Each of these reaches the main board's reset. M999 A2 names a
    /// PanelDue port (the first of channels 2 and 3 on an MB6HC) that no M575 has enabled, and case 999 then goes on to the
    /// main board's reset as well
    /// </remarks>
    [TestCase("M999 B0")]
    [TestCase("M999 P\"ERASE\"")]
    [TestCase("M999 S1")]
    [TestCase("M999 A2")]
    [Category("KnownGap")]
    public async Task OtherFormsResetTheMainBoard(string code)
    {
        (Bench bench, Task stopping) = await StartWatchingStopAsync();
        await using (bench)
        {
            string reply = await bench.Host.ExecuteCodeAsync(code);
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Multiple(() =>
            {
                Assert.That(reply, Reply.IsEmpty);
                Assert.That(bench.CanMaster.SbcPackets(SbcRequest.Reset), Is.Not.Empty, "the reset reached the controller");
            });
        }
    }
}
