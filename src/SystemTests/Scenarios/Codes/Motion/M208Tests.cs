using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M208, the axis limits</summary>
/// <remarks>
/// RRF truth (Move2.cpp Move::ConfigureAxisLimits, 3.7-dev): for each axis in axis order whose letter the code has, two
/// values are the minimum and maximum, one value is the maximum, or the minimum with S1. A maximum not above the minimum
/// is refused with "&lt;letter&gt; axis maximum must be greater than minimum", leaving the axes before it set. Without an
/// axis letter M208 reports every axis's limits. The limits apply to moves through Kinematics::LimitPosition when M564 S1
/// is in force, and only to axes that are homed; homing against an endstop sets the axis to the limit at that end.
/// A tool that maps X and Y onto each other is left out: its behaviour is not defined in RRF
/// (RepRapFirmware issue 1387)
/// </remarks>
[TestFixture]
[GCode("M208")]
public class M208Tests : BenchFixture
{
    /// <summary>A lower case axis on <see cref="Machines.DriverBoard"/>, which M584 names with a quote</summary>
    private static readonly string LowerCaseU = Invariant($"M584 'u{Expansion.Driver(Machines.DriverBoard, Machines.UDriver)}\nM92 'u{Machines.XyStepsPerMm}");

    /// <summary>The limits of one axis</summary>
    private static Task<(float Min, float Max)> LimitsAsync(Bench bench, int axis)
        => bench.Host.ReadModelAsync(model => (model.Move.Axes[axis].Min, model.Move.Axes[axis].Max));

    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected, 1e-3);

    /// <summary>
    /// M208 sets the axis limits: two values are min and max, a single value is the max, and a
    /// single value with S1 is the min
    /// </summary>
    /// <remarks>RRF Move2.cpp Move::ConfigureAxisLimits; move.axes[].min/.max in mm</remarks>
    [Test]
    public async Task M208SetsAxisLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Axis axis0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);
        Axis axis1 = await bench.Host.ReadModelAsync(model => model.Move.Axes[1]);

        await bench.Host.ExecuteCodeAsync("M208 X-5:250");
        Assert.Multiple(() =>
        {
            Assert.That(axis0.Min, Is.EqualTo(-5.0).Within(1e-2),
                        "M208 X-5:250 sets move.axes[0].min (RRF Move2.cpp ConfigureAxisLimits, two values)");
            Assert.That(axis0.Max, Is.EqualTo(250.0).Within(1e-2),
                        "M208 X-5:250 sets move.axes[0].max (RRF Move2.cpp ConfigureAxisLimits, two values)");
        });

        await bench.Host.ExecuteCodeAsync("M208 Y-2 S1");
        await bench.Host.ExecuteCodeAsync("M208 Y240");
        Assert.Multiple(() =>
        {
            Assert.That(axis1.Min, Is.EqualTo(-2.0).Within(1e-2),
                        "M208 Y-2 S1 sets move.axes[1].min (RRF Move2.cpp ConfigureAxisLimits, setMin)");
            Assert.That(axis1.Max, Is.EqualTo(240.0).Within(1e-2),
                        "M208 Y240 sets move.axes[1].max (RRF Move2.cpp ConfigureAxisLimits, single value)");
        });
    }

    /// <summary>Without an axis letter, M208 reports the limits of every axis, to two decimals</summary>
    /// <remarks>
    /// RRF truth: "Axis limits (mm" then, for each axis, a separator (")" first, "," after) and " %c%.2f:%.2f". Seen on
    /// the emulation bench: after M208 X-1.234:5.678 the report is "Axis limits (mm) X-1.23:5.68, Y0.00:200.00, Z0.00:200.00"
    /// </remarks>
    [Test]
    public async Task WithoutAnAxisM208ReportsTheLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208"),
                    Reply.IsSuccess(Invariant($"Axis limits (mm) X0.00:{Machines.XyMax:F2}, Y0.00:{Machines.XyMax:F2}, Z0.00:{Machines.ZMax:F2}")));

        await bench.Host.ExecuteCodeAsync("M208 X-1.234:5.678");
        Assert.That(await bench.Host.ExecuteCodeAsync("M208"), Reply.IsSuccess("Axis limits (mm) X-1.23:5.68, Y"));
    }

    /// <summary>A limit just below zero is reported as -0.00</summary>
    /// <remarks>RRF truth: %.2f keeps the sign. Seen on the emulation bench: after M208 X-0.001:5 the report starts "X-0.00:5.00"</remarks>
    [Test]
    public async Task ALimitJustBelowZeroIsReportedWithItsSign()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        await bench.Host.ExecuteCodeAsync("M208 X-0.001:5");

        Assert.That(await bench.Host.ExecuteCodeAsync("M208"), Reply.IsSuccess("Axis limits (mm) X-0.00:5.00, Y"));
    }

    /// <summary>S1 with two values still sets both limits</summary>
    /// <remarks>RRF truth: two values set both whatever S is. Seen on the emulation bench: M208 X0:200 S1 set both</remarks>
    [Test]
    public async Task TwoValuesSetBothLimitsWhateverS()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 X-10:120 S1"), Reply.IsEmpty);

        Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((-10.0f, 120.0f)));
    }

    /// <summary>A letter that is not an axis is not read, so M208 reports</summary>
    /// <remarks>
    /// RRF truth: only the axis letters are looked for, so with none of them M208 reports. Seen on the emulation bench: M208
    /// E10 reports the limits, and so does M208 U5 when the only U axis is the lower case u
    /// </remarks>
    [TestCase("M208 E10")]
    [TestCase("M208 U5")]
    public async Task ALetterThatIsNotAnAxisIsNotRead(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, LowerCaseU);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsSuccess("Axis limits (mm) X0.00:"));
            Assert.That(await LimitsAsync(bench, 3), Is.EqualTo((0.0f, Machines.XyMax)), "u is as it was");
        });
    }

    /// <summary>A maximum that is not above the minimum is refused, and the limits stay as they were</summary>
    /// <remarks>
    /// RRF truth: two values must rise; a lone maximum must be above the minimum, and a lone minimum (S1) below the maximum.
    /// Seen on the emulation bench: M208 X300:10, X10:10, Y-300 and S1 Y500 are each "X/Y axis maximum must be greater than
    /// minimum" and change nothing
    /// </remarks>
    [TestCase("M208 X300:10")]
    [TestCase("M208 X10:10")]
    [TestCase("M208 X-300")]
    [TestCase("M208 S1 X500")]
    public async Task TheMaximumMustBeAboveTheMinimum(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError("X axis maximum must be greater than minimum"));
        Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((0.0f, Machines.XyMax)), "the limits are as they were");
    }

    /// <summary>The axes are taken in axis order, and the first one refused ends the code</summary>
    /// <remarks>
    /// RRF truth: the loop runs over the axes in their order and returns at the first refusal. Seen on the emulation bench:
    /// M208 X0:10 Y5:1 sets X and refuses Y; M208 Y0:20 X5:1 refuses X and leaves Y as it was, though Y comes first in the
    /// code
    /// </remarks>
    [Test]
    public async Task TheAxesAreTakenInAxisOrderUpToTheFirstRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        string first = await bench.Host.ExecuteCodeAsync("M208 X0:10 Y5:1");
        (float, float) xAfterFirst = await LimitsAsync(bench, 0);
        (float, float) yAfterFirst = await LimitsAsync(bench, 1);
        string second = await bench.Host.ExecuteCodeAsync("M208 Y0:20 X5:1");

        Assert.Multiple(async () =>
        {
            Assert.That(first, Reply.IsError("Y axis maximum must be greater than minimum"));
            Assert.That(xAfterFirst, Is.EqualTo((0.0f, 10.0f)), "X, before Y, was set");
            Assert.That(yAfterFirst, Is.EqualTo((0.0f, Machines.XyMax)), "Y was not");
            Assert.That(second, Reply.IsError("X axis maximum must be greater than minimum"));
            Assert.That(await LimitsAsync(bench, 1), Is.EqualTo((0.0f, Machines.XyMax)), "Y, after X in axis order, was not set");
        });
    }

    /// <summary>A lone value is the maximum unless S is 1</summary>
    /// <remarks>
    /// RRF truth: setMin is S == 1, read as an integer. Seen on the emulation bench: M208 S2 Y100 and M208 S-1 Y90 set the
    /// maximum
    /// </remarks>
    [TestCase(0)]
    [TestCase(2)]
    [TestCase(-1)]
    public async Task ALoneValueIsTheMaximumUnlessSIs1(int s)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync($"M208 S{s} Y90"), Reply.IsEmpty);

        Assert.That(await LimitsAsync(bench, 1), Is.EqualTo((0.0f, 90.0f)));
    }

    /// <summary>A value may be an expression</summary>
    /// <remarks>Seen on the emulation bench: M208 X{100+50} sets the X maximum to 150</remarks>
    [Test]
    public async Task AValueMayBeAnExpression()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 X{100+50}"), Reply.IsEmpty);

        Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((0.0f, 150.0f)));
    }

    /// <summary>More than two values are refused, and the limits stay as they were</summary>
    /// <remarks>
    /// RRF truth: GetFloatArray is given room for two. Seen on the emulation bench: M208 Z1:2:3 is "array too long for
    /// parameter 'Z'"
    /// </remarks>
    [Test]
    public async Task MoreThanTwoValuesAreRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 Z1:2:3"), Reply.IsError(CodeErrors.ArrayTooLong('Z')));
        Assert.That(await LimitsAsync(bench, 2), Is.EqualTo((0.0f, Machines.ZMax)));
    }

    /// <summary>A value that is not a number is refused</summary>
    /// <remarks>
    /// Seen on the emulation bench: M208 Xa and M208 X are each "expected number after 'X'", and M208 S X7 is "expected
    /// number after 'S'"
    /// </remarks>
    [TestCase("M208 Xa", 'X')]
    [TestCase("M208 X", 'X')]
    [TestCase("M208 S X7", 'S')]
    public async Task AValueMustBeANumber(string code, char letter)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError(CodeErrors.ExpectedNumber(letter)));
        Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((0.0f, Machines.XyMax)));
    }

    /// <summary>A quoted string is not a number either</summary>
    /// <remarks>Seen on the emulation bench: M208 X"a" is "expected number after 'X'"</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AQuotedStringIsNotANumber()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 X\"a\""), Reply.IsError(CodeErrors.ExpectedNumber('X')));
        Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((0.0f, Machines.XyMax)));
    }

    /// <summary>A lower case axis is named with a quote, and reported in lower case</summary>
    /// <remarks>
    /// Seen on the emulation bench: with M584 'u, M208 'u-1:7 sets move.axes[3] and the report ends "u-1.00:7.00"
    /// </remarks>
    [Test]
    public async Task ALowerCaseAxisIsNamedWithAQuote()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, LowerCaseU);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 'u-1:7"), Reply.IsEmpty);

        Assert.Multiple(async () =>
        {
            Assert.That(await LimitsAsync(bench, 3), Is.EqualTo((-1.0f, 7.0f)));
            Assert.That(await bench.Host.ExecuteCodeAsync("M208"), Reply.IsSuccess(", u-1.00:7.00"));
        });
    }

    /// <summary>A rotary axis has limits as any other</summary>
    /// <remarks>RRF truth: M208 does not tell rotary axes apart; the values are degrees</remarks>
    [Test]
    public async Task ARotaryAxisHasLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.RotaryA);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 A-180:180"), Reply.IsEmpty);

        Assert.Multiple(async () =>
        {
            Assert.That(await LimitsAsync(bench, 3), Is.EqualTo((-180.0f, 180.0f)));
            Assert.That(await bench.Host.ExecuteCodeAsync("M208"), Reply.IsSuccess(", A-180.00:180.00"));
        });
    }

    /// <summary>With M564 S1, a move past a limit M208 has just lowered is refused</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove limits the homed axes the move names, and an absolute move that would be clamped is "target
    /// position outside machine limits". Seen on the emulation bench: after M208 X0:50, G1 X100 is refused and X stays at 0.
    /// Only the refusal is checked, as the wording is G1's
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AMovePastALoweredLimitIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M208 X0:50");
        string reply = await MoveAsync(bench, "G1 X100 F6000");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.Zero, "X did not move");
        });
    }

    /// <summary>With M564 S1, a relative move past a limit M208 has just lowered stops at it</summary>
    /// <remarks>
    /// RRF truth: a relative move is clamped rather than refused while M564 R is 1, as it is by default. Seen on the
    /// emulation bench: after M208 X0:50, G91 G1 X100 ends at X50
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARelativeMovePastALoweredLimitStopsAtIt()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M208 X0:50");
        await bench.Host.ExecuteCodeAsync("G91");
        string reply = await MoveAsync(bench, "G1 X100 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S1, raising a limit lets a move go past the old one</summary>
    /// <remarks>Seen on the emulation bench: after M208 X0:300, G1 X250 reaches 250</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARaisedLimitLetsAMoveGoFurther()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M208 X0:300");
        string reply = await MoveAsync(bench, "G1 X250 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 250.0), Is.EqualTo(250.0).Within(1e-3));
        });
    }

    /// <summary>The limits do not hold an axis that is not homed</summary>
    /// <remarks>
    /// RRF truth: only the axes in axesVirtuallyHomed are limited. Seen on the emulation bench: with M564 S1 H0 and nothing
    /// homed, after M208 X0:50, G1 X100 reaches 100
    /// </remarks>
    [Test]
    public async Task AnAxisThatIsNotHomedIsNotHeldToTheLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0");

        await bench.Host.ExecuteCodeAsync("M208 X0:50");
        string reply = await MoveAsync(bench, "G1 X100 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 100.0), Is.EqualTo(100.0).Within(1e-3));
        });
    }

    /// <summary>M208 sets several axes in one code</summary>
    /// <remarks>Seen on the emulation bench: M208 X-1:1 Y-2:2 sets both, and the report is "X-1.00:1.00, Y-2.00:2.00, ..."</remarks>
    [Test]
    public async Task OneCodeSetsSeveralAxes()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M208 X-1:1 Y-2:2"), Reply.IsEmpty);

        Assert.Multiple(async () =>
        {
            Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((-1.0f, 1.0f)));
            Assert.That(await LimitsAsync(bench, 1), Is.EqualTo((-2.0f, 2.0f)));
        });
    }

    /// <summary>A hidden axis is in the report, and M208 sets its limits</summary>
    /// <remarks>
    /// RRF truth: the report and the loop run over every axis, hidden ones included (numTotalAxes). Seen on the emulation
    /// bench: with U hidden by M584 P3 the report ends ", U0.00:200.00", and M208 U0:50 sets its maximum. G1 does not move a
    /// hidden axis, so whether moves hold it to the limits cannot be seen
    /// </remarks>
    [Test]
    public async Task AHiddenAxisIsReportedAndSet()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, "M584 P3");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M208"), Reply.IsSuccess(Invariant($", U0.00:{Machines.XyMax:F2}")));
            Assert.That(await bench.Host.ExecuteCodeAsync("M208 U0:50"), Reply.IsEmpty);
            Assert.That(await LimitsAsync(bench, Machines.UAxis), Is.EqualTo((0.0f, 50.0f)));
        });
    }

    /// <summary>With M564 S1, an axis left beyond a lowered limit does not hold back a move of another axis</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove limits only the axes the move names. Seen on the emulation bench: at X50, after M208 X0:30,
    /// G1 Y1 runs and X stays at 50
    /// </remarks>
    [Test]
    public async Task AnAxisBeyondALoweredLimitDoesNotHoldBackAnotherAxis()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X50 F6000");
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string reply = await MoveAsync(bench, "G1 Y1");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 1, 1.0), Is.EqualTo(1.0).Within(1e-3), "Y moved");
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(1e-3), "X stayed where it was");
        });
    }

    /// <summary>With M564 S1, an axis left beyond a lowered limit may not go further out, short of the limit</summary>
    /// <remarks>Seen on the emulation bench: at X50, after M208 X0:30, G1 X40 is refused and X stays at 50</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnAxisBeyondALoweredLimitCannotMoveShortOfIt()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X50 F6000");
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string reply = await MoveAsync(bench, "G1 X40");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S1, an axis left beyond a lowered limit may move back inside it</summary>
    /// <remarks>Seen on the emulation bench: at X50, after M208 X0:30, G1 X10 reaches 10</remarks>
    [Test]
    public async Task AnAxisBeyondALoweredLimitCanMoveBackInside()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X50 F6000");
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string reply = await MoveAsync(bench, "G1 X10");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S1, a target up to 0.02 mm past a limit is accepted as it is</summary>
    /// <remarks>
    /// RRF truth: Kinematics::LimitPositionFromAxis allows AxisRoundingError, 0.02 mm, past each limit, for the rounding of
    /// homing through motor steps, and leaves such a target unchanged. Seen on the emulation bench: after M208 X0:30, G1
    /// X30.015 is accepted and X ends at 2401 steps, 30.0125 mm
    /// </remarks>
    [Test]
    public async Task ATargetWithinTheRoundingAllowanceIsAccepted()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string reply = await MoveAsync(bench, "G1 X30.015 F6000");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(2401), "30.015 mm to the nearest step, not 30");
        });
    }

    /// <summary>With M564 S1, a target more than 0.02 mm past a limit is refused</summary>
    /// <remarks>Seen on the emulation bench: after M208 X0:30, G1 X30.05 is refused</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATargetBeyondTheRoundingAllowanceIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string reply = await MoveAsync(bench, "G1 X30.05 F6000");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.Zero, "X did not move");
        });
    }

    /// <summary>With M564 S1 R0, a relative move past a limit is refused rather than stopped at it</summary>
    /// <remarks>
    /// RRF truth: a clamped move is an error unless it is relative and M564 R is 1. Seen on the emulation bench: at X50 with
    /// M208 X0:50 and M564 R0, G91 G1 X10 is "target position outside machine limits" and X stays at 50. Here X starts at
    /// 0 and G91 G1 X100 would end past the limit
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithM564R0ARelativeMovePastALimitIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0 R0", Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M208 X0:50");
        await bench.Host.ExecuteCodeAsync("G91");
        string reply = await MoveAsync(bench, "G1 X100 F6000");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.Zero, "X did not move");
        });
    }

    /// <summary>With M564 S1, the limits hold the machine position, with the workplace offset added</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove limits the coordinates after the workplace offset is added. Seen on the emulation bench:
    /// with G10 L2 P1 X20 and G54, after M208 X0:30, G1 X15 (machine 35) is refused and G1 X5 reaches machine 25.
    /// G53Tests covers the same for a tool offset
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TheLimitsHoldTheMachinePositionWithAWorkplaceOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");
        await bench.Host.ExecuteCodeAsync("G54");
        await bench.Host.ExecuteCodeAsync("M208 X0:30");

        string beyond = await MoveAsync(bench, "G1 X15 F6000");
        int stepsAfterBeyond = bench.CanMaster.ScheduledSteps(Machines.XDriver);
        string inside = await MoveAsync(bench, "G1 X5");

        Assert.Multiple(async () =>
        {
            Assert.That(beyond, Reply.IsError(), "machine X 35 is past the limit");
            Assert.That(stepsAfterBeyond, Is.Zero, "and X did not move");
            Assert.That(inside, Reply.IsEmpty, "machine X 25 is inside it");
            Assert.That(await MachinePositionAsync(bench, 0, 25.0), Is.EqualTo(25.0).Within(1e-3));
        });
    }

    /// <summary>A move queued before M208 keeps its target</summary>
    /// <remarks>
    /// RRF truth: the limits are applied as a move is read, so a move already queued is not changed by M208. The timeline
    /// is held so the move cannot finish before M208 is sent
    /// </remarks>
    [Test]
    public async Task AMoveQueuedBeforeM208KeepsItsTarget()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, "M564 S1 H0", Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X150 F6000");

        Task<string> m208 = bench.Host.ExecuteCodeAsync("M208 X0:100");
        string reply = await timeline.WhileRunningAsync(() => m208);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo((int)(150 * Machines.XyStepsPerMm)), "X went to 150");
            Assert.That(await LimitsAsync(bench, 0), Is.EqualTo((0.0f, 100.0f)));
        });
    }

    /// <summary>Homing against a low-end endstop sets the axis to the minimum M208 last set</summary>
    /// <remarks>
    /// RRF truth: when a homing move stops on its endstop, the axis is set to AxisMinimum or AxisMaximum by the endstop's end
    /// (GCodes4.cpp). G28Tests covers the configured minimum; here M208 changes it first
    /// </remarks>
    [Test]
    public async Task HomingAtTheLowEndSetsTheNewMinimum()
    {
        await using Bench bench = await StartBenchAsync(XEndstopLine, sd => sd.WriteSys("homex.g", "G91\nG1 H1 X-250 F3000\nG90\n"));
        await bench.Host.ExecuteCodeAsync("M208 X-20:200");

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 X");
        StopMove(bench.CanMaster, await WaitForArmedMoveAsync(bench.CanMaster, 0, "the G1 H1 move arriving armed on the endstop"));

        Assert.That(await home, Reply.IsEmpty);
        Assert.That(await MachinePositionAsync(bench, 0, -20.0), Is.EqualTo(-20.0).Within(1e-3));
    }

    /// <summary>Homing against a high-end endstop sets the axis to the maximum M208 last set</summary>
    /// <remarks>RRF truth: as for the low end, with AxisMaximum</remarks>
    [Test]
    public async Task HomingAtTheHighEndSetsTheNewMaximum()
    {
        string highEnd = $"M574 X2 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"";
        await using Bench bench = await StartBenchAsync(highEnd, sd => sd.WriteSys("homex.g", "G91\nG1 H1 X250 F3000\nG90\n"));
        await bench.Host.ExecuteCodeAsync("M208 X0:180");

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 X");
        StopMove(bench.CanMaster, await WaitForArmedMoveAsync(bench.CanMaster, 0, "the G1 H1 move arriving armed on the endstop"));

        Assert.That(await home, Reply.IsEmpty);
        Assert.That(await MachinePositionAsync(bench, 0, 180.0), Is.EqualTo(180.0).Within(1e-3));
    }
}
