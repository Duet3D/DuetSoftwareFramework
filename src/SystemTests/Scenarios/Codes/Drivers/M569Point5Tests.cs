using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Link.Expansion;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Drivers;

/// <summary>
/// M569.5, closed loop data collection: the request that starts a board streaming samples, the CSV
/// the samples are written to as they arrive, and what a bare form reports while it is happening
/// </summary>
/// <remarks>
/// The bench half of <c>lib/DuetRegressionTesting/testcases/drivers/m569-5-closed-loop-data-collection.yaml</c>.
/// It is the only place in the suite where a board sends a sustained stream of unsolicited data, so
/// the scenario drives both halves: the command, which is answered as soon as the board accepts it,
/// and the <c>closedLoopData</c> packets that follow it
/// </remarks>
[TestFixture]
[GCode("M569.5")]
public class M569Point5Tests : BenchFixture
{
    /// <summary>
    /// The filter <c>m569-5-closed-loop-data-collection.yaml</c> collects with: the raw encoder
    /// reading, the measured motor steps and the current error
    /// </summary>
    /// <remarks>
    /// CANlib's CL_RECORD_RAW_ENCODER_READING, CL_RECORD_CURRENT_MOTOR_STEPS and
    /// CL_RECORD_CURRENT_ERROR (Duet3Common.h), which are bits 0, 1 and 3
    /// </remarks>
    private const int Filter = 0b1011;

