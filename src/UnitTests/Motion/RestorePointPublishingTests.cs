using System;
using System.Linq;
using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// The restore points in the object model: <c>state.restorePoints[]</c> and <c>move.motionSystems[0].restorePoints[]</c>
/// </summary>
/// <remarks>RepRapFirmware's RestorePoint object model, which sizes <c>coords</c> by the visible axes</remarks>
[TestFixture]
public class RestorePointPublishingTests
{
    private static (DuetControlServer.Model.ObjectModel Model, MovePlanner Planner) NewPlanner(params char[] axes)
    {
        DuetControlServer.Model.ObjectModel model = new(null!, NullLogger<DuetControlServer.Model.ObjectModel>.Instance,
                                                        Options.Create(new DuetControlServer.Settings()), TimeProvider.System);
        foreach (char letter in axes)
        {
            model.Move.Axes.Add(new Axis { Letter = letter, Visible = true });
        }
        MovePlanner planner = new(null!, null!, model, TimeProvider.System, new DuetControlServer.Utility.DebugFlags(), NullLogger<MovePlanner>.Instance);
        return (model, planner);
    }

#pragma warning disable CS0618
    [Test]
    public void EveryVisiblePointIsPublishedWithRepRapFirmwaresInitialValues()
    {
        (DuetControlServer.Model.ObjectModel model, MovePlanner planner) = NewPlanner('X', 'Y', 'Z');

        planner.PublishRestorePoints();

        foreach (var points in new[] { model.State.RestorePoints, model.Move.MotionSystems[0].RestorePoints })
        {
            Assert.That(points, Has.Count.EqualTo(DuetControlServer.Motion.RestorePoint.NumVisible));
            Assert.That(points.Select(point => (point.Coords.ToArray(), point.FeedRate, point.GCommandNumber, point.ToolNumber,
                                                point.FanPwm, point.ExtruderPos)),
                        Is.All.EqualTo((new float[3], InputChannel.DefaultFeedRate, -1, -1, 0.0f, 0.0f)),
                        "RestorePoint::Init: coordinates 0, DefaultFeedRate, no G command and no tool");
        }
    }

    [Test]
    public void CoordinatesFollowTheVisibleAxes()
    {
        (DuetControlServer.Model.ObjectModel model, MovePlanner planner) = NewPlanner('X', 'Y', 'Z');
        planner.PublishRestorePoints();

        model.Move.Axes.Add(new Axis { Letter = 'U', Visible = true });
        planner.PublishRestorePoints();
        Assert.That(model.Move.MotionSystems[0].RestorePoints.Select(point => point.Coords.Count), Is.All.EqualTo(4),
                    "a new axis adds a coordinate");

        model.Move.Axes[2].Visible = model.Move.Axes[3].Visible = false;
        planner.PublishRestorePoints();
        Assert.That(model.State.RestorePoints.Select(point => point.Coords.Count), Is.All.EqualTo(2),
                    "hiding axes takes their coordinates away");
    }

    [Test]
    public void ASavedPositionIsProjected()
    {
        (DuetControlServer.Model.ObjectModel model, MovePlanner planner) = NewPlanner('X', 'Y');
        planner.State.CurrentUserPosition[0] = 12.0f;
        planner.State.CurrentUserPosition[1] = 7.0f;
        planner.State.SavePosition(DuetControlServer.Motion.RestorePoint.ToolChangeNumber, 2, feedRate: 1800.0f, toolNumber: 3, filePosition: null);

        planner.PublishRestorePoints();

        DuetAPI.ObjectModel.RestorePoint point = model.Move.MotionSystems[0].RestorePoints[DuetControlServer.Motion.RestorePoint.ToolChangeNumber];
        Assert.That((point.Coords.ToArray(), point.FeedRate, point.ToolNumber), Is.EqualTo((new[] { 12.0f, 7.0f }, 1800.0f, 3)));
    }
#pragma warning restore CS0618
}
