using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static SystemTests.Host.Config.Machines;

namespace SystemTests.Scenarios.Behaviour.Moves;

/// <summary>
/// X, Y and Z are the axes with those letters, whatever order M584 created them in, and a machine may
/// not have all three
/// </summary>
/// <remarks>
/// <para>
/// RepRapFirmware always has X, Y and Z as its first three axes, so its code can and does treat axis
/// positions 0, 1 and 2 as X, Y and Z. DSF has no default axes: M584 creates each one, in whatever
/// order config.g names them across separate codes, so every part of the motion system finds X, Y and
/// Z by letter instead. Within one M584 the axes are created in letter order, so the out-of-order
/// machines here are each made by more than one M584.
/// </para>
/// <para>
/// Each scenario runs on the usual order as well as the permuted ones, with the same expectations
/// stated by letter, so the usual machine shows the behaviour is unchanged and the others show it
/// does not depend on where the axes are. Each letter and the extruder are on the same driver in every
/// order, so a move reaching the wrong driver shows in the packets
/// </para>
/// </remarks>
[TestFixture]
public class AxisLetterOrderTests : BenchFixture
{
    /// <summary>The drivers of <see cref="Machines.DriverBoard"/> U and V are on, which no machine maps</summary>
    private const byte UDriver = 4, VDriver = 5;

    /// <summary>Steps per mm of every axis but Z</summary>
    private const float XyuStepsPerMm = XyStepsPerMm;

    /// <summary>The M584 lines of each machine, and the order the axes end up in</summary>
    private static readonly Dictionary<string, string> Creation = new()
    {
        // The usual config.g: one M584, so the axes come out in letter order
        ["XYZU"] = $"M584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} Z{Expansion.Driver(Machines.DriverBoard, ZDriver)} U{Expansion.Driver(Machines.DriverBoard, UDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}",

        // Y created before X, and Z after both
        ["YXZU"] = $"M584 Y{Expansion.Driver(Machines.DriverBoard, YDriver)}\nM584 X{Expansion.Driver(Machines.DriverBoard, XDriver)}\nM584 Z{Expansion.Driver(Machines.DriverBoard, ZDriver)} U{Expansion.Driver(Machines.DriverBoard, UDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}",

        // Z left until after U, so it is the fourth axis rather than the third
        ["XYUZ"] = $"M584 U{Expansion.Driver(Machines.DriverBoard, UDriver)} X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}\nM584 Z{Expansion.Driver(Machines.DriverBoard, ZDriver)}",

        // Z created first, ahead of the axes that have to be homed before it
        ["ZXYU"] = $"M584 Z{Expansion.Driver(Machines.DriverBoard, ZDriver)}\nM584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} U{Expansion.Driver(Machines.DriverBoard, UDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}"
    };

    /// <summary>Everything but the drive mapping, given by letter so it is the same on every machine</summary>
    private static readonly string Configuration = $"""
        M92 X{XyuStepsPerMm} Y{XyuStepsPerMm} Z{ZStepsPerMm} U{XyuStepsPerMm} E{EStepsPerMm}
        M906 X800 Y800 Z800 U800 E800
        M201 X500 Y500 Z100 U500 E250
        M203 X6000 Y6000 Z600 U6000 E3600
        M566 X900 Y900 Z60 U900 E120
        M208 X0:200 Y0:200 Z0:150 U0:200
        M302 P1
        M564 H0 S0
        M563 P0 D0
        T0
        """;

    /// <summary>The axis orders every scenario runs on</summary>
    private static readonly string[] Orders = ["XYZU", "YXZU", "XYUZ", "ZXYU"];

    /// <summary>
    /// Boot a machine whose axes were created in the given order
    /// </summary>
    /// <param name="order">Which machine, one of <see cref="Creation"/>'s keys</param>
    /// <param name="before">Configuration to run before M584 creates any axis</param>
    /// <param name="after">Configuration to run once the machine is set up, which is where M669 goes</param>
    /// <param name="prepareSd">Populates the rest of the virtual SD card</param>
    private static Task<Bench> StartAsync(string order, string before = "", string after = "",
                                             Action<VirtualSd>? prepareSd = null)
        => Bench.With($"M569 P{Expansion.Driver(Machines.DriverBoard, XDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, YDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, ZDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, EDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, UDriver)} S1\n{before}\n{Creation[order]}\n{Configuration}\n{after}")
                .WithSd(prepareSd)
                .StartAsync();

