using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Compensation;

/// <summary>M593, input shaping</summary>
[TestFixture]
[GCode("M593")]
public class M593Tests : BenchFixture
{
    /// <summary>
    /// M593 P"zvd" publishes the shaper type, frequency and damping, and the three ZVD impulses
    /// with their delays; M593 P"none" disables shaping down to a single unit impulse
    /// </summary>
    /// <remarks>
    /// AxisShaper::Configure in Movement/AxisShaper.cpp: for zvd, k = exp(-zeta*pi/sqrt(1-zeta^2)),
    /// j = (1+k)^2, amplitudes 1/j and 2k/j with the last impulse filling to a sum of 1, delays at
    /// half and one damped period. OM fields (type, frequency, damping, amplitudes, delays in
    /// seconds) from the AxisShaper object model tables in the same file
    /// </remarks>
    [Test]
    public async Task M593ConfiguresInputShaping()
    {
        await using Bench bench = await Bench.StartAsync();

        await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F50 S0.2");

        const double zeta = 0.2;
        const double frequency = 50.0;
        double sqrtOneMinusZetaSquared = Math.Sqrt(1.0 - zeta * zeta);
        double dampedFrequency = frequency * sqrtOneMinusZetaSquared;
        double k = Math.Exp(-zeta * Math.PI / sqrtOneMinusZetaSquared);
        double j = (1.0 + k) * (1.0 + k);

        InputShapingType type = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type);
        double reportedFrequency = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Frequency);
        double damping = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Damping);
        double amplitudeCount = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.Count);
        double delayCount = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays.Count);
        Assert.Multiple(() =>
        {
            Assert.That(type, Is.EqualTo(InputShapingType.ZVD), "M593 P sets move.shaping.type (RRF AxisShaper::Configure)");
            Assert.That(reportedFrequency, Is.EqualTo(50).Within(1e-2), "M593 F sets move.shaping.frequency (Hz)");
            Assert.That(damping, Is.EqualTo(0.2).Within(1e-3), "M593 S sets move.shaping.damping (zeta)");
            Assert.That(amplitudeCount, Is.EqualTo(3), "a ZVD shaper has three impulses in move.shaping.amplitudes (RRF numImpulses)");
            Assert.That(delayCount, Is.EqualTo(3), "a ZVD shaper has three entries in move.shaping.delays (RRF numImpulses)");
        });

        // The counts guard the indexed reads: an element read on a shorter array cannot evaluate
        double amplitude0 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes[0]);
        double amplitude1 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes[1]);
        double amplitude2 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes[2]);
        double delay0 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays[0]);
        double delay1 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays[1]);
        double delay2 = await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays[2]);
        Assert.Multiple(() =>
        {
            Assert.That(amplitude0, Is.EqualTo(1.0 / j).Within(2e-3), "move.shaping.amplitudes[0] = 1/(1+k)^2 for zvd");
            Assert.That(amplitude1, Is.EqualTo(2.0 * k / j).Within(2e-3), "move.shaping.amplitudes[1] = 2k/(1+k)^2 for zvd");
            Assert.That(amplitude2, Is.EqualTo(1.0 - (1.0 / j) - (2.0 * k / j)).Within(2e-3), "move.shaping.amplitudes[2] fills the sum to 1");
            Assert.That(delay0, Is.EqualTo(0), "move.shaping.delays[0] is always 0");
            Assert.That(delay1, Is.EqualTo(0.5 / dampedFrequency).Within(2e-4), "move.shaping.delays[1] is half the damped period, in seconds");
            Assert.That(delay2, Is.EqualTo(1.0 / dampedFrequency).Within(2e-4), "move.shaping.delays[2] is one damped period, in seconds");
        });
    }

    /// <summary>
    /// M593 P"none" disables input shaping: the type reports none, the impulse train collapses to
    /// a single unit impulse, and a bare M593 says shaping is disabled
    /// </summary>
    /// <remarks>
    /// AxisShaper::Configure in Movement/AxisShaper.cpp: type none sets numImpulses = 1, and the
    /// report branch answers "Input shaping is disabled"
    /// </remarks>
    [Test]
    public async Task M593NoneDisablesInputShaping()
    {
        await using Bench bench = await Bench.StartAsync();

        await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F50 S0.2");
        await bench.Host.ExecuteCodeAsync("M593 P\"none\"");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.None),
                    "M593 P\"none\" sets move.shaping.type back to none (RRF AxisShaper::Configure)");
        Assert.That(await bench.Host.ExecuteCodeAsync("M593"), Reply.IsSuccess("Input shaping is disabled"),
                    "bare M593 with shaping off reports so (AxisShaper::Configure)");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.Count), Is.EqualTo(1),
                    "a disabled shaper is a single unit impulse (RRF numImpulses = 1)");
    }

    /// <summary>A board that announces itself with no drivers, which is not told the shaping</summary>
    private const byte BoardWithoutDrivers = 5;

    /// <summary>Announce the rig's two driver boards and one without drivers, as boards do once they are on the bus</summary>
    private static async Task AnnounceBoardsAsync(Bench bench)
    {
        foreach ((byte board, byte drivers) in new (byte, byte)[] { (DriversRig.MainDriverBoard, DriversRig.BoardDrivers[DriversRig.MainDriverBoard]),
                                                                  (DriversRig.ClosedLoopBoard, DriversRig.BoardDrivers[DriversRig.ClosedLoopBoard]),
                                                                  (BoardWithoutDrivers, 0) })
        {
            bench.CanMaster.InjectAnnounce(board, "EXP3HC", "3.7.0", "2026-09-08", numDrivers: drivers);
            await bench.Host.WaitForModelAsync(model => model.FindBoard(board)?.MaxMotors, drivers, $"driver count of board {board}");
        }
        bench.CanMaster.ClearCapture();
    }

    /// <summary>
    /// The impulses go to every board that has drivers, in address order, and the shaping is recorded
    /// as RepRapFirmware reports it
    /// </summary>
    /// <remarks>
    /// <c>testcases/compensation/m593-input-shaping-zvd.yaml</c> and <c>m593-input-shaping-report.yaml</c>:
    /// setInputShapingV1 carries 0.2908, 0.4969 and 0.2123 at 0, 9271 and 18542 step clocks, and a bare
    /// M593 then reports them. RRF AxisShaper::UpdateRemoteInputShaping asks each board whose
    /// <c>numDrivers</c> is not zero
    /// </remarks>
    [Test]
    public async Task M593SendsTheImpulsesToEveryBoardWithDrivers()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);

        Assert.That(await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F40.5 S0.05"), Reply.IsEmpty);

        var sent = bench.CanMaster.CanMessages<CanMessageSetInputShapingV1>();
        Assert.That(sent.Select(message => message.Board), Is.EqualTo(new[] { DriversRig.MainDriverBoard, DriversRig.ClosedLoopBoard }),
                    "each board with drivers, and not the one without");
        Assert.Multiple(() =>
        {
            foreach ((_, CanMessageSetInputShapingV1 message) in sent)
            {
                Assert.That(message.NumImpulses, Is.EqualTo(3));
                Assert.That(Enumerable.Range(0, 3).Select(i => message.Impulses[i].Coefficient), Is.EqualTo(new[] { 0.2908f, 0.4969f, 0.2123f }).Within(1e-4));
                Assert.That(Enumerable.Range(0, 3).Select(i => message.Impulses[i].ImpulseDelay), Is.EqualTo(new uint[] { 0, 9271, 18542 }));
            }
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M593"),
                    Reply.IsSuccess("Input shaping 'zvd' at 40.5Hz damping factor 0.05, impulses 0.291 0.497 0.212 with delays (ms) 0.00 12.36 24.72"));
    }

    /// <summary>
    /// A custom shaper takes all but the last amplitude from H and the delays from T, the last
    /// amplitude making the sum 1, and turning shaping off sends a single unit impulse
    /// </summary>
    /// <remarks>
    /// <c>testcases/compensation/m593-custom-input-shaper.yaml</c>, whose report is "impulses 0.400 0.700 -0.100
    /// with delays (ms) 0.00 10.00 20.00" and whose message carries 7500 and 15000 step clocks; L is not a
    /// parameter of M593 and is ignored. <c>m593-input-shaping-disable.yaml</c> sends one impulse of 1 at 0
    /// </remarks>
    [Test]
    public async Task M593ConfiguresACustomShaperAndTurnsShapingOff()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);

        Assert.That(await bench.Host.ExecuteCodeAsync("M593 P\"custom\" H0.4:0.7 T0.01:0.02 L0.1"), Reply.IsEmpty);
        CanMessageSetInputShapingV1 custom = bench.CanMaster.LastCanMessage<CanMessageSetInputShapingV1>().Message;
        Assert.Multiple(async () =>
        {
            Assert.That(Enumerable.Range(0, custom.NumImpulses).Select(i => custom.Impulses[i].Coefficient), Is.EqualTo(new[] { 0.4f, 0.7f, -0.1f }).Within(1e-6));
            Assert.That(Enumerable.Range(0, custom.NumImpulses).Select(i => custom.Impulses[i].ImpulseDelay), Is.EqualTo(new uint[] { 0, 7500, 15000 }));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.Custom));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays.ToArray()), Is.EqualTo(new[] { 0.0f, 0.01f, 0.02f }).Within(1e-6));
            Assert.That(await bench.Host.ExecuteCodeAsync("M593"),
                        Reply.IsSuccess("Input shaping 'custom' at 40.0Hz damping factor 0.05, impulses 0.400 0.700 -0.100 with delays (ms) 0.00 10.00 20.00"));
        });

        bench.CanMaster.ClearCapture();
        Assert.That(await bench.Host.ExecuteCodeAsync("M593 P\"none\""), Reply.IsEmpty);
        CanMessageSetInputShapingV1 none = bench.CanMaster.LastCanMessage<CanMessageSetInputShapingV1>().Message;
        Assert.Multiple(async () =>
        {
            Assert.That((none.NumImpulses, none.Impulses[0].Coefficient, none.Impulses[0].ImpulseDelay), Is.EqualTo(((ushort)1, 1.0f, 0u)));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.ToArray()), Is.EqualTo(new[] { 1.0f }));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays.ToArray()), Is.EqualTo(new[] { 0.0f }));
        });
    }

    /// <summary>The EI shapers, the damping they take at most and the impulses they send at 40.5Hz from a damping of 0.5</summary>
    private static readonly object[] EiShapersAboveTheirDamping =
    [
        new object[] { "ei2", 0.3f, new[] { 0.56140f, 0.28897f, 0.10581f, 0.04382f }, new uint[] { 0, 14225, 24180, 31988 } },
        new object[] { "ei3", 0.2f, new[] { 0.38613f, 0.29499f, 0.17723f, 0.09322f, 0.04844f }, new uint[] { 0, 14220, 24606, 33678, 43001 } },
    ];

    /// <summary>
    /// Switching to an EI shaper without S brings a damping above what the shaper takes down to its
    /// limit, which is what is sent and recorded
    /// </summary>
    /// <remarks>
    /// RRF AxisShaper::Configure limits S only when it is given, and clamps newZeta to MaxZetaEI2 or
    /// MaxZetaEI3 inside those cases, after the damped period has been worked out from the damping as it
    /// was, then stores the clamped value
    /// </remarks>
    [TestCaseSource(nameof(EiShapersAboveTheirDamping))]
    public async Task M593LimitsTheDampingOfAnEiShaperGivenNoS(string type, float limit, float[] amplitudes, uint[] delays)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);
        Assert.That(await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F40.5 S0.5"), Reply.IsEmpty);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M593 P\"{type}\""), Reply.IsEmpty);
        CanMessageSetInputShapingV1 sent = bench.CanMaster.LastCanMessage<CanMessageSetInputShapingV1>().Message;
        Assert.Multiple(async () =>
        {
            Assert.That(Enumerable.Range(0, sent.NumImpulses).Select(i => sent.Impulses[i].Coefficient), Is.EqualTo(amplitudes).Within(1e-4));
            Assert.That(Enumerable.Range(0, sent.NumImpulses).Select(i => sent.Impulses[i].ImpulseDelay), Is.EqualTo(delays));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Damping), Is.EqualTo(limit));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.ToArray()), Is.EqualTo(amplitudes).Within(1e-4));
        });
    }

    /// <summary>The shaping a machine starts with: none, a single unit impulse, 40Hz and a damping of 0.05</summary>
    /// <remarks>RRF AxisShaper constructor, DefaultFrequency and DefaultDamping</remarks>
    [Test]
    public async Task ShapingStartsDisabled()
    {
        await using Bench bench = await Bench.StartAsync();

        InputShaping shaping = await bench.Host.ReadModelAsync(model => model.Move.Shaping);
        Assert.Multiple(() =>
        {
            Assert.That(shaping.Type, Is.EqualTo(InputShapingType.None));
            Assert.That(shaping.Amplitudes, Is.EqualTo(new[] { 1.0f }));
            Assert.That(shaping.Delays, Is.EqualTo(new[] { 0.0f }));
            Assert.That(shaping.Frequency, Is.EqualTo(40.0f));
            Assert.That(shaping.Damping, Is.EqualTo(0.05f));
        });
    }

    /// <summary>Malformed M593s and what each is refused with</summary>
    private static readonly object[] MalformedCodes =
    [
        new object[] { "M593 P\"zvq\" F40", "Unknown input shaper type 'zvq'" },
        new object[] { "M593 P\"zvd\" F3", CodeErrors.ParameterTooLow('F') },
        new object[] { "M593 P\"zvd\" F401", CodeErrors.ParameterTooHigh('F') },
        new object[] { "M593 P\"zvd\" S0.95", CodeErrors.ParameterTooHigh('S') },
        new object[] { "M593 P\"ei2\" S0.35", CodeErrors.ParameterTooHigh('S') },
        new object[] { "M593 P\"ei3\" S0.25", CodeErrors.ParameterTooHigh('S') },
        new object[] { "M593 P\"custom\"", CodeErrors.MissingParameter('H') },
        new object[] { "M593 P\"custom\" H0.4:0.7 T0.01", "Number of delays must be same as number of amplitudes" },
        new object[] { "M593 P\"custom\" H0.4:0.7 T0.02:0.01", "Delays must be positive and in strictly increasing order" },
        new object[] { "M593 P\"custom\" H0.1:0.1:0.1:0.1:0.1", CodeErrors.ArrayTooLong('H') },
        new object[] { "M593 P\"custom\" H0.1:0.1 T0.01:0.02:0.03:0.04:0.05", CodeErrors.ArrayTooLong('T') },
    ];

    /// <summary>The refusals of M593, before anything is changed or sent</summary>
    /// <remarks>
    /// RRF AxisShaper::Configure: F is limited to 4..400Hz and S to 0.9, 0.3 for EI2 and 0.2 for EI3; a custom
    /// shaper needs H, at most four amplitudes and delays (MaxImpulses - 1), and as many delays as amplitudes (<c>testcases/motion/error-missing-parameters-motion-mcodes.yaml</c>)
    /// </remarks>
    [TestCaseSource(nameof(MalformedCodes))]
    public async Task M593RefusesAMalformedCode(string code, string refusal)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError(refusal));
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.None));
            Assert.That(bench.CanMaster.CanMessages<CanMessageSetInputShapingV1>(), Is.Empty);
        });
    }

    /// <summary>The other shapers and the impulses they send at 40.5Hz with a damping of 0.05</summary>
    /// <remarks>
    /// RRF AxisShaper::Configure, with a damped period of 18542 step clocks: mzv's amplitudes are Klipper's, spaced
    /// three eighths of the period apart; zvdd's and zvddd's are the binomial coefficients in k = exp(-zeta pi / sqrt(1 - zeta²))
    /// over (1 + k)³ and (1 + k)⁴, half a period apart. The last amplitude makes the sum 1
    /// </remarks>
    private static readonly object[] OtherShapers =
    [
        new object[] { "mzv", InputShapingType.MZV, new[] { 0.32822f, 0.41253f, 0.25925f }, new uint[] { 0, 6953, 13906 } },
        new object[] { "zvdd", InputShapingType.ZVDD, new[] { 0.15680f, 0.40194f, 0.34344f, 0.09782f }, new uint[] { 0, 9271, 18542, 27813 } },
        new object[] { "zvddd", InputShapingType.ZVDDD, new[] { 0.08455f, 0.28899f, 0.37040f, 0.21099f, 0.04507f }, new uint[] { 0, 9271, 18542, 27813, 37084 } },
    ];

    /// <summary>Each shaper sends the boards and records the impulses RepRapFirmware works out for it</summary>
    /// <remarks>RRF AxisShaper::Configure and UpdateRemoteInputShaping</remarks>
    [TestCaseSource(nameof(OtherShapers))]
    public async Task M593SendsTheImpulsesOfTheShaper(string name, InputShapingType type, float[] amplitudes, uint[] delays)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M593 P\"{name}\" F40.5 S0.05"), Reply.IsEmpty);
        var sent = bench.CanMaster.CanMessages<CanMessageSetInputShapingV1>();
        Assert.Multiple(async () =>
        {
            Assert.That(sent.Select(message => message.Board), Is.EqualTo(new[] { DriversRig.MainDriverBoard, DriversRig.ClosedLoopBoard }));
            foreach ((_, CanMessageSetInputShapingV1 message) in sent)
            {
                Assert.That(message.NumImpulses, Is.EqualTo(amplitudes.Length));
                Assert.That(Enumerable.Range(0, message.NumImpulses).Select(i => message.Impulses[i].Coefficient), Is.EqualTo(amplitudes).Within(1e-4));
                Assert.That(Enumerable.Range(0, message.NumImpulses).Select(i => message.Impulses[i].ImpulseDelay), Is.EqualTo(delays));
            }
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(type));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.ToArray()), Is.EqualTo(amplitudes).Within(1e-4));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Delays.ToArray()),
                        Is.EqualTo(delays.Select(delay => delay / (float)SpiWire.StepClockRate)).Within(1e-6), "the delays in seconds");
        });
    }

    /// <summary>
    /// A board refusing the impulses makes M593 an error, the boards after it are still told, and the shaping
    /// stays as configured
    /// </summary>
    /// <remarks>
    /// Duet3Expansion AxisShaper::EutSetInputShaping answers an error with no text for a message it cannot take. RRF
    /// AxisShaper::Configure has stored the shaping by then, and UpdateRemoteInputShaping asks every board and
    /// returns the worst result
    /// </remarks>
    [Test]
    public async Task M593ReportsABoardThatRefusesTheImpulses()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);
        bench.CanMaster.OnCanMessage((ushort)CanMessageSetInputShapingV1.MessageType,
                                     (fake, header, _) => fake.InjectStandardReply(header,
                                         header.DstAddress == DriversRig.MainDriverBoard ? CodeResult.Error : CodeResult.Ok, string.Empty));

        string reply = await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F40.5 S0.05");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.CanMessages<CanMessageSetInputShapingV1>().Select(message => message.Board),
                        Is.EqualTo(new[] { DriversRig.MainDriverBoard, DriversRig.ClosedLoopBoard }), "the board after the one that refused is still told");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.ZVD));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Amplitudes.Count), Is.EqualTo(3));
        });
    }

    /// <summary>F or S without P works out the impulses again for the type already configured</summary>
    /// <remarks>RRF AxisShaper::Configure starts newType from the current type and replaces it only when P is seen</remarks>
    [TestCase("F50", 50.0f, 0.05f)]
    [TestCase("S0.1", 40.5f, 0.1f)]
    public async Task M593WithoutPKeepsTheType(string parameter, float frequency, float damping)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        await AnnounceBoardsAsync(bench);
        Assert.That(await bench.Host.ExecuteCodeAsync("M593 P\"zvd\" F40.5 S0.05"), Reply.IsEmpty);
        bench.CanMaster.ClearCapture();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M593 {parameter}"), Reply.IsEmpty);
        uint dampedPeriod = (uint)Math.Round(SpiWire.StepClockRate / (frequency * Math.Sqrt(1.0 - damping * damping)));
        CanMessageSetInputShapingV1 sent = bench.CanMaster.LastCanMessage<CanMessageSetInputShapingV1>().Message;
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.ZVD));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Frequency), Is.EqualTo(frequency));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Damping), Is.EqualTo(damping));
            Assert.That(Enumerable.Range(0, sent.NumImpulses).Select(i => sent.Impulses[i].ImpulseDelay), Is.EqualTo(new uint[] { 0, dampedPeriod / 2, dampedPeriod }),
                        "three zvd impulses at the new damped period");
        });
    }

    /// <summary>Configuring the shaping waits for the moves already queued, which were shaped with the old impulses; a report does not wait</summary>
    /// <remarks>RRF AxisShaper::Configure takes LockAllMovementSystemsAndWaitForStandstill when any of F, S, P, H or T is seen</remarks>
    [TestCase("M593", true)]
    [TestCase("M593 L0.1", true)]
    [TestCase("M593 F50", false)]
    [TestCase("M593 S0.1", false)]
    [TestCase("M593 P\"zvd\"", false)]
    [TestCase("M593 H0.4", false)]
    [TestCase("M593 T0.01", false)]
    public async Task M593WaitsForStandstillOnlyToConfigure(string code, bool answers)
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye).SteppedBy(timeline).StartAsync();
        (bool answered, string reply) = await bench.RunWhileAMoveIsQueuedAsync(timeline, code);
        Assert.Multiple(() =>
        {
            Assert.That(answered, Is.EqualTo(answers), answers ? $"{code} answers while the X move is held" : $"{code} waits for the X move, the timeline being frozen");
            Assert.That(reply, Reply.IsNotError);
        });
    }

    /// <summary>
    /// A move that is not shaped, following one that is, starts only once the shaped move's last impulse has run out
    /// </summary>
    /// <remarks>
    /// RRF DDA::Prepare adds AxisShaper::GetShapingTime, the delay of the last impulse, to the end of the move before
    /// when the next one does not use input shaping. A retraction has no XY movement, so it is not shaped. zvd at
    /// 40.5Hz with a damping of 0.05 has its last impulse at 18542 step clocks (m593-input-shaping-zvd.yaml)
    /// </remarks>
    [TestCase("none", 0u)]
    [TestCase("zvd", 18542u)]
    public async Task AnUnshapedMoveWaitsForTheShapedMoveBeforeIt(string shaper, uint shapingClocks)
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool, $"M593 P\"{shaper}\" F40.5 S0.05")
                                             .WithSd(sd => sd.WriteMacro("shaped.g", "G91\nG1 X10 F3000\nG1 E-1 F1200\nG90"))
                                             .StartAsync();

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("M98 P\"0:/macros/shaped.g\"");
        Assert.That(moves, Has.Count.EqualTo(2), "one move per G1");
        Assert.Multiple(() =>
        {
            Assert.That(moves[0].Has(ScheduleMoveFlags.UseInputShaping), Is.True, "the X move is shaped");
            Assert.That(moves[1].Has(ScheduleMoveFlags.UseInputShaping), Is.False, "and the retraction is not");
            Assert.That(moves[1].StartTime, Is.EqualTo(moves[0].StartTime + moves[0].TotalClocks + shapingClocks),
                        "the retraction starts once the X move and its shaping are done");
        });
    }

    /// <summary>
    /// A shaper whose impulses are far apart has moves prepared further ahead, so that the boards have every impulse
    /// of a move before the first one starts
    /// </summary>
    /// <remarks>
    /// RRF AxisShaper::Configure sets prepareAdvanceTime to the longest gap between impulses plus
    /// AbsoluteMinimumPreparedTime, at least UsualMinimumPreparedTime, and DDA::Prepare starts a move from a standstill
    /// that far ahead. A custom shaper with one gap of 100 ms makes that 125 ms. The move is seen a few timeline steps
    /// after it was prepared, so the lead measured is a little short of the lead it was given
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AShaperWithImpulsesFarApartPreparesMovesFurtherAhead()
    {
        const float gapSeconds = 0.1f, absoluteMinimumPreparedSeconds = 0.025f, measuringSlackSeconds = 0.01f;
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xye, $"M593 P\"custom\" H0.5 T{gapSeconds}").SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G91"));

        await bench.Host.ExecuteCodeAsync("G1 X10 F600");
        await timeline.RunUntilAsync(() => Task.FromResult(bench.CanMaster.ScheduledMoves().Count > 0), "the X move being scheduled");
        int lead = (int)(bench.CanMaster.ScheduledMoves()[0].StartTime - bench.CanMaster.Clock.MasterClock);

        Assert.That(lead, Is.GreaterThan((int)((gapSeconds + absoluteMinimumPreparedSeconds - measuringSlackSeconds) * SpiWire.StepClockRate)),
                    "the move starts the longest impulse gap plus 25 ms after it was prepared");
    }

    /// <summary>M593 in a file being simulated still configures the shaping</summary>
    /// <remarks>RRF GCodes2.cpp HandleMcode skips most M-codes while simulating, but not M593</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M593RunsWhileSimulating()
    {
        await using Bench bench = await Bench.With()
                                             .WithSd(sd => sd.WriteGCode("sim.gcode", "M593 P\"zvd\" F40.5 S0.05\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M37 P\"0:/gcodes/sim.gcode\" F0");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle, timeoutMs: 60_000);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Shaping.Type), Is.EqualTo(InputShapingType.ZVD));
    }
}
