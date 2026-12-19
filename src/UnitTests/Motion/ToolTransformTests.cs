using System;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// The step between the coordinates a G-code names and the coordinates the machine is driven to
/// </summary>
/// <remarks>
/// A user coordinate says where the nozzle should be and a machine coordinate says where the head
/// reference point should be, so everything here is about the difference between the two: the tool's
/// offsets, its Z hop while retracted, babystepping, and which axes a letter actually drives
/// </remarks>
[TestFixture]
public class ToolTransformTests
{
    /// <summary>A machine with as many axes as the test needs, named in order from XYZUV</summary>
    private static Move NewMove(int numAxes = 3)
    {
        Move move = new();
        foreach (char letter in "XYZUV"[..numAxes])
        {
            move.Axes.Add(new Axis { Letter = letter, Visible = true });
        }
        return move;
    }

    /// <summary>An interpreter sitting at the given user coordinates</summary>
    private static MovementState At(params float[] position)
    {
        MovementState state = new();
        position.CopyTo(state.CurrentUserPosition, 0);
        return state;
    }

    /// <summary>A tool with the given offsets, and no axis mapping of its own</summary>
    private static Tool NewTool(params float[] offsets)
    {
        Tool tool = new();
        foreach (float offset in offsets)
        {
            tool.Offsets.Add(offset);
        }
        return tool;
    }

    [Test]
    public void WithNoToolTheMachineGoesWhereTheUserSaidPlusBabystep()
    {
        Move move = NewMove();
        move.Axes[2].Babystep = -0.05f;

        float[] coords = new float[3];
        ToolTransform.Apply(null, move, At(10.0f, 20.0f, 5.0f), coords, 3);

        Assert.Multiple(() =>
        {
            Assert.That(coords[0], Is.EqualTo(10.0f));
            Assert.That(coords[1], Is.EqualTo(20.0f));
            Assert.That(coords[2], Is.EqualTo(4.95f).Within(1e-5f));
        });
    }

    [Test]
    public void ReachingACoordinateMovesTheHeadTheOtherWayByTheOffset()
    {
        // The offset is where the nozzle is relative to the head reference point
        Move move = NewMove();
        Tool tool = NewTool(3.0f, -2.0f, 0.5f);

        float[] coords = new float[3];
        ToolTransform.Apply(tool, move, At(10.0f, 20.0f, 5.0f), coords, 3);

        Assert.Multiple(() =>
        {
            Assert.That(coords[0], Is.EqualTo(7.0f));
            Assert.That(coords[1], Is.EqualTo(22.0f));
            Assert.That(coords[2], Is.EqualTo(4.5f));
        });
    }

    [Test]
    public void TheZHopOnlyLiftsWhileTheToolIsRetracted()
    {
        // Which is what makes it a lift rather than a permanent offset
        Move move = NewMove();
        Tool tool = NewTool(0.0f, 0.0f, 0.0f);
        tool.Retraction.ZHop = 0.4f;

        float[] down = new float[3], up = new float[3];
        ToolTransform.Apply(tool, move, At(0.0f, 0.0f, 5.0f), down, 3);
        tool.IsRetracted = true;
        ToolTransform.Apply(tool, move, At(0.0f, 0.0f, 5.0f), up, 3);

        Assert.Multiple(() =>
        {
            Assert.That(down[2], Is.EqualTo(5.0f));
            Assert.That(up[2], Is.EqualTo(5.4f).Within(1e-5f));
        });
    }

    [Test]
    public void OneXWordDrivesEveryAxisTheToolMapsItTo()
    {
        // An IDEX machine, where X drives both carriages
        Move move = NewMove(4);
        Tool tool = NewTool(0.0f, 0.0f, 0.0f, 1.5f);
        tool.Axes.Add([0, 3]);                  // X drives axes 0 and 3

        float[] coords = new float[4];
        ToolTransform.Apply(tool, move, At(10.0f, 20.0f, 5.0f, 99.0f), coords, 4);

        Assert.Multiple(() =>
        {
            Assert.That(coords[0], Is.EqualTo(10.0f), "the axis literally called X");
            Assert.That(coords[3], Is.EqualTo(8.5f), "and U, which reads X's coordinate less its own offset");
        });
    }

    [Test]
    public void AnAxisXIsMappedAwayFromKeepsWhatItHeld()
    {
        // With X mapped to U alone the X slot is not a machine position at all, so writing one would
        // move an axis the tool does not drive
        Move move = NewMove(4);
        Tool tool = NewTool(0.0f, 0.0f, 0.0f, 0.0f);
        tool.Axes.Add([3]);                     // X drives U only

        float[] coords = [-1.0f, -1.0f, -1.0f, -1.0f];
        ToolTransform.Apply(tool, move, At(10.0f, 20.0f, 5.0f), coords, 4);

        Assert.Multiple(() =>
        {
            Assert.That(coords[0], Is.EqualTo(-1.0f), "untouched");
            Assert.That(coords[3], Is.EqualTo(10.0f), "and U took the X coordinate");
        });
    }