    /// <summary>
    /// A move on each letter turns the driver M584 gave that letter, whatever order the axes were created in
    /// </summary>
    /// <remarks>
    /// RepRapFirmware starts every machine with X, Y and Z as its first three axes
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L184-L190">GCodes::Init</see>), so an M584 naming them only changes their
    /// drivers, and a new letter such as U is added after them
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L503-L520">M584</see>), so RepRapFirmware's axes here are always X, Y, Z, U
    /// in that order. DSF has no default axes and creates each one when config.g names it, so here X, Y and Z may be
    /// first, second or fourth, and each still moves its own driver (rrf-differences.md section 5.1)
    /// </remarks>
    [TestCaseSource(nameof(Orders))]
    [RrfDifference]
    public async Task EachLetterMovesTheDriverItIsMappedTo(string order)
    {
        await using Bench bench = await StartAsync(order);
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> x = await bench.RunMoveAsync("G1 X10 F6000");
        IReadOnlyList<ScheduledMove> y = await bench.RunMoveAsync("G1 Y10 F6000");
        IReadOnlyList<ScheduledMove> z = await bench.RunMoveAsync("G1 Z1 F600");
        IReadOnlyList<ScheduledMove> u = await bench.RunMoveAsync("G1 U5 F6000");

        Assert.Multiple(() =>
        {
            Assert.That(x.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "X");
            Assert.That(x.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(x.Distance(), Is.EqualTo(10.0f).Within(1e-3f));
            Assert.That(y.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, YDriver) }), "Y");
            Assert.That(y.Steps(YDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(z.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }), "Z");
            Assert.That(z.Steps(ZDriver), Is.EqualTo(1 * ZStepsPerMm));
            Assert.That(u.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, UDriver) }), "U");
            Assert.That(u.Steps(UDriver), Is.EqualTo(5 * XyuStepsPerMm));
        });
    }

    [TestCaseSource(nameof(Orders))]
    public async Task G92SetsThePositionOfTheAxisWithEachLetter(string order)
    {
        await using Bench bench = await StartAsync(order);

        await bench.Host.ExecuteCodeAsync("G92 X5 Y7 Z3 U2");

        // The machine position is published from the live position, so it is waited for
        foreach ((char letter, float position) in new[] { ('X', 5.0f), ('Y', 7.0f), ('Z', 3.0f), ('U', 2.0f) })
        {
            await bench.Host.WaitForNumberAsync(model => model.Move.Axes.First(axis => axis.Letter == letter).MachinePosition,
                                                position, $"{letter}'s machine position");
        }
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadAxisAsync('X', axis => axis.UserPosition), Is.EqualTo(5.0f).Within(1e-3f));
            Assert.That(await bench.Host.ReadAxisAsync('Z', axis => axis.UserPosition), Is.EqualTo(3.0f).Within(1e-3f));
            Assert.That(await bench.Host.ReadAxisAsync('Z', axis => axis.Homed), Is.True, "G92 marks the named axes homed");
        });

        // A move from there goes from there: 10 more mm of X is 400 steps to X's driver only
        IReadOnlyList<ScheduledMove> move = await bench.RunMoveAsync("G1 X10 F6000");
        Assert.Multiple(() =>
        {
            Assert.That(move.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }));
            Assert.That(move.Steps(XDriver), Is.EqualTo(5 * XyuStepsPerMm));
        });
    }

    [TestCaseSource(nameof(Orders))]
    public async Task AToolsDefaultMapsAreTheAxesWithThoseLetters(string order)
    {
        await using Bench bench = await StartAsync(order);

        int[][] maps = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Axes.Select(map => map.ToArray()).ToArray());
        Assert.That(maps, Is.EqualTo(new[] { new[] { order.IndexOf('X') }, new[] { order.IndexOf('Y') }, new[] { order.IndexOf('Z') } }),
                    "M563 maps X to the axis lettered X, and so on");

        // The tool's offsets are taken off the axes they belong to
        await bench.Host.ExecuteCodeAsync("G10 P0 X2 Y-1 Z0.5");
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 X10 Y10 Z5 F600");

        Assert.Multiple(() =>
        {
            Assert.That(moves.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver),
                (Machines.DriverBoard, ZDriver)
            }), "U does not move");
            Assert.That(moves.Steps(XDriver), Is.EqualTo((10 - 2) * XyuStepsPerMm), "X less X's offset");
            Assert.That(moves.Steps(YDriver), Is.EqualTo((10 + 1) * XyuStepsPerMm), "Y less Y's offset");
            Assert.That(moves.Steps(ZDriver), Is.EqualTo((5 - 0.5f) * ZStepsPerMm), "Z less Z's offset");
        });

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadAxisAsync('X', axis => axis.UserPosition), Is.EqualTo(10.0f).Within(1e-3f),
                        "the user position comes back to the axis it was commanded on");
            Assert.That(await bench.Host.ReadAxisAsync('Z', axis => axis.UserPosition), Is.EqualTo(5.0f).Within(1e-3f));
        });
    }

    [TestCaseSource(nameof(Orders))]
    public async Task M290SBabystepsTheAxisLetteredZ(string order)
    {
        await using Bench bench = await StartAsync(order);

        string reply = await bench.Host.ExecuteCodeAsync("M290 S0.1");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadAxisAsync('Z', axis => axis.Babystep), Is.EqualTo(0.1f).Within(1e-5f));
            foreach (char other in "XYU")
            {
                Assert.That(await bench.Host.ReadAxisAsync(other, axis => axis.Babystep), Is.Zero, $"{other} is not babystepped");
            }
        });

        // The next move carries the babystep, on Z's driver
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 Z1 F600");
        Assert.Multiple(() =>
        {
            Assert.That(moves.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }));
            Assert.That(moves.Steps(ZDriver), Is.EqualTo((1 + 0.1f) * ZStepsPerMm).Within(1));
        });
    }

    [TestCaseSource(nameof(Orders))]
    public async Task ZHomedWithAProbeWaitsForXAndYWhereverItIs(string order)
    {
        // No Z endstop, so Z homes with the probe and X and Y have to be homed first. Each macro
        // records that it ran
        static void Macros(VirtualSd sd)
        {
            foreach (char letter in "xyz")
            {
                sd.WriteSys($"home{letter}.g", $"G92 {char.ToUpperInvariant(letter)}0\nset global.order = global.order ^ \"{letter}\"\n");
            }
        }
        await using Bench bench = await StartAsync(order, after: "global order = \"\"", prepareSd: Macros);

        string refused = await bench.Host.ExecuteCodeAsync("G28 Z");
        string xy = new([.. order.Where(letter => letter is 'X' or 'Y')]);
        Assert.That(refused, Reply.IsError($"Must home axes [{xy}] before homing [Z]"),
                    "Z alone cannot be homed before X and Y");

        string reply = await bench.Host.ExecuteCodeAsync("G28 Z Y X");
        string ran = (await bench.Host.ExecuteCodeAsync("echo global.order")).Trim();

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(ran.Last(), Is.EqualTo('z'), "Z is homed after X and Y, wherever it is in the axis list");
            Assert.That(ran.Order(), Is.EqualTo("xyz"), "each macro ran once");
            Assert.That(await bench.Host.ReadAxisAsync('Z', axis => axis.Homed), Is.True);
        });
    }

    /// <summary>
    /// M669 K1 couples the axes lettered X and Y wherever they are in the axis list, Z keeps its own motor, and
    /// <c>move.kinematics.inverseMatrix</c> has the coupling at X's and Y's indices
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's CoreXY matrix couples the first two axes by position
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/CoreKinematics.cpp#L208-L212">CoreKinematics</see>), which are always X and
    /// Y there. DSF's axes can be in any order, so it places the coupling at the axes lettered X and Y; a matrix placed
    /// by position would couple Z with X on the ZXYU machine here, and swap X's and Y's roles on YXZU
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [TestCaseSource(nameof(Orders))]
    [RrfDifference]
    public async Task CoreXYCouplesTheAxesLetteredXAndY(string order)
    {
        await using Bench bench = await StartAsync(order, after: "M669 K1");
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> alongX = await bench.RunMoveAsync("G1 X10 F6000");
        IReadOnlyList<ScheduledMove> alongY = await bench.RunMoveAsync("G1 Y10 F6000");
        IReadOnlyList<ScheduledMove> alongZ = await bench.RunMoveAsync("G1 Z1 F600");

        Assert.Multiple(() =>
        {
            Assert.That(alongX.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm), "X is the sum of the two motors");
            Assert.That(alongX.Steps(YDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongY.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm), "Y is their difference");
            Assert.That(alongY.Steps(YDriver), Is.EqualTo(-10 * XyuStepsPerMm));
            Assert.That(alongZ.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }),
                        "Z keeps a motor of its own");
            Assert.That(alongX.Concat(alongY).SelectMany(move => move.Drivers).Select(driver => driver.DriverNumber),
                        Has.None.EqualTo(UDriver).And.None.EqualTo(ZDriver), "nor do Z and U join in");
        });

        int x = order.IndexOf('X'), y = order.IndexOf('Y');
        float[][] inverse = await bench.Host.ReadModelAsync(
            model => ((CoreKinematics)model.Move.Kinematics).InverseMatrix.Select(row => row.ToArray()).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(new[] { inverse[x][x], inverse[x][y], inverse[y][x], inverse[y][y] }, Is.EqualTo(new[] { 1.0f, 1.0f, 1.0f, -1.0f }),
                        "move.kinematics.inverseMatrix has the coupling at the axes' own indices");
        });
    }

    [TestCaseSource(nameof(Orders))]
    public async Task AMatrixRowGivenByLetterGoesToThatAxis(string order)
    {
        // U's row turns U's own motor twice as far. The columns are motors in axis order, which is the
        // one thing about M669 that is positional, so the row is written for this machine's order
        string row = string.Join(':', order.Select(letter => letter == 'U' ? "2" : "0"));
        await using Bench bench = await StartAsync(order, after: $"M669 U{row}");
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> u = await bench.RunMoveAsync("G1 U5 F6000");
        IReadOnlyList<ScheduledMove> z = await bench.RunMoveAsync("G1 Z1 F600");

        Assert.Multiple(() =>
        {
            Assert.That(u.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, UDriver) }));
            Assert.That(u.Steps(UDriver), Is.EqualTo(2 * 5 * XyuStepsPerMm), "U's row was replaced");
            Assert.That(z.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }));
            Assert.That(z.Steps(ZDriver), Is.EqualTo(1 * ZStepsPerMm), "Z's row was not");
        });
    }

    /// <summary>
    /// A linear delta turns its towers the same, step for step and piece by piece, whichever order X, Y and Z were
    /// created in
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's linear delta drives towers A, B and C on axes 0, 1 and 2 and reads the head's position from
    /// those axes (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/LinearDeltaKinematics.cpp#L170-L182">LinearDeltaKinematics::Transform</see>),
    /// which are always X, Y and Z there. DSF finds the axes lettered X, Y and Z wherever M584 put them
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [TestCaseSource(nameof(Orders))]
    [RrfDifference]
    public async Task ADeltaMovesTheSameWhicheverOrderItsTowersWereCreatedIn(string order)
    {
        // The move is compared driver by driver against the usual order
        const string delta = "M665 L215 R105.6 H240 B80";
        const string moves = "G90\nG92 X0 Y0 Z100";

        await using Bench canonical = await StartAsync("XYZU", after: delta);
        await using Bench permuted = await StartAsync(order, after: delta);
        foreach (Bench bench in new[] { canonical, permuted })
        {
            foreach (string line in moves.Split('\n'))
            {
                await bench.Host.ExecuteCodeAsync(line);
            }
        }

        IReadOnlyList<ScheduledMove> expected = await canonical.RunMoveAsync("G1 X10 Y-5 Z90 F3000");
        IReadOnlyList<ScheduledMove> actual = await permuted.RunMoveAsync("G1 X10 Y-5 Z90 F3000");

        Assert.Multiple(() =>
        {
            Assert.That(expected.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver),
                (Machines.DriverBoard, ZDriver)
            }), "every tower moves for a move in X, Y and Z");
            Assert.That(actual.DriversMoved(), Is.EquivalentTo(expected.DriversMoved()));
            foreach (byte driver in new[] { XDriver, YDriver, ZDriver, UDriver })
            {
                Assert.That(actual.Steps(driver), Is.EqualTo(expected.Steps(driver)), $"driver 1.{driver}");
            }
            Assert.That(actual.Distance(), Is.EqualTo(expected.Distance()).Within(1e-3f));
            Assert.That(actual.Select(move => move.TotalClocks), Is.EqualTo(expected.Select(move => move.TotalClocks)),
                        "and with the same profile, piece by piece");
        });
    }

    /// <summary>M669 refuses a matrix that cannot be inverted, keeps the matrix it had, and X still moves alone</summary>
    /// <remarks>
    /// RepRapFirmware takes such a matrix: the code succeeds, "Invalid kinematics matrix" arrives as a separate error
    /// message, and the matrix it reads positions back through is left all zero
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/CoreKinematics.cpp#L102-L119">CoreKinematics::Recalc</see>), so the machine
    /// moves on a geometry it cannot work out its position from. DSF refuses the code with RepRapFirmware's words and
    /// keeps the previous matrix, so the object model never holds a geometry the machine cannot run
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M669RefusesAMatrixItCannotInvert()
    {
        // Both rows turn the same two motors the same way, so no motor positions tell X from Y. The
        // axes exist, so the matrix can be judged as M669 gives it
        await using Bench bench = await StartAsync("XYZU");

        string refused = await bench.Host.ExecuteCodeAsync("M669 X1:1 Y1:1");
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> move = await bench.RunMoveAsync("G1 X10 F6000");

        float[][] inverse = await bench.Host.ReadModelAsync(
            model => ((CoreKinematics)model.Move.Kinematics).InverseMatrix.Select(row => row.ToArray()).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(refused, Reply.IsError("Invalid kinematics matrix"), "RepRapFirmware's words");
            Assert.That(inverse[0][..2], Is.EqualTo(new[] { 1.0f, 0.0f }), "the geometry that was there stays");
            Assert.That(inverse[1][..2], Is.EqualTo(new[] { 0.0f, 1.0f }));
            Assert.That(move.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "and still moves");
        });
    }

    /// <summary>
    /// M669 with a row for a letter the machine has no axis for is refused whole: X's row is unchanged and X still
    /// moves alone
    /// </summary>
    /// <remarks>
    /// RepRapFirmware reads a row only for each letter that is one of its axes
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/CoreKinematics.cpp#L260-L285">CoreKinematics::Configure</see>), so it ignores
    /// the A row without a word and applies the rest of the code, here X's row. DSF refuses the whole code: config.g
    /// creates the axes before M669 describes them, so a row for a letter with no axis is a mistake rather than
    /// something to keep for later (rrf-differences.md section 5.1)
    /// </remarks>
    [TestCase("M669 A1:0:0:0")]
    [TestCase("M669 X1:1:0:0 A1:0:0:0")]
    [RrfDifference]
    public async Task M669RefusesARowForAnAxisTheMachineDoesNotHave(string code)
    {
        // config.g creates the axes before M669 describes them, so a row for a letter with no axis is
        // a mistake rather than something to keep for later. Nothing of the code is applied
        await using Bench bench = await StartAsync("XYZU");

        string refused = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> move = await bench.RunMoveAsync("G1 X10 F6000");

        float[][] inverse = await bench.Host.ReadModelAsync(
            model => ((CoreKinematics)model.Move.Kinematics).InverseMatrix.Select(row => row.ToArray()).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(refused, Reply.IsError("The machine has no A axis"));
            Assert.That(inverse[0][..4], Is.EqualTo(new[] { 1.0f, 0.0f, 0.0f, 0.0f }), "X's row is as it was");
            Assert.That(move.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "and X still moves alone");
        });
    }

    [Test]
    public async Task M669RefusesARowLongerThanTheMachineHasAxes()
    {
        // The values are the motors of the machine's axes in axis order, so there are at most four here
        await using Bench bench = await StartAsync("XYZU");

        string refused = await bench.Host.ExecuteCodeAsync("M669 X1:0:0:0:1");

        Assert.That(refused, Reply.IsError(CodeErrors.ArrayTooLong('X')),
                    "RepRapFirmware's words, pointing at the value there is no motor for");
    }

    [TestCase("M669 X1")]
    [TestCase("M669 X1:0")]
    public async Task M669ZeroesTheMotorsAShortRowLeavesOut(string code)
    {
        // X drives its own motor and Y's on CoreXY, so a row that kept what it did not name would still
        // turn Y's motor. CoreKinematics::Configure zeroes everything after the last value it read
        await using Bench bench = await StartAsync("XYZU", after: "M669 K1");

        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> move = await bench.RunMoveAsync("G1 X10 F6000");

        float[][] inverse = await bench.Host.ReadModelAsync(
            model => ((CoreKinematics)model.Move.Kinematics).InverseMatrix.Select(row => row.ToArray()).ToArray());
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(inverse[0], Is.EqualTo(new[] { 1.0f, 0.0f, 0.0f, 0.0f }), "the motors the row leaves out are zero");
            Assert.That(inverse[1], Is.EqualTo(new[] { 1.0f, -1.0f, 0.0f, 0.0f }), "and Y's row is as it was");
            Assert.That(move.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "so X moves its own motor alone");
        });
    }

    [Test]
    public async Task AnAxisCreatedAfterM669HasAMotorOfItsOwn()
    {
        // M669 K1 only needs X and Y, so Z and U can be created after it. Each joins the matrices as
        // the identity, and X and Y stay coupled
        await using Bench bench = await Bench.StartAsync($"M569 P{Expansion.Driver(Machines.DriverBoard, XDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, YDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, ZDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, EDriver)} S1\nM569 P{Expansion.Driver(Machines.DriverBoard, UDriver)} S1\nM584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)}\nM669 K1\nM584 Z{Expansion.Driver(Machines.DriverBoard, ZDriver)} U{Expansion.Driver(Machines.DriverBoard, UDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}\n{Configuration}");
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> x = await bench.RunMoveAsync("G1 X10 F6000");
        IReadOnlyList<ScheduledMove> z = await bench.RunMoveAsync("G1 Z1 F600");
        IReadOnlyList<ScheduledMove> u = await bench.RunMoveAsync("G1 U5 F6000");

        float[][] inverse = await bench.Host.ReadModelAsync(
            model => ((CoreKinematics)model.Move.Kinematics).InverseMatrix.Select(row => row.ToArray()).ToArray());
        float[][] expected = [[1, 1, 0, 0], [1, -1, 0, 0], [0, 0, 1, 0], [0, 0, 0, 1]];
        Assert.Multiple(() =>
        {
            Assert.That(inverse, Is.EqualTo(expected), "CoreXY's coupling and the identity for Z and U");
            Assert.That(x.DriversMoved(), Is.EquivalentTo(new[] { (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver) }),
                        "X still drives both CoreXY motors");
            Assert.That(z.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }));
            Assert.That(z.Steps(ZDriver), Is.EqualTo(1 * ZStepsPerMm));
            Assert.That(u.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, UDriver) }));
            Assert.That(u.Steps(UDriver), Is.EqualTo(5 * XyuStepsPerMm));
        });
    }

    // ---- Geometries that need more than X, Y and Z ----------------------------------------------

    /// <summary>X, Y, Z, U and V on their drivers, created in the order given</summary>
    private static Task<Bench> StartCoreXyuMachineAsync(string creation, string after)
        => Bench.StartAsync($"""
            M569 P{Expansion.Driver(Machines.DriverBoard, XDriver)} S1
            M569 P{Expansion.Driver(Machines.DriverBoard, YDriver)} S1
            M569 P{Expansion.Driver(Machines.DriverBoard, ZDriver)} S1
            M569 P{Expansion.Driver(Machines.DriverBoard, UDriver)} S1
            M569 P{Expansion.Driver(Machines.DriverBoard, VDriver)} S1
            {creation}
            M92 X{XyuStepsPerMm} Y{XyuStepsPerMm} Z{ZStepsPerMm} U{XyuStepsPerMm} V{XyuStepsPerMm} A{XyuStepsPerMm}
            M201 X500 Y500 Z100 U500 V500 A500
            M203 X6000 Y6000 Z600 U6000 V6000 A6000
            M564 H0 S0
            {after}
            """);

    /// <summary>
    /// M669 K5 (CoreXYU) on a machine with X, Y, Z and A is refused: the Cartesian geometry stays, the homed axes stay
    /// homed, and X and A still move alone
    /// </summary>
    /// <remarks>
    /// RepRapFirmware selects any geometry without looking at the axes
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L4181-L4240">M669</see>) and marks every axis not homed. Its CoreXYU matrix
    /// takes the fourth and fifth axes as U and V
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/CoreKinematics.cpp#L214-L223">CoreKinematics</see>), so on this machine it
    /// would drive A as U. DSF finds U and V by letter, and refuses a geometry whose letters the machine does not have
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M669RefusesAGeometryWhoseAxesTheMachineDoesNotHave()
    {
        // CoreXYU needs U and V. A machine whose fourth axis is A has neither: RepRapFirmware would
        // take A for U because it is the fourth axis, DSF goes by the letter
        await using Bench bench = await StartCoreXyuMachineAsync($"M584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} Z{Expansion.Driver(Machines.DriverBoard, ZDriver)} A{Expansion.Driver(Machines.DriverBoard, UDriver)}", "G92 X0 Y0 Z0 A0");

        string refused = await bench.Host.ExecuteCodeAsync("M669 K5");
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> alongX = await bench.RunMoveAsync("G1 X10 F6000");
        IReadOnlyList<ScheduledMove> alongA = await bench.RunMoveAsync("G1 A5 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(refused, Reply.IsError("The machine has no U or V axis, which coreXYU kinematics needs"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Kinematics.Name), Is.EqualTo(KinematicsName.Cartesian),
                        "the geometry that was there stays");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes.Select(axis => axis.Homed).ToArray()), Has.All.True,
                        "and the axes G92 homed are still homed, as they would not be had the geometry changed");
            Assert.That(alongX.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "X still moves alone");
            Assert.That(alongX.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongA.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, UDriver) }), "as does A, on its own driver");
            Assert.That(alongA.Steps(UDriver), Is.EqualTo(5 * XyuStepsPerMm));
        });
    }

    /// <summary>The M584 lines of the CoreXYU machines, and the order the axes end up in</summary>
    private static readonly object[][] CoreXyuCreations =
    [
        [$"M584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} Z{Expansion.Driver(Machines.DriverBoard, ZDriver)} U{Expansion.Driver(Machines.DriverBoard, UDriver)} V{Expansion.Driver(Machines.DriverBoard, VDriver)}", "XYZUV"],
        [$"M584 Y{Expansion.Driver(Machines.DriverBoard, YDriver)}\nM584 U{Expansion.Driver(Machines.DriverBoard, UDriver)} V{Expansion.Driver(Machines.DriverBoard, VDriver)}\nM584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Z{Expansion.Driver(Machines.DriverBoard, ZDriver)}", "YUVXZ"],
    ];

    /// <summary>
    /// M669 K5 couples the motors of X, Y, U and V as RepRapFirmware's CoreXYU does, also on a machine whose axes were
    /// created in the order Y, U, V, X, Z, and Z keeps its own motor
    /// </summary>
    /// <remarks>
    /// RepRapFirmware's CoreXYU matrix is written by axis position: X and Y are axes 0 and 1, U and V axes 3 and 4
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/CoreKinematics.cpp#L214-L223">CoreKinematics</see>), which is where those
    /// letters always are there. DSF puts the same coefficients at the axes lettered X, Y, U and V wherever M584 put
    /// them (rrf-differences.md section 5.1)
    /// </remarks>
    [TestCaseSource(nameof(CoreXyuCreations))]
    [RrfDifference]
    public async Task CoreXYUDrivesTheMotorsOfItsLettersWhereverTheAxesAre(string creation, string order)
    {
        // RepRapFirmware's CoreXYU matrix: X turns the X and Y motors together, Y turns them apart and
        // the U and V motors apart, U turns the U and V motors together, and Z has a motor of its own
        await using Bench bench = await StartCoreXyuMachineAsync(creation, "M669 K5");
        Assert.That(await bench.Host.ReadModelAsync(model => new string([.. model.Move.Axes.Select(axis => axis.Letter)])),
                    Is.EqualTo(order), "the axes were created in this order");
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> alongX = await bench.RunMoveAsync("G1 X10 F6000");
        IReadOnlyList<ScheduledMove> alongY = await bench.RunMoveAsync("G1 Y10 F6000");
        IReadOnlyList<ScheduledMove> alongU = await bench.RunMoveAsync("G1 U5 F6000");
        IReadOnlyList<ScheduledMove> alongZ = await bench.RunMoveAsync("G1 Z1 F600");

        Assert.Multiple(() =>
        {
            Assert.That(alongX.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver)
            }), "X");
            Assert.That(alongX.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongX.Steps(YDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongX.Distance(), Is.EqualTo(10.0f).Within(1e-3f));

            Assert.That(alongY.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver),
                (Machines.DriverBoard, UDriver), (Machines.DriverBoard, VDriver)
            }), "Y");
            Assert.That(alongY.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongY.Steps(YDriver), Is.EqualTo(-10 * XyuStepsPerMm));
            Assert.That(alongY.Steps(UDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(alongY.Steps(VDriver), Is.EqualTo(-10 * XyuStepsPerMm));
            Assert.That(alongY.Distance(), Is.EqualTo(10.0f).Within(1e-3f));

            Assert.That(alongU.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, UDriver), (Machines.DriverBoard, VDriver)
            }), "U");
            Assert.That(alongU.Steps(UDriver), Is.EqualTo(5 * XyuStepsPerMm));
            Assert.That(alongU.Steps(VDriver), Is.EqualTo(5 * XyuStepsPerMm));
            Assert.That(alongU.Distance(), Is.EqualTo(5.0f).Within(1e-3f));

            Assert.That(alongZ.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, ZDriver) }), "Z");
            Assert.That(alongZ.Steps(ZDriver), Is.EqualTo(1 * ZStepsPerMm));

            foreach (ScheduledMove move in alongX.Concat(alongY).Concat(alongU).Concat(alongZ))
            {
                foreach (ScheduleMoveDriver driver in move.Drivers)
                {
                    Assert.That(driver.BoardAddress, Is.EqualTo(Machines.DriverBoard));
                    Assert.That(driver.IsExtruder, Is.Zero, "every one of them is an axis driver");
                    Assert.That(driver.Extrusion, Is.Zero);
                    MoveCapture.AssertWatchesNothing(driver, "a travel move stops on nothing");
                }
            }
        });
    }

    // ---- A machine without Z --------------------------------------------------------------------

    /// <summary>X, Y and an extruder, and nothing lettered Z</summary>
    private static readonly string NoZConfig = $"""
        M569 P{Expansion.Driver(Machines.DriverBoard, XDriver)} S1
        M569 P{Expansion.Driver(Machines.DriverBoard, YDriver)} S1
        M569 P{Expansion.Driver(Machines.DriverBoard, EDriver)} S1
        M584 X{Expansion.Driver(Machines.DriverBoard, XDriver)} Y{Expansion.Driver(Machines.DriverBoard, YDriver)} E{Expansion.Driver(Machines.DriverBoard, EDriver)}
        M92 X{XyuStepsPerMm} Y{XyuStepsPerMm} E{EStepsPerMm}
        M201 X500 Y500 E250
        M203 X6000 Y6000 E3600
        M208 X0:200 Y0:200
        M302 P1
        M564 H0 S0
        """;

    [Test]
    public async Task WithoutZAToolHasNoZMap()
    {
        await using Bench bench = await Bench.StartAsync(NoZConfig + "\nM563 P0 D0\nT0");

        int[][] maps = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Axes.Select(map => map.ToArray()).ToArray());
        Assert.That(maps, Is.EqualTo(new[] { new[] { 0 }, new[] { 1 }, Array.Empty<int>() }),
                    "X and Y map to their axes and Z to nothing");

        // And the tool still moves X and Y
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 X10 Y10 F6000");
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
            Assert.That(moves.Steps(YDriver), Is.EqualTo(10 * XyuStepsPerMm));
        });
    }

    /// <summary>On a machine without Z, M290 S is an error and changes nothing, and M290 X still babysteps X</summary>
    /// <remarks>
    /// RepRapFirmware takes S as Z's babystep and applies it to axis 2
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L2884-L2891">M290</see>), which is always Z there because every machine
    /// starts with X, Y and Z. DSF has no default axes, so a machine may have no Z, and M290 S is then refused rather
    /// than silently doing nothing (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task WithoutZM290SIsAnError()
    {
        await using Bench bench = await Bench.StartAsync(NoZConfig);

        string refused = await bench.Host.ExecuteCodeAsync("M290 S0.1");
        string accepted = await bench.Host.ExecuteCodeAsync("M290 X0.1");

        Assert.Multiple(async () =>
        {
            Assert.That(refused, Reply.IsError("The machine has no Z axis"));
            Assert.That(accepted, Reply.IsEmpty, "the axes that do exist can still be babystepped");
            Assert.That(await bench.Host.ReadAxisAsync('X', axis => axis.Babystep), Is.EqualTo(0.1f).Within(1e-5f));
            Assert.That(await bench.Host.ReadAxisAsync('Y', axis => axis.Babystep), Is.Zero, "the refused code changed nothing");
        });
    }

    /// <summary>A Cartesian machine with X and Y and no Z moves X on X's driver</summary>
    /// <remarks>
    /// RepRapFirmware always has X, Y and Z, created before config.g runs
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L184-L190">GCodes::Init</see>), so it has no machine without Z. DSF has no
    /// default axes and creates only those M584 names, so a machine such as a plotter can leave Z out
    /// (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task WithoutZACartesianMachineStillMoves()
    {
        await using Bench bench = await Bench.StartAsync(NoZConfig);
        await bench.Host.ExecuteCodeAsync("G91");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 X10 F6000");

        Assert.That(moves.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }));
    }

    [TestCase("M665 L215 R105.6 H240 B80", "The machine has no Z axis, which linearDelta kinematics needs")]
    [TestCase("M669 K10", "The machine has no Z axis, which rotaryDelta kinematics needs")]
    [TestCase("M669 K3", "The machine has no Z axis, which linearDelta kinematics needs")]
    [Category("KnownGap")]
    public async Task WithoutZAGeometryThatNeedsItIsRefused(string geometry, string error)
    {
        await using Bench bench = await Bench.StartAsync(NoZConfig);

        string refused = await bench.Host.ExecuteCodeAsync(geometry);
        await bench.Host.ExecuteCodeAsync("G91");
        IReadOnlyList<ScheduledMove> move = await bench.RunMoveAsync("G1 X10 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(refused, Reply.IsError(error));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Kinematics.Name), Is.EqualTo(KinematicsName.Cartesian),
                        "the geometry that was there stays");
            Assert.That(move.DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, XDriver) }), "and moves as it did");
            Assert.That(move.Steps(XDriver), Is.EqualTo(10 * XyuStepsPerMm));
        });
    }

    /// <summary>A SCARA with no Z axis turns its two joints exactly as the same SCARA with a Z axis does</summary>
    /// <remarks>
    /// RepRapFirmware's SCARA works out axis 2's motor position on every move, taking off the arms' crosstalk onto it
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/ScaraKinematics.cpp#L196-L198">ScaraKinematics::CartesianToMotorSteps</see>),
    /// and axis 2 is always Z there. DSF finds Z by letter and applies the crosstalk only when there is one, so a SCARA
    /// pen plotter needs no Z (rrf-differences.md section 5.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task WithoutZAScaraStillMovesItsArms()
    {
        // A pen plotter: a SCARA needs only its two joints, and its crosstalk onto Z has nothing to act
        // on. The move is compared driver by driver against the same SCARA with a Z axis. The distal
        // joint is limited to one side, so the elbow can bend only one way: which way an arm free to
        // bend either way ends up is state, which the two benches need not have arrived at alike
        const string scara = "M669 K4 B0:135";
        const string start = "G90\nG92 X100 Y50";

        await using Bench withZ = await Bench.StartAsync(NoZConfig + $"\nM569 P{Expansion.Driver(Machines.DriverBoard, ZDriver)} S1\nM584 Z{Expansion.Driver(Machines.DriverBoard, ZDriver)}\n" + scara);
        await using Bench withoutZ = await Bench.StartAsync(NoZConfig + "\n" + scara);
        foreach (Bench bench in new[] { withZ, withoutZ })
        {
            foreach (string line in start.Split('\n'))
            {
                await bench.Host.ExecuteCodeAsync(line);
            }
        }

        IReadOnlyList<ScheduledMove> expected = await withZ.RunMoveAsync("G1 X120 Y30 F3000");
        IReadOnlyList<ScheduledMove> actual = await withoutZ.RunMoveAsync("G1 X120 Y30 F3000");

        Assert.Multiple(async () =>
        {
            Assert.That(expected.DriversMoved(), Is.EquivalentTo(new[]
            {
                (Machines.DriverBoard, XDriver), (Machines.DriverBoard, YDriver)
            }), "both joints turn for a move in X and Y, and nothing drags Z");
            Assert.That(actual.DriversMoved(), Is.EquivalentTo(expected.DriversMoved()));
            Assert.That(actual.Steps(XDriver), Is.Not.Zero.And.EqualTo(expected.Steps(XDriver)), "the proximal joint");
            Assert.That(actual.Steps(YDriver), Is.Not.Zero.And.EqualTo(expected.Steps(YDriver)), "the distal joint");
            Assert.That(actual.Distance(), Is.EqualTo(expected.Distance()).Within(1e-3f));
            Assert.That(actual, Has.Count.EqualTo(expected.Count), "segmented the same way");
            for (int i = 0; i < Math.Min(actual.Count, expected.Count); i++)
            {
                Assert.That(actual[i].TotalClocks, Is.EqualTo(expected[i].TotalClocks), $"segment {i}'s duration");
                foreach (byte driver in new[] { XDriver, YDriver })
                {
                    Assert.That(actual[i].DriverFor(Machines.DriverBoard, driver),
                                Is.EqualTo(expected[i].DriverFor(Machines.DriverBoard, driver)),
                                $"segment {i}, driver 1.{driver}");
                }
            }
            Assert.That(await withoutZ.Host.ReadAxisAsync('X', axis => axis.UserPosition), Is.EqualTo(120.0f).Within(1e-2f));
            Assert.That(await withoutZ.Host.ReadAxisAsync('Y', axis => axis.UserPosition), Is.EqualTo(30.0f).Within(1e-2f));
        });
    }
}
