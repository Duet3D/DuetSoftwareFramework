using DuetControlServer.Motion;
using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace UnitTests.Motion;

/// <summary>
/// Tests for the bed height map
/// </summary>
/// <remarks>
/// The file is RepRapFirmware's own <c>heightmap.csv</c>, so a map RepRapFirmware wrote has to load
/// here as the same map. That is what most of these check
/// </remarks>
[TestFixture]
public class HeightMapTests
{
    /// <summary>A three by three map with one point left unprobed</summary>
    private const string SampleMap = """
        RepRapFirmware height map file v2 generated at 2026-01-01 12:00, min error -0.100, max error 0.200, mean 0.050, deviation 0.100
        axis0,axis1,min0,max0,min1,max1,radius,spacing0,spacing1,num0,num1
        X,Y,0.00,20.00,0.00,20.00,-1.00,10.00,10.00,3,3
          0.000,  0.100,  0.200
          0.100,  0.150,  0.200
         -0.100,      0,  0.000
        """;

    private static HeightMap Read(string text)
    {
        Assert.That(HeightMap.TryRead(new StringReader(text), out HeightMap? map, out string? error), Is.True, error);
        return map!;
    }

    [Test]
    public void AMapReadsBackTheGridItWasMeasuredOver()
    {
        HeightMap map = Read(SampleMap);
        Assert.Multiple(() =>
        {
            Assert.That(map.Axes, Is.EqualTo(new[] { 'X', 'Y' }));
            Assert.That(map.Mins, Is.EqualTo(new[] { 0.0f, 0.0f }));
            Assert.That(map.Maxs, Is.EqualTo(new[] { 20.0f, 20.0f }));
            Assert.That(map.Spacings, Is.EqualTo(new[] { 10.0f, 10.0f }));
            Assert.That(map.Nums, Is.EqualTo(new[] { 3, 3 }));
            Assert.That(map.IsValid, Is.True);
        });
    }

    [Test]
    public void AnUnprobedPointIsNotAMeasurementOfZero()
    {
        // RepRapFirmware writes a bare 0 where it did not probe and 0.000 where it measured zero.
        // Losing that distinction would put a fabricated point into the statistics and make a partly
        // probed bed look flatter than it is
        HeightMap map = Read(SampleMap);
        Assert.That(map.MeasuredPoints, Is.EqualTo(8), "one of the nine points was never probed");
    }

