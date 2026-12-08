using System;
using System.Collections.Generic;
using System.Linq;
using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Kinematics;
using DuetControlServer.Motion.Native;
using NUnit.Framework;
using OmDriverId = DuetAPI.Utility.DriverId;

namespace UnitTests.Motion;

/// <summary>
/// Which endstop stops which motor, and which motors a move must not start
/// </summary>
/// <remarks>
/// These are the rules that have been wrong in practice, and every one of them fails silently: an
/// axis armed on the wrong switch runs into it, an axis held when it should not have moved reports
/// itself homed without moving, and a motor started when it was already down drives into a closed
/// switch. None of that is visible from the object model afterwards, which is why the decision is
/// made somewhere it can be tested against a machine description rather than against a printer
/// </remarks>
[TestFixture]
public class EndstopArmingTests
{
    private const int NumAxes = 3;

    /// <summary>
    /// A machine with three axes, one driver and one switch each unless Y is asked for more
    /// </summary>
    /// <remarks>
    /// The geometry is passed to the arming separately, so it is not described here: what the object
    /// model carries is the axes, their drivers and their endstop ports
    /// </remarks>
    private static (Move Move, Sensors Sensors) Machine(int yDrivers = 1, int ySwitches = 1,
                                                        int xDrivers = 1, int xSwitches = 1)
    {
        Move move = new();
        Sensors sensors = new();

        char[] letters = ['X', 'Y', 'Z'];
        for (int axis = 0; axis < NumAxes; axis++)
        {
            Axis a = new() { Letter = letters[axis] };
            int drivers = axis switch { 0 => xDrivers, 1 => yDrivers, _ => 1 };
            for (int i = 0; i < drivers; i++)
            {
                a.Drivers.Add(new OmDriverId(1, (axis * 4) + i));
            }
            move.Axes.Add(a);

            // Switch i of an axis is a port of its own, which is how M574 registers them
            List<string> ports = [];
            int switches = axis switch { 0 => xSwitches, 1 => ySwitches, _ => 1 };
            for (int i = 0; i < switches; i++)
            {
                ports.Add($"1.io{(axis * 4) + i}.in");
            }
            sensors.Endstops.Add(new Endstop
            {
                Type = EndstopType.InputPin,
                Port = string.Join(IoPorts.PortSeparator, ports),
                HighEnd = false
            });
        }
        return (move, sensors);
    }

    private static MoveStopInput[] NewStopInputs()
    {
        MoveStopInput[] stopInputs = new MoveStopInput[MotionLimits.MaxAxesPlusExtruders];
        for (int i = 0; i < stopInputs.Length; i++)
        {
            stopInputs[i] = new MoveStopInput();
        }
        return stopInputs;
    }

    /// <summary>
    /// Plan and arm the axes, as a move does
    /// </summary>
    /// <remarks>
    /// The two run in that order and against the same plans on a machine as well: what an axis
    /// watches is settled once, before the boards are told about it, and the arming below reads the
    /// same answer. Going through the planner here rather than hand-building plans is what keeps this
    /// suite testing the pair rather than half of it
    /// </remarks>
    private static ArmedMove Arm((Move Move, Sensors Sensors) machine, MoveStopInput[] stopInputs,
                                 IReadOnlyList<int> axes, Func<int, uint>? closed = null,
                                 KinematicsName kinematics = KinematicsName.Cartesian)
    {
        KinematicsEngine geometry = KinematicsFactory.Create(kinematics, machine.Move);
        List<EndstopPlan> plans = EndstopPlanner.Plan(CodeNaming(machine.Move, axes), machine.Move,
                                                      machine.Sensors, geometry, NumAxes, StepsPerMm,
                                                      FeedRateMmPerSec);
        return EndstopArming.Arm(machine.Move, geometry, NumAxes, plans, closed ?? (_ => 0), stopInputs);
    }

    /// <summary>Steps per mm of every drive, which only a stall endstop's speeds are worked out from</summary>
    private static readonly float[] StepsPerMm = Enumerable.Repeat(80.0f, MotionLimits.MaxAxesPlusExtruders).ToArray();