    /// <summary>
    /// A bare M569.5 P is a status request, and says so as a warning while nothing is being collected
    /// </summary>
    /// <remarks>
    /// RRF ClosedLoop.cpp:119 notes that the closed loop plugin relies on the severity being a
    /// warning, which is why the reference records one
    /// </remarks>
    [Test]
    public async Task M569Point5ReportsThatNothingIsBeingCollected()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(DriversRig.ClosedLoopBoard, 0)}"),
                    Reply.IsWarning("Closed loop data is not being collected"));
    }

    /// <summary>
    /// M569.5 with S asks the board to collect, and the parameters reach it in their own message
    /// </summary>
    /// <remarks>
    /// <c>testcases/drivers/m569-5-closed-loop-data-collection.yaml</c>: S is the number of samples,
    /// A the collection mode, R the rate, D the variables to record and V the movement to make
    /// </remarks>
    [Test]
    public async Task M569Point5AsksTheBoardToCollect()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        string reply = await bench.Host.ExecuteCodeAsync(
            $"M569.5 P{Expansion.Driver(DriversRig.ClosedLoopBoard, 0)} F\"drt-m569-5-data.csv\" S200 A0 R100 D{Filter} V0");
        Assert.That(reply, Reply.IsEmpty, "the board took the request");

        (byte board, CanMessageStartClosedLoopDataCollection sent) =
            bench.CanMaster.LastCanMessage<CanMessageStartClosedLoopDataCollection>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(DriversRig.ClosedLoopBoard), "the driver's board is asked");
            Assert.That(sent.DeviceNumber, Is.EqualTo(0), "for its own driver number");
            Assert.That(sent.NumSamples, Is.EqualTo(200));
            Assert.That(sent.Mode, Is.EqualTo(0));
            Assert.That(sent.Rate, Is.EqualTo(100));
            Assert.That(sent.Filter, Is.EqualTo(Filter));
            Assert.That(sent.Movement, Is.EqualTo(0));
        });

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(DriversRig.ClosedLoopBoard, 0)}"),
                    Reply.IsSuccess("Collecting sample: 0/200"),
                    "and while it is collecting, the bare form says how far it has got");
    }

    /// <summary>
    /// The samples the board streams back are written to the file, one line each, under the headings
    /// the filter asked for, and the run is recorded against the board when the last packet arrives
    /// </summary>
    /// <remarks>
    /// <c>testcases/drivers/m569-5-closed-loop-data-collection.yaml</c>, whose delta is
    /// <c>boards[2].closedLoop.points 0 -&gt; 200</c> and <c>runs 0 -&gt; 1</c>. The count is the
    /// samples that arrived rather than the samples asked for, which is what makes a run that stopped
    /// early tell a client so (RRF ExpansionManager::AddClosedLoopRun)
    /// </remarks>
    [Test]
    public async Task M569Point5WritesTheSamplesItIsSent()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync(
            $"M569.5 P{Expansion.Driver(board, 0)} F\"drt-m569-5-data.csv\" S4 A0 R100 D{Filter} V0");

        // Two packets of two samples, as a board sends them: as many as fit, then the rest
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: Filter,
                                             samples: [(0.0f, 100, 1.5f, 0.25f), (0.01f, 101, 1.6f, -0.25f)],
                                             lastPacket: false);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 2, filter: Filter,
                                             samples: [(0.02f, 102, 1.7f, 0.0f), (0.03f, 103, 1.8f, 0.5f)],
                                             lastPacket: true);

        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1,
                                           "boards[].closedLoop.runs");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Boards[board].ClosedLoop!.Points), Is.EqualTo(4),
                        "boards[].closedLoop.points is how many samples arrived, not how many were asked for");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Boards[board].ClosedLoop!.Runs), Is.EqualTo(1),
                        "and runs counts the collection that finished");
        });

        string[] lines = File.ReadAllLines(Path.Combine(bench.Host.Sd.Root, "sys", "closed-loop", "drt-m569-5-data.csv"));
        Assert.Multiple(() =>
        {
            Assert.That(lines[0], Is.EqualTo("Sample,Timestamp,Raw Encoder Reading,Measured Motor Steps,Current Error"),
                        "the heading names the variables the filter selected, in the order they are packed");
            Assert.That(lines[1], Is.EqualTo("0,0.00,100,1.50,0.25"));
            Assert.That(lines[4], Is.EqualTo("3,0.03,103,1.80,0.50"));
            Assert.That(lines, Has.Length.EqualTo(5), "a heading and one line per sample");
        });

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)}"),
                    Reply.IsWarning("Closed loop data is not being collected"),
                    "and the collection is over, so the bare form says so again");
    }

    /// <summary>
    /// A packet that does not carry on from the last one means samples went missing, which the file
    /// records before the collection stops
    /// </summary>
    /// <remarks>
    /// RRF ClosedLoop::ProcessReceivedData: what is in the file is no longer one run, so it says so
    /// rather than leaving a gap for a reader to find
    /// </remarks>
    [Test]
    public async Task M569Point5RecordsLostSamples()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"lost.csv\" S4 A0 R100 D{Filter} V0");
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: Filter,
                                             samples: [(0.0f, 100, 1.5f, 0.25f)], lastPacket: false);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 3, filter: Filter,
                                             samples: [(0.03f, 103, 1.8f, 0.5f)], lastPacket: false);

        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1,
                                           "boards[].closedLoop.runs after the interrupted run");

        string[] lines = File.ReadAllLines(Path.Combine(bench.Host.Sd.Root, "sys", "closed-loop", "lost.csv"));
        Assert.Multiple(() =>
        {
            Assert.That(lines[^1], Is.EqualTo("Data lost"));
            Assert.That(lines, Has.Length.EqualTo(3), "the heading, the one sample that arrived, and the note");
        });
    }

    /// <summary>
    /// A second collection while one is running is refused, so the samples of two runs never end up
    /// interleaved in one file
    /// </summary>
    /// <remarks>RRF ClosedLoop.cpp:139</remarks>
    [Test]
    public async Task M569Point5RefusesASecondCollection()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"first.csv\" S4 A0 R100 D{Filter} V0");
        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"second.csv\" S4 A0 R100 D{Filter} V0"),
                    Reply.IsError("Closed loop data is already being collected"));
    }

    /// <summary>A file name outside the SD card cannot be created, which leaves nothing collecting</summary>
    /// <remarks>RRF ClosedLoop::StartDataCollection answers a file it cannot open with "failed to create data collection file"</remarks>
    [Test]
    public async Task M569Point5RefusesAFileItCannotCreate()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        string driver = DriversRig.ClosedLoopDriver(0);

        string reply = await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"0:/../outside.csv\" S4 D{Filter}");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("failed to create data collection file"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Is.Empty);
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver}"), Reply.IsWarning("Closed loop data is not being collected"),
                        "and nothing is left collecting");
        });
    }

    /// <summary>A second collection is refused as one, before its other parameters are read</summary>
    /// <remarks>RRF ClosedLoop::StartDataCollection checks for a collection in progress before it reads A, D, R and V</remarks>
    [Test]
    public async Task M569Point5RefusesASecondCollectionBeforeReadingItsParameters()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"first.csv\" S4 A0 R100 D{Filter} V0");
        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"second.csv\" S4 A2 D{Filter}"),
                    Reply.IsError("Closed loop data is already being collected"));
    }

    /// <summary>
    /// A board that never answers the request leaves nothing behind, so the next collection can start
    /// </summary>
    /// <remarks>
    /// The claim on the collection has to be given up whether the board refused or simply did not
    /// answer: a timeout is not an error reply, and treating it as success would hold the file open
    /// and refuse every later M569.5 with "already being collected" until a restart
    /// </remarks>
    [Test]
    public async Task M569Point5ReleasesTheCollectionWhenTheBoardDoesNotAnswer()
    {
        await using Bench bench = await Bench.With(DriversRig.Config)
                                             .WithController(canMaster => canMaster.NeverAnswer<CanMessageStartClosedLoopDataCollection>())
                                             .StartAsync();
        const byte board = DriversRig.ClosedLoopBoard;

        string reply = await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"unanswered.csv\" S4 A0 R100 D{Filter} V0");
        Assert.That(reply, Reply.IsError(CodeErrors.CanResponseTimeout(board, CanMessageType.StartClosedLoopDataCollection)), "the board is reported as not having answered");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)}"),
                        Reply.IsWarning("Closed loop data is not being collected"),
                        "and nothing is left collecting, so the next one can start");
            Assert.That(await bench.Host.ReadModelAsync(model => (model.Boards[board].ClosedLoop?.Runs, model.Boards[board].ClosedLoop?.Points)),
                        Is.EqualTo(((int?)1, (int?)0)), "the closed file counts as a run with no points (RRF CloseDataCollectionFile)");
        });
    }

    /// <summary>
    /// A sample count or rate outside what the message can carry is refused rather than wrapped
    /// </summary>
    /// <remarks>
    /// RepRapFirmware reads both with <c>TryGetLimitedUIValue</c> (ClosedLoop.cpp:112 and :150).
    /// Casting instead would make S70000 collect 4464 samples and S-1 collect 65535, neither of them
    /// what was asked for and neither of them reported
    /// </remarks>
    [TestCase("S70000")]
    [TestCase("S-1")]
    [TestCase("S4 R70000")]
    public async Task M569Point5RefusesAValueItCannotCarry(string parameters)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.Multiple(() =>
        {
            Assert.That(bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(DriversRig.ClosedLoopBoard, 0)} {parameters} D{Filter}")
                             .Result,
                        Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Is.Empty);
        });
    }

    /// <summary>An A that names no collection mode is refused, and nothing is asked of the board</summary>
    /// <remarks>ClosedLoop.cpp:148 reads A with <c>TryGetLimitedUIValue</c>: 0 starts at once and 1 on the next move</remarks>
    [TestCase(2)]
    [TestCase(-1)]
    public async Task M569Point5RefusesAnAThatNamesNoMode(int mode)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        string reply = await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(DriversRig.ClosedLoopBoard, 0)} S200 A{mode} D{Filter}");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.InvalidEnumValue<ClosedLoopDataCollector.CollectionMode>('A')));
            Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Is.Empty);
        });
    }

    /// <summary>
    /// S0 asks for no samples at all, which is a file with only its heading, a run of no points and nothing asked of the board
    /// </summary>
    /// <remarks>RRF ClosedLoop.cpp:196 closes the file at once, and CloseDataCollectionFile counts the run</remarks>
    [Test]
    public async Task M569Point5WithNoSamplesRecordsNothing()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        string reply = await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"empty.csv\" S0 D{Filter}");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsWarning("no samples recorded"));
            Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Is.Empty,
                        "the board is never asked for a collection there is nothing to collect");
            Assert.That(File.Exists(ClosedLoopFile(bench, "empty.csv")), Is.True, "the file is kept");
            Assert.That(await bench.Host.ReadModelAsync(model => (model.Boards[board].ClosedLoop?.Runs, model.Boards[board].ClosedLoop?.Points)),
                        Is.EqualTo(((int?)1, (int?)0)), "and counts as a run with no points");
        });
    }

    /// <summary>M569.5 does not wait for the machine to stop</summary>
    /// <remarks>RRF CanInterface::ConfigureRemoteDriver case 5 goes straight to ClosedLoop::StartDataCollection</remarks>
    [Test]
    public async Task M569Point5DoesNotWaitForStandstill()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(DriversRig.Config).SteppedBy(timeline).StartAsync();

        (bool answered, string reply) = await bench.RunWhileAMoveIsQueuedAsync(
            timeline, $"M569.5 P{DriversRig.ClosedLoopDriver(0)} F\"moving.csv\" S4 A0 R100 D{Filter} V0");
        Assert.That(answered, Is.True, "M569.5 answers without waiting for the X move");
        Assert.That(reply, Reply.IsEmpty);
    }

    /// <summary>A1 starts the collection on the next move and V names the movement to make, and both reach the board</summary>
    /// <remarks>RRF ClosedLoop::StartDataCollection passes A and V to CanInterface::StartClosedLoopDataCollection as they were given</remarks>
    [Test]
    public async Task M569Point5CarriesTheModeAndMovement()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{DriversRig.ClosedLoopDriver(0)} F\"tuning.csv\" S200 A1 R100 D{Filter} V1"),
                    Reply.IsEmpty);

        (_, CanMessageStartClosedLoopDataCollection sent) = bench.CanMaster.LastCanMessage<CanMessageStartClosedLoopDataCollection>();
        Assert.Multiple(() =>
        {
            Assert.That(sent.Mode, Is.EqualTo((byte)ClosedLoopDataCollector.CollectionMode.OnNextMove), "A1 starts on the next move");
            Assert.That(sent.Movement, Is.EqualTo(1), "V is the movement to make while collecting");
        });
    }

    /// <summary>
    /// A board that refuses the collection makes the code an error with its reason, and leaves no file and nothing collecting
    /// </summary>
    /// <remarks>
    /// RRF ClosedLoop::StartDataCollection closes and deletes the file when the board answers worse than a warning;
    /// Duet3Expansion ClosedLoop::ProcessM569Point5 refuses a driver with no encoder
    /// </remarks>
    [Test]
    public async Task M569Point5ReportsTheBoardsRefusal()
    {
        const string refusal = "No encoder has been configured";
        await using Bench bench = await Bench.With(DriversRig.Config)
                                             .WithController(canMaster => canMaster.ReportWith<CanMessageStartClosedLoopDataCollection>(refusal, CodeResult.Error))
                                             .StartAsync();
        string driver = DriversRig.ClosedLoopDriver(0);

        string reply = await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"refused.csv\" S4 A0 R100 D{Filter} V0");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(refusal));
            Assert.That(File.Exists(ClosedLoopFile(bench, "refused.csv")), Is.False, "the file is deleted");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver}"), Reply.IsWarning("Closed loop data is not being collected"),
                        "and nothing is left collecting");
            Assert.That(await bench.Host.ReadModelAsync(model => (model.Boards[DriversRig.ClosedLoopBoard].ClosedLoop?.Runs,
                                                                  model.Boards[DriversRig.ClosedLoopBoard].ClosedLoop?.Points)),
                        Is.EqualTo(((int?)1, (int?)0)), "the closed file still counts as a run with no points (RRF CloseDataCollectionFile)");
        });
    }

    /// <summary>
    /// A packet that claims more samples than it carries cannot be read, which the file records before the collection stops
    /// </summary>
    /// <remarks>RRF ClosedLoop::ProcessReceivedData checks the packet length against dataBytesPerSample * numSamples</remarks>
    [Test]
    public async Task M569Point5RecordsBadData()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"bad.csv\" S4 A0 R100 D{Filter} V0");
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: Filter,
                                             samples: [(0.0f, 100, 1.5f, 0.25f)], lastPacket: false);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 1, filter: Filter, numSamples: 2,
                                             data: new byte[16], lastPacket: false);
        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1, "boards[].closedLoop.runs after the bad packet");

        string[] lines = File.ReadAllLines(ClosedLoopFile(bench, "bad.csv"));
        Assert.Multiple(async () =>
        {
            Assert.That(lines, Is.EqualTo(new[] { "Sample,Timestamp,Raw Encoder Reading,Measured Motor Steps,Current Error", "0,0.00,100,1.50,0.25", "Bad data received" }),
                        "nothing of the short packet is written");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)}"), Reply.IsWarning("Closed loop data is not being collected"));
        });
    }

    /// <summary>
    /// A last packet that says the board's buffer overflowed or it took a bad sample ends the file with a note of each, in that order
    /// </summary>
    /// <remarks>RRF ClosedLoop::ProcessReceivedData, on the last packet</remarks>
    [Test]
    public async Task M569Point5NotesAnOverflowAndBadSamples()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"notes.csv\" S1 A0 R100 D0 V0");
        byte[] timestamp = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(timestamp, 0.25f);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: 0, numSamples: 1, data: timestamp, lastPacket: true,
                                             overflowed: true, badSample: true);
        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1, "boards[].closedLoop.runs");

        string[] lines = File.ReadAllLines(ClosedLoopFile(bench, "notes.csv"));
        Assert.That(lines[1..], Is.EqualTo(new[] { "0,0.25", "Buffer overflowed", "Data contains bad sample(s)" }));
    }

    /// <summary>
    /// Half precision values are written to one decimal place, and the unsigned and signed 16-bit values as integers
    /// </summary>
    /// <remarks>
    /// RRF ClosedLoop::ProcessReceivedData: <c>%.1f</c> of FetchLEF16 for the PID terms, <c>%u</c> of FetchLEU16 for the
    /// step phases and the phase shift, and <c>%d</c> of FetchLEI16 for the coil currents
    /// </remarks>
    [Test]
    public async Task M569Point5WritesSixteenBitColumns()
    {
        // CANlib's CL_RECORD_PID_CONTROL_SIGNAL, CL_RECORD_PHASE_SHIFT and CL_RECORD_COIL_A_CURRENT
        const int filter = (1 << 4) | (1 << 10) | (1 << 11);
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"sixteen.csv\" S1 A0 R100 D{filter} V0");
        byte[] sample = new byte[10];
        BinaryPrimitives.WriteSingleLittleEndian(sample.AsSpan(0), 0.5f);
        BinaryPrimitives.WriteHalfLittleEndian(sample.AsSpan(4), (Half)(-3.5f));
        BinaryPrimitives.WriteUInt16LittleEndian(sample.AsSpan(6), 40000);
        BinaryPrimitives.WriteInt16LittleEndian(sample.AsSpan(8), -1234);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: filter, numSamples: 1, data: sample, lastPacket: true);
        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1, "boards[].closedLoop.runs");

        string[] lines = File.ReadAllLines(ClosedLoopFile(bench, "sixteen.csv"));
        Assert.That(lines, Is.EqualTo(new[] { "Sample,Timestamp,PID Control Signal,Phase Shift,Coil A Current", "0,0.50,-3.5,40000,-1234" }));
    }

    /// <summary>A collection of nothing but time stamps has a heading of the sample number and the time stamp alone</summary>
    /// <remarks>RRF ClosedLoop.cpp OpenDataCollectionFile starts the heading with "Sample,Timestamp" and puts a comma before each variable</remarks>
    [Test]
    public async Task M569Point5HeadingWithNoVariablesHasNoTrailingComma()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"stamps.csv\" S1 A0 R100 D0 V0");
        byte[] timestamp = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(timestamp, 0.25f);
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: 0, numSamples: 1, data: timestamp, lastPacket: true);
        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1, "boards[].closedLoop.runs");

        Assert.That(File.ReadAllLines(ClosedLoopFile(bench, "stamps.csv")), Is.EqualTo(new[] { "Sample,Timestamp", "0,0.25" }));
    }

    /// <summary>An F that names a volume or starts at the root is a path of its own rather than a name in sys/closed-loop</summary>
    /// <remarks>RRF ClosedLoop::StartDataCollection joins F to 0:/sys/closed-loop/ with MassStorage::CombineName, which keeps such a path whole</remarks>
    [TestCase("0:/gcodes/absolute.csv", "gcodes/absolute.csv")]
    [TestCase("/gcodes/rooted.csv", "gcodes/rooted.csv")]
    public async Task M569Point5HonoursAnAbsoluteFileName(string name, string physical)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} F\"{name}\" S1 A0 R100 D0 V0"), Reply.IsEmpty);
        byte[] timestamp = new byte[4];
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: 0, numSamples: 1, data: timestamp, lastPacket: true);
        await bench.Host.WaitForModelAsync(model => model.Boards[board].ClosedLoop?.Runs, 1, "boards[].closedLoop.runs");

        Assert.That(File.Exists(Path.Combine(bench.Host.Sd.Root, physical)), Is.True, $"{name} is where the samples are written");
    }

    /// <summary>
    /// Without F the file is named after the board and the machine's clock, which is local time
    /// </summary>
    /// <remarks>
    /// RRF ClosedLoop::StartDataCollection names it <c>0:/sys/closed-loop/&lt;board&gt;_&lt;yyyy-mm-dd_hh.mm.ss&gt;.csv</c> from
    /// Platform::GetDateTime, the clock <c>state.time</c> reports, which DSF reports in local time
    /// </remarks>
    [Test]
    public async Task M569Point5NamesTheFileAfterTheBoardAndTheLocalTime()
    {
        using LocalTimeZone zone = new("Etc/GMT-5");
        Assume.That(TimeZoneInfo.Local.BaseUtcOffset, Is.Not.EqualTo(TimeSpan.Zero), "local time has to differ from UTC to tell them apart");
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;

        DateTime before = DateTime.Now;
        await bench.Host.ExecuteCodeAsync($"M569.5 P{Expansion.Driver(board, 0)} S4 A0 R100 D{Filter} V0");
        DateTime after = DateTime.Now;

        string[] names = [.. Directory.GetFiles(Path.Combine(bench.Host.Sd.Root, "sys", "closed-loop")).Select(Path.GetFileName)!];
        Assert.That(names, Has.Length.EqualTo(1));
        Assert.That(names[0], Does.Match($"^{board}_\\d{{4}}-\\d{{2}}-\\d{{2}}_\\d{{2}}\\.\\d{{2}}\\.\\d{{2}}\\.csv$"), "the board, then the date and time");
        DateTime named = DateTime.ParseExact(names[0][$"{board}_".Length..^".csv".Length], "yyyy-MM-dd_HH.mm.ss", CultureInfo.InvariantCulture);
        Assert.That(named, Is.InRange(before.AddSeconds(-1), after), "the time is the machine's local time");
    }

    /// <summary>
    /// A collection whose board has gone quiet for less than five seconds is still running, so another is refused
    /// </summary>
    /// <remarks>RRF ClosedLoop.cpp DataReceiveTimeout is 5000 ms, counted from the file opening or the last packet</remarks>
    [Test]
    public async Task M569Point5KeepsACollectionQuietForLessThanFiveSeconds()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        string driver = DriversRig.ClosedLoopDriver(0);

        await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"quiet.csv\" S4 A0 R100 D{Filter} V0");
        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"second.csv\" S4 A0 R100 D{Filter} V0"),
                        Reply.IsError("Closed loop data is already being collected"));
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver}"), Reply.IsSuccess("Collecting sample: 0/4"),
                        "and the first collection carries on");
        });
    }

    /// <summary>
    /// A collection whose board has sent nothing for five seconds is closed by the next M569.5, which says so as an error,
    /// and what had arrived is kept
    /// </summary>
    /// <remarks>RRF ClosedLoop::StartDataCollection: <c>millis() - whenDataLastReceived &gt;= DataReceiveTimeout</c></remarks>
    [Test]
    [Category("LongRunning")]
    public async Task M569Point5ClosesACollectionStalledForFiveSeconds()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        const byte board = DriversRig.ClosedLoopBoard;
        string driver = Expansion.Driver(board, 0);

        await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"stalled.csv\" S4 A0 R100 D{Filter} V0");
        bench.CanMaster.InjectClosedLoopData(board, firstSample: 0, filter: Filter,
                                             samples: [(0.0f, 100, 1.5f, 0.25f)], lastPacket: false);
        await bench.CanMaster.WaitUntilAsync(() => File.ReadAllLines(ClosedLoopFile(bench, "stalled.csv")).Length == 2, what: "the first sample written");
        await Task.Delay(TimeSpan.FromSeconds(5.5));

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver} F\"second.csv\" S4 A0 R100 D{Filter} V0"),
                    Reply.IsError("Closed loop data collection timed out, closing file"));
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Has.Count.EqualTo(1), "the second collection is not started");
            Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 P{driver}"), Reply.IsWarning("Closed loop data is not being collected"));
            Assert.That(File.ReadAllLines(ClosedLoopFile(bench, "stalled.csv")),
                        Is.EqualTo(new[] { "Sample,Timestamp,Raw Encoder Reading,Measured Motor Steps,Current Error", "0,0.00,100,1.50,0.25" }),
                        "the samples that arrived are kept");
        });
    }

    /// <summary>
    /// M569.5 without P is refused before anything reaches the bus
    /// </summary>
    /// <remarks>RRF GCodes3.cpp ConfigureDriver <c>gb.MustSee('P')</c></remarks>
    [Test]
    public async Task M569Point5WithoutPIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M569.5 S200 D{Filter}"), Reply.IsError(CodeErrors.MissingParameter('P')));
        Assert.That(bench.CanMaster.CanMessages<CanMessageStartClosedLoopDataCollection>(), Is.Empty);
    }

    /// <summary>Where a collection given a plain name in F is written</summary>
    private static string ClosedLoopFile(Bench bench, string name) => Path.Combine(bench.Host.Sd.Root, "sys", "closed-loop", name);

    /// <summary>The process's local time zone, set for as long as this is in scope</summary>
    private sealed class LocalTimeZone : IDisposable
    {
        private readonly string? _previous = Environment.GetEnvironmentVariable("TZ");

        public LocalTimeZone(string zone)
        {
            Environment.SetEnvironmentVariable("TZ", zone);
            TimeZoneInfo.ClearCachedData();
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("TZ", _previous);
            TimeZoneInfo.ClearCachedData();
        }
    }
}

