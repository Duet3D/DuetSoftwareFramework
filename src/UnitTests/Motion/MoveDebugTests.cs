using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Motion;
using DuetControlServer.Motion.Native;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// The pieces of the M111 P4 move debug lines
/// </summary>
[TestFixture]
public class MoveDebugTests
{
    private static Move MoveWithAxes(params char[] letters)
    {
        Move move = new();
        foreach (char letter in letters)
        {
            move.Axes.Add(new Axis { Letter = letter });
        }
        return move;
    }

    private static RemoteInputHandle Handle(ushort type, byte major, byte minor)
    {
        RemoteInputHandle handle = new();
        handle.Set((byte)type, major, minor);
        return handle;
    }

    [Test]
    public void ADriveIsNamedByItsAxisLetterOrNumber()
    {
        Move move = MoveWithAxes('X', 'Y');
        Assert.Multiple(() =>
        {
            Assert.That(MoveDebug.DriveName(move, 2, 1), Is.EqualTo("Y"));
            Assert.That(MoveDebug.DriveName(move, 2, 3), Is.EqualTo("drive 3"));
        });
    }

    [Test]
    [SetCulture("de-DE")]
    public void PositionsAreOnePerAxisInTheInvariantCulture()
    {
        Move move = MoveWithAxes('X', 'Y', 'Z');
        Assert.That(MoveDebug.Positions(move, 2, [1.5F, -250F, 9F]), Is.EqualTo("X1.500 Y-250.000"));
    }

    [Test]
    public void StepsAreListedInBrackets()
    {
        Assert.That(MoveDebug.Steps([0, -20000, 7]), Is.EqualTo("[0 -20000 7]"));
    }

    [Test]
    public void AMoveThatWatchesNothingSaysSo()
    {
        Assert.That(MoveDebug.StopInputs(MoveWithAxes('X'), 1, [new MoveStopInput()]), Is.EqualTo("nothing"));
    }

    [Test]
    public void ASharedEndstopNamesItsHandleBoardAndAction()
    {
        MoveStopInput x = new();
        x.SetShared(Handle(RemoteInputHandle.TypeEndstop, 0, 0), 1);
        x.Action = StopAction.Group;
        x.Group = 0;
        MoveStopInput y = new();

        Assert.That(MoveDebug.StopInputs(MoveWithAxes('X', 'Y'), 2, [x, y]),
                    Is.EqualTo("X: endstop 0.0 on board 1 stops Group 0"));
    }

    [Test]
    public void PerDriverSwitchesNameEveryBoard()
    {
        MoveStopInput z = new();
        z.SetPerDriver(Handle(RemoteInputHandle.TypeEndstop, 2, 0), [1, 3]);
        z.Action = StopAction.Driver;

        Assert.That(z.ToString(), Is.EqualTo("endstop 2.0 on board 1+3 stops Driver"));
    }

    [Test]
    public void AStallNamesNoBoard()
    {
        MoveStopInput x = new();
        x.SetStall(Handle(RemoteInputHandle.TypeStallEndstop, 0, 0));
        x.Action = StopAction.All;

        Assert.That(x.ToString(), Is.EqualTo("stall 0.0 stops All"));
    }
}