    /// <summary>How fast the move runs, in mm/sec</summary>
    private const float FeedRateMmPerSec = 30.0f;

    /// <summary>
    /// A <c>G1 H1</c> naming these axes, since that is what the planner reads the axes from
    /// </summary>
    /// <param name="move">The machine's axes, for their letters</param>
    /// <param name="axes">Axes to name</param>
    /// <returns>The code</returns>
    private static Code CodeNaming(Move move, IReadOnlyList<int> axes)
    {
        Code code = new() { Type = CodeType.GCode, MajorNumber = 1 };
        code.Parameters.Add(new CodeParameter('H', 1));
        foreach (int axis in axes)
        {
            code.Parameters.Add(new CodeParameter(move.Axes[axis].Letter, -300.0f));
        }
        return code;
    }

    [Test]
    public void AnIndependentAxisIsStoppedByItsOwnSwitch()
    {
        // stopAxis: nothing but this axis' drivers watches anything, so another axis in the same
        // move keeps its own endstop
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0, 2]);

        Assert.Multiple(() =>
        {
            Assert.That(armed.ArmedAxes, Is.EqualTo(new[] { 0, 2 }));
            Assert.That(stopInputs[0].NumSwitches, Is.EqualTo(1), "X watches its own switch");
            Assert.That(stopInputs[2].NumSwitches, Is.EqualTo(1), "and Z its own");
            Assert.That(stopInputs[1].NumSwitches, Is.Zero, "an axis the code did not name watches nothing");
            Assert.That(stopInputs[0].Handle, Is.Not.EqualTo(stopInputs[2].Handle), "under distinct handles");
            Assert.That(armed.AxesToHold, Is.Empty);
            Assert.That(armed.TriggeredAxes, Is.Zero);
        });
    }

    [Test]
    public void ACoupledAxisArmsEveryDriveOnTheOneSwitch()
    {
        // stopAll. On a CoreXY holding X still needs both motors, so stopping only "X's drivers"
        // would leave the other running and drag the head diagonally into the switch
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        Arm((move, sensors), stopInputs, [0], kinematics: KinematicsName.CoreXY);

        Assert.Multiple(() =>
        {
            Assert.That(stopInputs[0].NumSwitches, Is.EqualTo(1));
            Assert.That(stopInputs[1].Handle, Is.EqualTo(stopInputs[0].Handle), "Y's drive watches X's switch");
            Assert.That(stopInputs[1].Group, Is.EqualTo(stopInputs[0].Group), "under the one group");
            Assert.That(stopInputs[2].NumSwitches, Is.Zero, "and Z, which X does not need, watches nothing");
        });
    }

    [Test]
    public void ACoupledAxisKeepsEveryOneOfItsSwitches()
    {
        // The bug this replaced: demoting to stopAll collapsed the axis to its first switch, so the
        // second was armed on nothing - it did nothing, and M119 still showed it because the state
        // comes from the board. RepRapFirmware watches every port of an endstop whatever the action
        // M584 X1.0:2.0, M669 K1, M574 X1 P"2.io1.in+1.io0.in"
        (Move move, Sensors sensors) = Machine(xDrivers: 2, xSwitches: 2);
        sensors.Endstops[0]!.Port = "2.io1.in+1.io0.in";
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0], kinematics: KinematicsName.CoreXY);

        Assert.Multiple(() =>
        {
            Assert.That(armed.SharesSwitchesAcrossDrives, Is.True, "the set's drivers share them");
            Assert.That(stopInputs[0].NumSwitches, Is.EqualTo(2), "both switches are kept");
            Assert.That(stopInputs[0].Boards[0], Is.EqualTo(2), "the first on its own board");
            Assert.That(stopInputs[0].Boards[1], Is.EqualTo(1), "and the second on its own");
            Assert.That(stopInputs[1].NumSwitches, Is.EqualTo(2), "every drive carries them");
            Assert.That(stopInputs[1].Boards[1], Is.EqualTo(1));
        });
    }

    [Test]
    public void AnIndependentAxisDoesNotStopEveryDrive()
    {
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        Assert.That(Arm((move, sensors), stopInputs, [0]).SharesSwitchesAcrossDrives, Is.False);
    }

    /// <summary>Homing X and Y of a CoreXY in one move is refused, naming the drive they both need</summary>
    /// <remarks>
    /// RepRapFirmware accepts the move and watches both switches on its main board. X and Y share their motors, so
    /// the first switch to trigger stops every drive
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L136-L140">SwitchEndstop::PrimeAxis</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L164-L185">SwitchEndstop::CheckTriggered</see>),
    /// and only that axis is homed. In DSF, DuetCANMaster does the stopping, and each drive in the move carries one
    /// switch to stop on, so a drive both axes need cannot watch both switches. DSF refuses the move rather than leave
    /// one switch unwatched and run its axis the full length (rrf-differences.md section 2.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public void TwoAxesSharingADriveCannotBeHomedTogether()
    {
        // X and Y of a CoreXY both need both motors, so each drive would have to watch both
        // endstops. A drive carries one watch, so the second would overwrite the first and leave one
        // endstop watched by nobody - which is a move that runs to its full length
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        GCodeException? thrown = Assert.Throws<GCodeException>(
            () => Arm((move, sensors), stopInputs, [0, 1], kinematics: KinematicsName.CoreXY));
        Assert.That(thrown!.Message, Does.Contain("both need drive"), "and says which drive they collide on");
    }

    [Test]
    public void ACoupledAxisCanBeHomedAlongsideAnAxisItDoesNotShareADriveWith()
    {
        // Z is nothing to do with a CoreXY's X, so X's endstop stopping X and Y leaves Z homing
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0, 2], kinematics: KinematicsName.CoreXY);

        Assert.Multiple(() =>
        {
            Assert.That(armed.ArmedAxes, Is.EqualTo(new[] { 0, 2 }));
            Assert.That(stopInputs[0].Group, Is.EqualTo(0), "X and Y are one group");
            Assert.That(stopInputs[1].Group, Is.EqualTo(0));
            Assert.That(stopInputs[2].Group, Is.EqualTo(2), "and Z is its own");
            Assert.That(stopInputs[1].Handle, Is.EqualTo(stopInputs[0].Handle), "Y's drive watches X's switch");
            Assert.That(stopInputs[2].Handle, Is.Not.EqualTo(stopInputs[0].Handle), "Z watches its own");
        });
    }

    [Test]
    public void AnAxisWithNoEndstopIsRefusedRatherThanLeftUnarmed()
    {
        // Carrying on would run the move to its full commanded length with nothing to stop it, which
        // for a homing move means driving into the end of the axis
        (Move move, Sensors sensors) = Machine();
        sensors.Endstops[0]!.Port = null;
        MoveStopInput[] stopInputs = NewStopInputs();

        GCodeException? thrown = Assert.Throws<GCodeException>(() => Arm((move, sensors), stopInputs, [0]));
        Assert.That(thrown!.Message, Does.Contain("no port"), "and says why, since the axis letter alone does not");
    }

    [Test]
    public void AClosedSwitchHoldsTheAxisRatherThanDrivingIntoIt()
    {
        // The controller only stops a move when an input *changes*, so a switch already closed would
        // never report anything. The axis is commanded to stay where it is and counts as triggered,
        // because it is at its switch - which is the whole question a homing move asks
        (Move move, Sensors sensors) = Machine();
        sensors.Endstops[0]!.Triggered = true;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0], closed: axis => axis == 0 ? 0b1u : 0u);

        Assert.Multiple(() =>
        {
            Assert.That(armed.AxesToHold, Is.EqualTo(new[] { 0 }));
            Assert.That(armed.TriggeredAxes, Is.EqualTo(1u), "and it counts as having triggered");
            Assert.That(stopInputs[0].HeldDrivers, Is.Zero, "a single-switch axis holds the drive, not a motor");
        });
    }

    [Test]
    public void OneClosedSwitchOfAGantryHoldsOnlyThatMotor()
    {
        // The move that squares a gantry is exactly the one that starts with one side already down.
        // Holding the whole axis would make it do nothing and then call the axis homed
        (Move move, Sensors sensors) = Machine(yDrivers: 2, ySwitches: 2);
        sensors.Endstops[1]!.Triggered = true;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [1], closed: axis => axis == 1 ? 0b10u : 0u);

        Assert.Multiple(() =>
        {
            Assert.That(armed.AxesToHold, Is.Empty, "the axis still has a motor to move");
            Assert.That(armed.TriggeredAxes, Is.Zero, "and has not finished homing, so it is not latched");
            Assert.That(stopInputs[1].NumSwitches, Is.EqualTo(2), "each motor keeps its own switch");
            Assert.That(stopInputs[1].HeldDrivers, Is.EqualTo(0b10), "only the motor that is down is held");
        });
    }

    [Test]
    public void AGantryWithBothSwitchesClosedHoldsTheWholeAxis()
    {
        // Nothing is left to move, so this is the ordinary already-closed case again
        (Move move, Sensors sensors) = Machine(yDrivers: 2, ySwitches: 2);
        sensors.Endstops[1]!.Triggered = true;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [1], closed: axis => axis == 1 ? 0b11u : 0u);

        Assert.Multiple(() =>
        {
            Assert.That(armed.AxesToHold, Is.EqualTo(new[] { 1 }));
            Assert.That(armed.TriggeredAxes, Is.EqualTo(0b10u), "the axis is at its switches");
            Assert.That(stopInputs[1].HeldDrivers, Is.Zero, "the drive is held, so no motor needs holding");
        });
    }

    [Test]
    public void AClosedSwitchOnCoupledKinematicsHoldsEveryAxis()
    {
        // The one endstop stops every drive, so an endstop that is already closed has to hold every
        // drive too - including the axes this move never named
        (Move move, Sensors sensors) = Machine();
        sensors.Endstops[0]!.Triggered = true;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0], closed: axis => axis == 0 ? 0b1u : 0u,
                              kinematics: KinematicsName.CoreXY);

        Assert.That(armed.AxesToHold, Is.EqualTo(new[] { 0 }),
                    "the axis is held; the drives that move it follow from the kinematics");
    }

    /// <summary>
    /// A CoreXYUV: X and Y share one pair of motors, U and V share another, and the pairs are
    /// independent
    /// </summary>
    /// <remarks>
    /// <c>M584 X1.0 Y1.1 U1.2 V1.3</c> with
    /// <c>M669 K1 X1:1:0:0 Y1:-1:0:0 U0:0:1:1 V0:0:1:-1</c>
    /// </remarks>
    private static ((Move Move, Sensors Sensors) Machine, KinematicsEngine Geometry) CoreXYUV()
    {
        Move move = new();
        Sensors sensors = new();
        char[] letters = ['X', 'Y', 'U', 'V'];
        for (int axis = 0; axis < letters.Length; axis++)
        {
            Axis a = new() { Letter = letters[axis] };
            a.Drivers.Add(new OmDriverId(1, axis));
            move.Axes.Add(a);
            sensors.Endstops.Add(new Endstop { Type = EndstopType.InputPin, Port = $"1.io{axis}.in" });
        }

        CoreKinematics core = new();
        core.InverseMatrix.Clear();
        foreach (float[] row in new[] { new float[] { 1, 1, 0, 0 }, new float[] { 1, -1, 0, 0 },
                                        new float[] { 0, 0, 1, 1 }, new float[] { 0, 0, 1, -1 } })
        {
            core.InverseMatrix.Add(row);
        }
        move.Kinematics = core;
        return ((move, sensors), KinematicsFactory.Create(move.Kinematics, move));
    }

    private static ArmedMove ArmCoreXYUV((Move Move, Sensors Sensors) machine, KinematicsEngine geometry,
                                         MoveStopInput[] stopInputs, IReadOnlyList<int> axes)
    {
        List<EndstopPlan> plans = EndstopPlanner.Plan(CodeNaming(machine.Move, axes), machine.Move,
                                                      machine.Sensors, geometry, 4, StepsPerMm,
                                                      FeedRateMmPerSec);
        return EndstopArming.Arm(machine.Move, geometry, 4, plans, _ => 0, stopInputs);
    }

    /// <summary>
    /// On a CoreXYUV, homing X and U in one move stops the X and Y motors on X's switch and the U and V motors on U's,
    /// so both axes home
    /// </summary>
    /// <remarks>
    /// RepRapFirmware stops every drive when the switch of an axis that shares its motors triggers
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L136-L140">SwitchEndstop::PrimeAxis</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L164-L185">SwitchEndstop::CheckTriggered</see>),
    /// so the first of X and U to reach its switch stops the other short of its own, unhomed. DSF stops only the
    /// motors of the pair whose switch triggered, as RepRapFirmware does for two axes with a motor each
    /// (rrf-differences.md section 2.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public void TwoIndependentlyCoupledAxesAreHomedTogether()
    {
        // G1 H1 X100 U100. X needs motors 0 and 1, U needs 2 and 3, and the two sets share nothing -
        // so X's endstop stops X and Y, U's stops U and V, and both axes home in the one move.
        // RepRapFirmware accepts this move and stops every drive on the first trigger, leaving the
        // other axis unhomed wherever it happened to be
        ((Move move, Sensors sensors), KinematicsEngine geometry) = CoreXYUV();
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = ArmCoreXYUV((move, sensors), geometry, stopInputs, [0, 2]);

        Assert.Multiple(() =>
        {
            Assert.That(armed.ArmedAxes, Is.EqualTo(new[] { 0, 2 }));
            Assert.That(stopInputs[0].Group, Is.EqualTo(stopInputs[1].Group), "X and Y are one group");
            Assert.That(stopInputs[2].Group, Is.EqualTo(stopInputs[3].Group), "U and V are another");
            Assert.That(stopInputs[0].Group, Is.Not.EqualTo(stopInputs[2].Group), "and the two are distinct");

            Assert.That(stopInputs[1].Handle, Is.EqualTo(stopInputs[0].Handle), "Y's drive watches X's endstop");
            Assert.That(stopInputs[3].Handle, Is.EqualTo(stopInputs[2].Handle), "V's watches U's");
            Assert.That(stopInputs[2].Handle, Is.Not.EqualTo(stopInputs[0].Handle), "which is not X's");

            Assert.That(stopInputs[0].Action, Is.EqualTo(StopAction.Group), "each stops its own set");
            Assert.That(stopInputs[2].Action, Is.EqualTo(StopAction.Group), "and not the whole move");
        });
    }

    /// <summary>On a CoreXYUV, homing X and Y in one move is refused, since both need the X and Y motors</summary>
    /// <remarks>
    /// RepRapFirmware accepts the move, and the first of the two switches stops both motors
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L136-L140">SwitchEndstop::PrimeAxis</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L164-L185">SwitchEndstop::CheckTriggered</see>),
    /// so only one axis is homed. DSF refuses it: each drive carries one switch for DuetCANMaster to stop on, so one of
    /// the two switches would be watched by no drive, and the move could not home both axes in any case
    /// (rrf-differences.md section 2.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public void TwoAxesOfTheSameCouplingCannotBeHomedTogether()
    {
        // G1 H1 X100 Y100 on the same machine. Both need motors 0 and 1, so each drive would have to
        // watch both endstops and one of them would be left watching nothing. The move can never home
        // both in any case: the motors are shared, so the first trigger has to stop them
        ((Move move, Sensors sensors), KinematicsEngine geometry) = CoreXYUV();
        MoveStopInput[] stopInputs = NewStopInputs();

        Assert.Throws<GCodeException>(() => ArmCoreXYUV((move, sensors), geometry, stopInputs, [0, 1]));
    }

    [Test]
    public void AStallEndstopAsksForReducedAcceleration()
    {
        // The driver has to be turning slowly enough to tell a stall from normal load, which is what
        // M201.1 configures
        (Move move, Sensors sensors) = Machine();
        sensors.Endstops[0]!.Type = EndstopType.MotorStallAny;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0]);

        Assert.Multiple(() =>
        {
            Assert.That(armed.ReduceAcceleration, Is.True);
            Assert.That(stopInputs[0].NumSwitches, Is.Not.Zero, "and the move still watches the stall");
        });
    }

    [Test]
    public void AnAxisWithOneSwitchStopsTheWholeDrive()
    {
        // Every motor watches the same switch and none of them has one to run on to, so there is
        // nothing individual about it
        (Move move, Sensors sensors) = Machine(yDrivers: 2, ySwitches: 1);
        MoveStopInput[] stopInputs = NewStopInputs();

        Arm((move, sensors), stopInputs, [1]);

        Assert.That(stopInputs[1].Action, Is.EqualTo(StopAction.Group));
    }

    [Test]
    public void AnAxisWithASwitchPerDriverStopsEachMotorOnItsOwn()
    {
        // What squares a gantry: each motor runs on to the switch beside it. The controller
        // escalates the last of them to stopping the drive, which is where the count lives
        (Move move, Sensors sensors) = Machine(yDrivers: 2, ySwitches: 2);
        MoveStopInput[] stopInputs = NewStopInputs();

        Arm((move, sensors), stopInputs, [1]);

        Assert.That(stopInputs[1].Action, Is.EqualTo(StopAction.Driver));
    }

    [Test]
    public void MotorStallAnyStopsTheDriveAndMotorStallIndividualStopsOneMotor()
    {
        // The whole difference between M574 S3 and S4, and the reason S4 exists: a stall-homed
        // gantry squares itself only if each motor stops where it stalled
        (Move any, Sensors anySensors) = Machine(yDrivers: 2);
        anySensors.Endstops[1]!.Type = EndstopType.MotorStallAny;
        MoveStopInput[] anyInputs = NewStopInputs();
        Arm((any, anySensors), anyInputs, [1]);

        (Move individual, Sensors individualSensors) = Machine(yDrivers: 2);
        individualSensors.Endstops[1]!.Type = EndstopType.MotorStallIndividual;
        MoveStopInput[] individualInputs = NewStopInputs();
        Arm((individual, individualSensors), individualInputs, [1]);

        Assert.Multiple(() =>
        {
            Assert.That(anyInputs[1].Action, Is.EqualTo(StopAction.Group), "S3 stops every motor of the axis");
            Assert.That(individualInputs[1].Action, Is.EqualTo(StopAction.Driver), "S4 stops the one that stalled");
        });
    }

    [Test]
    public void CoupledKinematicsOutranksWhateverTheEndstopWouldHaveDone()
    {
        // RepRapFirmware's GetResult tests stopAll before it tests individualMotors, because the
        // drives are coupled: letting the others run on would drag the head into the switch
        (Move move, Sensors sensors) = Machine(xDrivers: 2);
        sensors.Endstops[0]!.Type = EndstopType.MotorStallIndividual;
        MoveStopInput[] stopInputs = NewStopInputs();

        ArmedMove armed = Arm((move, sensors), stopInputs, [0], kinematics: KinematicsName.CoreXY);

        Assert.Multiple(() =>
        {
            Assert.That(armed.SharesSwitchesAcrossDrives, Is.True);
            Assert.That(stopInputs[0].Action, Is.EqualTo(StopAction.Group), "and not the S4 the endstop asked for");
            Assert.That(stopInputs[1].Action, Is.EqualTo(StopAction.Group), "on every drive of the set");
        });
    }

    [Test]
    public void ADriveThatWatchesNothingHasNoAction()
    {
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        Arm((move, sensors), stopInputs, [0]);

        Assert.That(stopInputs[1].Action, Is.EqualTo(StopAction.None), "an axis the code did not name");
    }

    [Test]
    public void ASwitchEndstopDoesNotAskForReducedAcceleration()
    {
        (Move move, Sensors sensors) = Machine();
        MoveStopInput[] stopInputs = NewStopInputs();

        Assert.That(Arm((move, sensors), stopInputs, [0]).ReduceAcceleration, Is.False);
    }
}