    [Test]
    public void AnAxisTheCodeNamedReadsItsOwnCoordinate()
    {
        // What explicitAxes selects: the input axis under a map, not which axes get written
        Move move = NewMove(4);
        Tool tool = NewTool(0.0f, 0.0f, 0.0f, 0.0f);
        tool.Axes.Add([0, 3]);

        float[] mapped = new float[4], named = new float[4];
        MovementState state = At(10.0f, 20.0f, 5.0f, 40.0f);

        ToolTransform.Apply(tool, move, state, mapped, 4);
        ToolTransform.Apply(tool, move, state, named, 4, explicitAxes: 1u << 3);

        Assert.Multiple(() =>
        {
            Assert.That(mapped[3], Is.EqualTo(10.0f), "U follows X through the map");
            Assert.That(named[3], Is.EqualTo(40.0f), "unless the code named U itself");
        });
    }

    [Test]
    public void TheInverseReportsTheMeanOfAMapsAxes()
    {
        // There is no single coordinate to come back to, so the mean is the only defensible answer
        // when the mapped axes disagree
        Move move = NewMove(4);
        Tool tool = NewTool(0.0f, 0.0f, 0.0f, 0.0f);
        tool.Axes.Add([0, 3]);

        float[] coords = [10.0f, 0.0f, 0.0f, 20.0f];
        ToolTransform.Remove(tool, move, coords, 4);

        Assert.That(coords[0], Is.EqualTo(15.0f));
    }

    [Test]
    public void ApplyingAndRemovingATransformGivesBackWhatWasAskedFor()
    {
        Move move = NewMove();
        move.Axes[2].Babystep = -0.05f;
        Tool tool = NewTool(3.0f, -2.0f, 0.5f);
        tool.Retraction.ZHop = 0.4f;
        tool.IsRetracted = true;

        float[] coords = new float[3];
        ToolTransform.Apply(tool, move, At(10.0f, 20.0f, 5.0f), coords, 3);
        ToolTransform.Remove(tool, move, coords, 3);

        Assert.Multiple(() =>
        {
            Assert.That(coords[0], Is.EqualTo(10.0f).Within(1e-4f));
            Assert.That(coords[1], Is.EqualTo(20.0f).Within(1e-4f));
            Assert.That(coords[2], Is.EqualTo(5.0f).Within(1e-4f));
        });
    }