    [Test]
    public void AMapSurvivesBeingWrittenAndReadBack()
    {
        HeightMap map = Read(SampleMap);
        StringWriter writer = new();
        map.Write(writer, new DateTime(2026, 1, 1, 12, 0, 0));

        HeightMap reloaded = Read(writer.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Nums, Is.EqualTo(map.Nums));
            Assert.That(reloaded.MeasuredPoints, Is.EqualTo(map.MeasuredPoints), "the unprobed point stays unprobed");
            Assert.That(reloaded.GetInterpolatedHeightError(5.0f, 5.0f),
                        Is.EqualTo(map.GetInterpolatedHeightError(5.0f, 5.0f)).Within(1e-4f));
        });
    }

    [Test]
    public void ThePointsThemselvesComeBackExactly()
    {
        // A grid point is a measurement, so interpolating at one has to return it rather than
        // something a rounding away from it
        HeightMap map = Read(SampleMap);
        Assert.Multiple(() =>
        {
            Assert.That(map.GetInterpolatedHeightError(0.0f, 0.0f), Is.EqualTo(0.0f).Within(1e-4f));
            Assert.That(map.GetInterpolatedHeightError(10.0f, 0.0f), Is.EqualTo(0.1f).Within(1e-4f));
            Assert.That(map.GetInterpolatedHeightError(0.0f, 10.0f), Is.EqualTo(0.1f).Within(1e-4f));
        });
    }

    [Test]
    public void BetweenPointsTheHeightIsInterpolated()
    {
        // Half way between (0,0) at 0.000 and (10,0) at 0.100, along a row that is flat in the other
        // direction, so the answer is the average of the two
        HeightMap map = Read(SampleMap);
        Assert.That(map.GetInterpolatedHeightError(5.0f, 0.0f), Is.EqualTo(0.05f).Within(1e-4f));
    }

    [Test]
    public void OutsideTheGridTheEdgeIsUsedRatherThanAnExtrapolation()
    {
        // A bed is measured where it can be probed. Extrapolating past the last point would move the
        // nozzle on evidence that was never collected, so RepRapFirmware clamps and so does this
        HeightMap map = Read(SampleMap);
        Assert.That(map.GetInterpolatedHeightError(-50.0f, -50.0f),
                    Is.EqualTo(map.GetInterpolatedHeightError(0.0f, 0.0f)).Within(1e-4f));
    }

    [Test]
    public void AFileFromAnotherFirmwareIsRefusedRatherThanMisread()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HeightMap.TryRead(new StringReader("something else\n"), out _, out string? header), Is.False);
            Assert.That(header, Does.Contain("header"));

            string badLabels = SampleMap.Replace("axis0,axis1,min0", "nonsense,axis1,min0");
            Assert.That(HeightMap.TryRead(new StringReader(badLabels), out _, out string? labels), Is.False);
            Assert.That(labels, Does.Contain("label"));
        });
    }

    /// <summary>A flat map with the given number of points along each axis, 10mm apart</summary>
    private static string FlatMap(int num0, int num1)
    {
        StringBuilder text = new();
        text.AppendLine(HeightMap.FileComment);
        text.AppendLine("axis0,axis1,min0,max0,min1,max1,radius,spacing0,spacing1,num0,num1");
        text.AppendLine($"X,Y,0.00,{(num0 - 1) * 10}.00,0.00,{(num1 - 1) * 10}.00,-1.00,10.00,10.00,{num0},{num1}");
        for (int row = 0; row < num1; row++)
        {
            text.AppendLine(string.Join(",", Enumerable.Repeat("  0.000", num0)));
        }
        return text.ToString();
    }

    [Test]
    public void AMapOfTheLargestGridLoads()
    {
        HeightMap map = Read(FlatMap(41, 41));
        Assert.That(map.Nums, Is.EqualTo(new[] { 41, 41 }));
    }

    [TestCase(42, 40, Description = "more than 41 points along the first axis")]
    [TestCase(41, 42, Description = "more than 41 x 41 points")]
    public void AMapOfAGridTooLargeToDefineIsRefused(int num0, int num1)
    {
        Assert.That(HeightMap.TryRead(new StringReader(FlatMap(num0, num1)), out _, out string? error), Is.False);
        Assert.That(error, Is.EqualTo("invalid grid"));
    }

    [Test]
    public void AMapWrittenByAnOlderFirmwareStillLoads()
    {
        // The label line says which layout follows. A map saved by RepRapFirmware 3.2 is still a
        // valid map, and refusing it would lose a bed the user had already measured
        const string oldMap = """
            RepRapFirmware height map file v2 generated at 2026-01-01 12:00
            xmin,xmax,ymin,ymax,radius,xspacing,yspacing,xnum,ynum
            0.00,20.00,0.00,20.00,-1.00,10.00,10.00,3,3
              0.000,  0.100,  0.200
              0.100,  0.150,  0.200
             -0.100,  0.000,  0.000
            """;

        HeightMap map = Read(oldMap);
        Assert.Multiple(() =>
        {
            Assert.That(map.Axes, Is.EqualTo(new[] { 'X', 'Y' }), "an unnamed grid is XY");
            Assert.That(map.Nums, Is.EqualTo(new[] { 3, 3 }));
            Assert.That(map.GetInterpolatedHeightError(10.0f, 0.0f), Is.EqualTo(0.1f).Within(1e-4f));
        });
    }

    [Test]
    public void TheStatisticsDescribeOnlyThePointsThatWereProbed()
    {
        HeightMap map = Read(SampleMap);
        (float mean, float deviation, float minError, float maxError) = map.GetStatistics();
        Assert.Multiple(() =>
        {
            Assert.That(minError, Is.EqualTo(-0.1f).Within(1e-4f));
            Assert.That(maxError, Is.EqualTo(0.2f).Within(1e-4f));
            Assert.That(mean, Is.EqualTo(0.08125f).Within(1e-4f), "the mean of the eight probed points");
            Assert.That(deviation, Is.GreaterThan(0.0f));
        });
    }

    [Test]
    public void AGridBecomesTheRightNumberOfPoints()
    {
        // The point count is derived from the range and spacing rather than given, so a grid that
        // does not divide evenly still has to come out with the points that fit inside it
        HeightMap map = HeightMap.Over(['X', 'Y'], [0.0f, 0.0f], [20.0f, 25.0f], [10.0f, 10.0f], -1.0f);
        Assert.Multiple(() =>
        {
            Assert.That(map.Nums, Is.EqualTo(new[] { 3, 3 }), "25mm at 10mm spacing fits three points");
            Assert.That(map.IsValid, Is.True);
            Assert.That(map.MeasuredPoints, Is.Zero, "a fresh grid has been probed nowhere");
        });
    }

    [Test]
    public void TheCornersOfACircularBedAreNotProbed()
    {
        // A round bed is described as a rectangle and a radius. The corners of that rectangle are off
        // the bed, so probing there would drive the nozzle at nothing
        HeightMap map = HeightMap.Over(['X', 'Y'], [-100.0f, -100.0f], [100.0f, 100.0f], [100.0f, 100.0f], 100.0f);
        Assert.Multiple(() =>
        {
            Assert.That(map.CanProbePoint(1, 1), Is.True, "the centre");
            Assert.That(map.CanProbePoint(0, 0), Is.False, "a corner is outside the radius");
            Assert.That(map.CanProbePoint(0, 1), Is.False, "and so is a point exactly on it");
        });
    }

    [Test]
    public void EveryPointOfARectangularGridCanBeProbed()
    {
        HeightMap map = HeightMap.Over(['X', 'Y'], [0.0f, 0.0f], [20.0f, 20.0f], [10.0f, 10.0f], -1.0f);
        Assert.That(map.CanProbePoint(0, 0), Is.True);
        Assert.That(map.CanProbePoint(2, 2), Is.True);
    }

    [Test]
    public void UnprobedPointsAreFilledInFromTheOnesThatWereProbed()
    {
        // The interpolation reads all four corners of whichever cell a move lands in, so an unprobed
        // corner would drag the correction towards zero right where the bed is furthest from flat
        HeightMap map = HeightMap.Over(['X', 'Y'], [0.0f, 0.0f], [20.0f, 20.0f], [10.0f, 10.0f], -1.0f);

        // A bed tilted along X: height is 0.01 per mm, so 0.0, 0.1, 0.2 across each row
        for (int y = 0; y < 3; y++)
        {
            for (int x = 0; x < 3; x++)
            {
                if (x == 2 && y == 2)
                {
                    continue;                   // leave one corner unprobed
                }
                map.SetHeight(x, y, x * 0.1f);
            }
        }

        map.ExtrapolateMissing();
        Assert.Multiple(() =>
        {
            Assert.That(map.MeasuredPoints, Is.EqualTo(8), "extrapolating does not claim a point was probed");
            Assert.That(map.GetInterpolatedHeightError(20.0f, 20.0f), Is.EqualTo(0.2f).Within(1e-2f),
                        "the missing corner sits on the plane the rest of the bed describes");
        });
    }

    [Test]
    public void AMeasuredMapCanBeWrittenAndReloaded()
    {
        HeightMap map = HeightMap.Over(['X', 'Y'], [0.0f, 0.0f], [20.0f, 20.0f], [10.0f, 10.0f], -1.0f);
        map.SetHeight(0, 0, 0.05f);
        map.SetHeight(2, 2, -0.05f);

        StringWriter writer = new();
        map.Write(writer, new DateTime(2026, 1, 1, 12, 0, 0));

        HeightMap reloaded = Read(writer.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Nums, Is.EqualTo(new[] { 3, 3 }));
            Assert.That(reloaded.MeasuredPoints, Is.EqualTo(2), "only the two points that were set");
            Assert.That(reloaded.GetInterpolatedHeightError(0.0f, 0.0f), Is.EqualTo(0.05f).Within(1e-4f));
        });
    }
}
