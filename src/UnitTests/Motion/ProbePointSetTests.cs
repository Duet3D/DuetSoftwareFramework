using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>The probe points G30 P records, as RepRapFirmware's <c>RandomProbePointSet</c> keeps them</summary>
[TestFixture]
public class ProbePointSetTests
{
    [Test]
    public void OnlyPointsWithAPositionAndAHeightCount()
    {
        ProbePointSet points = new();
        points.SetXy(0, 10, 20);
        points.SetZ(0, 0.3f, false, false);
        points.SetXy(1, 30, 40);

        Assert.That(points.NumberOfProbePoints(), Is.EqualTo(1), "point 1 has no height yet");
        points.SetZ(1, -0.2f, true, false);
        Assert.That(points.NumberOfProbePoints(), Is.EqualTo(2));
    }

    [Test]
    public void TheReportGivesEachHeightTheMeanAndTheDeviation()
    {
        ProbePointSet points = new();
        points.SetXy(0, 10, 20);
        points.SetZ(0, 0.3f, false, false);
        points.SetXy(1, 30, 40);
        points.SetZ(1, -0.2f, false, false);

        Assert.That(points.ReportProbeHeights(2), Is.EqualTo("G32 bed probe heights: 0.300 -0.200, mean 0.050, deviation from mean 0.250"));
    }

    [Test]
    public void AFailedPointIsReportedAndIsNotGood()
    {
        ProbePointSet points = new();
        points.SetXy(0, 10, 20);
        points.SetZ(0, 0.0f, true, true);

        Assert.Multiple(() =>
        {
            Assert.That(points.ReportProbeHeights(1), Does.StartWith("G32 bed probe heights: probing failed,"));
            Assert.That(points.GoodProbePoints(1), Is.False);
        });
    }

    [Test]
    public void ClearingTheHeightsKeepsThePositions()
    {
        ProbePointSet points = new();
        points.SetXy(0, 10, 20);
        points.SetZ(0, 0.3f, false, false);

        points.ClearProbeHeights();

        Assert.Multiple(() =>
        {
            Assert.That(points.NumberOfProbePoints(), Is.Zero);
            Assert.That((points.GetX(0), points.GetY(0)), Is.EqualTo((10.0f, 20.0f)));
        });
    }
}