    [Test]
    public void ALetterWithNoToolNamesTheAxisThatCarriesIt()
    {
        Move move = NewMove(4);

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.AxisBitmap(null, move, 'X'), Is.EqualTo(0b0001u));
            Assert.That(ToolTransform.AxisBitmap(null, move, 'Y'), Is.EqualTo(0b0010u));
            Assert.That(ToolTransform.AxisBitmap(null, move, 'U'), Is.EqualTo(0b1000u));
            Assert.That(ToolTransform.AxisBitmap(null, move, 'A'), Is.Zero, "a letter the machine does not have");
        });
    }

    [Test]
    public void ALowerCaseLetterIsAnAxisOfItsOwn()
    {
        // M584 'x0.3 creates an axis distinct from X, so neither letter names the other's axis
        Move move = NewMove(3);
        move.Axes.Add(new Axis { Letter = 'x', Visible = true });

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.AxisBitmap(null, move, 'X'), Is.EqualTo(0b0001u));
            Assert.That(ToolTransform.AxisBitmap(null, move, 'x'), Is.EqualTo(0b1000u));
            Assert.That(ToolTransform.AxisBitmap(null, move, 'y'), Is.Zero, "Y does not answer to y");
        });
    }

    [Test]
    public void ALetterWithAToolNamesWhateverTheToolMapsItTo()
    {
        // Which is what makes a move that reached U through the X map still count as XY movement
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Axes.Add([3]);

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.AxisBitmap(tool, move, 'X'), Is.EqualTo(1u << 3));
            Assert.That(ToolTransform.AxisBitmap(tool, move, 'Y'), Is.EqualTo(1u << 1), "a letter the tool has no map for drives its own axis");
        });
    }

    [Test]
    public void WithNoToolNamingAnAxisPositionsThatAxis()
    {
        Move move = NewMove(4);

        Assert.That(ToolTransform.AxesPositionedBy(null, move, (1u << 0) | (1u << 3)), Is.EqualTo((1u << 0) | (1u << 3)));
    }

    [Test]
    public void NamingXPositionsTheAxesOfTheToolsXMap()
    {
        // With X mapped onto U alone, the axis lettered X is not positioned by an X word
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Axes.Add([3]);

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.AxesPositionedBy(tool, move, 1u << 0), Is.EqualTo(1u << 3), "X positions U");
            Assert.That(ToolTransform.AxesPositionedBy(tool, move, 1u << 1), Is.EqualTo(1u << 1), "Y, which the tool does not map, positions Y");
        });
    }

    [Test]
    public void NamingAnAxisInAMapPositionsThatAxisAlone()
    {
        // An IDEX duplication tool: U named by its own letter leaves X where it is
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Axes.Add([0, 3]);

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.AxesPositionedBy(tool, move, 1u << 3), Is.EqualTo(1u << 3), "U positions U");
            Assert.That(ToolTransform.AxesPositionedBy(tool, move, 1u << 0), Is.EqualTo((1u << 0) | (1u << 3)), "X positions both carriages");
            Assert.That(ToolTransform.AxesPositionedBy(tool, move, 1u << 1), Is.EqualTo(1u << 1), "Y positions neither");
        });
    }

    [TestCase(new[] { 3 }, 0, new int[0], Description = "X mapped onto U alone: X's motor decides no user coordinate")]
    [TestCase(new[] { 3 }, 3, new[] { 0, 3 }, Description = "and U's motor decides X's as well as its own")]
    [TestCase(new[] { 0, 3 }, 0, new[] { 0 }, Description = "X driving X and U")]
    [TestCase(new[] { 0, 3 }, 3, new[] { 0, 3 })]
    [TestCase(new[] { 0, 3 }, 1, new[] { 1 }, Description = "Y, which the tool does not map")]
    [TestCase(new int[0], 0, new[] { 0 }, Description = "an empty X map")]
    public void AUserCoordinateIsReadFromTheAxesOfItsLettersMap(int[] xMap, int machineAxis, int[] readAxes)
    {
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Axes.Add([.. xMap]);

        uint expected = 0;
        foreach (int axis in readAxes)
        {
            expected |= 1u << axis;
        }
        Assert.That(ToolTransform.AxesReadFrom(tool, move, 1u << machineAxis), Is.EqualTo(expected));
    }

    [Test]
    public void WithNoToolEachUserCoordinateIsReadFromItsOwnAxis()
    {
        const uint axes = (1u << 0) | (1u << 3);
        Assert.That(ToolTransform.AxesReadFrom(null, NewMove(4), axes), Is.EqualTo(axes));
    }

    [TestCase(0, 'X')]
    [TestCase(1, 'Y')]
    [TestCase(2, 'Z')]
    public void NamingAnAxisAMapDrivesIsRefusedNamingTheMapsLetter(int which, char mappedBy)
    {
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Number = 2;
        tool.Axes.Add([0]);
        tool.Axes.Add([1]);
        tool.Axes.Add([2]);
        tool.Axes[which] = [3];

        GCodeException? refusal = Assert.Throws<GCodeException>(() => ToolTransform.RefuseMappedAxesNamed(tool, move, 1u << 3));
        Assert.That(refusal!.Message,
            Is.EqualTo($"Axis U is controlled by {mappedBy} while tool 2 is selected. Use {mappedBy} instead, or deselect the tool"));
    }

    [Test]
    public void NamingAnAxisADuplicationMapDrivesIsRefused()
    {
        Move move = NewMove(4);
        Tool tool = NewTool();
        tool.Axes.Add([0, 3]);

        Assert.Throws<GCodeException>(() => ToolTransform.RefuseMappedAxesNamed(tool, move, (1u << 1) | (1u << 3)));
    }

    [Test]
    public void TheFirstNamedMappedAxisIsReported()
    {
        Move move = NewMove(5);
        Tool tool = NewTool();
        tool.Axes.Add([4]);
        tool.Axes.Add([3]);

        GCodeException? refusal = Assert.Throws<GCodeException>(() => ToolTransform.RefuseMappedAxesNamed(tool, move, (1u << 3) | (1u << 4)));
        Assert.That(refusal!.Message, Does.StartWith("Axis U is controlled by Y"));
    }

    [Test]
    public void XYAndZAndAxesNoMapDrivesAreAccepted()
    {
        Move move = NewMove(5);
        Tool tool = NewTool();
        tool.Axes.Add([0, 3]);

        Assert.DoesNotThrow(() => ToolTransform.RefuseMappedAxesNamed(tool, move, 0b10111), "X, Y, Z and V");
    }

    [Test]
    public void WithNoToolOrNoMapNothingIsRefused()
    {
        Move move = NewMove(4);

        Assert.Multiple(() =>
        {
            Assert.DoesNotThrow(() => ToolTransform.RefuseMappedAxesNamed(null, move, 0b1111), "no tool");
            Assert.DoesNotThrow(() => ToolTransform.RefuseMappedAxesNamed(NewTool(), move, 0b1111), "a tool that records no map");
        });
    }

    [Test]
    public void AnOffsetTheToolDoesNotRecordIsZero()
    {
        Tool tool = NewTool(1.0f);

        Assert.Multiple(() =>
        {
            Assert.That(ToolTransform.Offset(tool, 0), Is.EqualTo(1.0f));
            Assert.That(ToolTransform.Offset(tool, 1), Is.Zero, "past the end of the list");
            Assert.That(ToolTransform.Offset(tool, -1), Is.Zero);
            Assert.That(ToolTransform.Offset(null, 0), Is.Zero, "no tool");
        });
    }
}