/// <summary>
/// Sending closed loop samples as a board sends them, which nothing else in the suite needs
/// </summary>
internal static class ClosedLoopDataInjection
{
    /// <summary>
    /// Stream one packet of closed loop samples from a board, each a time stamp, the raw encoder reading, the
    /// measured motor steps and the current error
    /// </summary>
    /// <param name="canMaster">The fake controller</param>
    /// <param name="board">CAN address of the board collecting</param>
    /// <param name="firstSample">Sample number the packet starts at</param>
    /// <param name="filter">Bitmap of the variables it carries, which decides how they are packed</param>
    /// <param name="samples">The samples: a time stamp, an encoder count, the motor steps and the error</param>
    /// <param name="lastPacket">Whether the collection ends with this packet</param>
    /// <remarks>
    /// Packed the way the board packs them - a time stamp, then each selected variable in filter bit
    /// order - because what the collector has to get right is reading them back out
    /// </remarks>
    public static void InjectClosedLoopData(this ScriptedCanMaster canMaster, byte board, int firstSample, int filter,
                                            (float Timestamp, int Encoder, float Steps, float Error)[] samples,
                                            bool lastPacket)
    {
        byte[] data = new byte[samples.Length * 16];
        int offset = 0;
        foreach ((float timestamp, int encoder, float steps, float error) in samples)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset), timestamp);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 4), encoder);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset + 8), steps);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(offset + 12), error);
            offset += 16;
        }
        canMaster.InjectClosedLoopData(board, firstSample, filter, samples.Length, data, lastPacket);
    }

    /// <summary>
    /// Stream one packet of closed loop samples from a board, already packed
    /// </summary>
    /// <param name="canMaster">The fake controller</param>
    /// <param name="board">CAN address of the board collecting</param>
    /// <param name="firstSample">Sample number the packet starts at</param>
    /// <param name="filter">Bitmap of the variables it carries</param>
    /// <param name="numSamples">How many samples the packet says it carries, which need not be what <paramref name="data"/> holds</param>
    /// <param name="data">The samples as they follow the header on the wire</param>
    /// <param name="lastPacket">Whether the collection ends with this packet</param>
    /// <param name="overflowed">Whether the board's sample buffer overflowed</param>
    /// <param name="badSample">Whether the board took a bad sample</param>
    public static void InjectClosedLoopData(this ScriptedCanMaster canMaster, byte board, int firstSample, int filter, int numSamples,
                                            byte[] data, bool lastPacket, bool overflowed = false, bool badSample = false)
    {
        CanMessageClosedLoopData message = default;
        message.FirstSampleNumber = (uint)firstSample;
        message.Filter = (ushort)filter;
        message.NumSamples = (byte)numSamples;
        message.LastPacket = lastPacket;
        message.Overflowed = overflowed;
        message.BadSample = badSample;

        // The header is the leading eight bytes of a struct that spans the whole frame, so it is
        // written into a full-sized scratch and only its header copied out
        byte[] header = new byte[64];
        System.Runtime.InteropServices.MemoryMarshal.Write(header, in message);
        byte[] payload = new byte[8 + data.Length];
        header.AsSpan(0, 8).CopyTo(payload);
        data.CopyTo(payload, 8);

        canMaster.InjectCanResponse(DuetControlServer.Link.LinkInterface.UnsolicitedTxToken,
                                    (ushort)CanMessageType.ClosedLoopData, board, payload);
    }
}
