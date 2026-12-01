using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// Tests for working out the impulses of an input shaper, against what RepRapFirmware 3.7.0 sent the
/// boards in the regression references (rounded there to four significant figures)
/// </summary>
[TestFixture]
public class InputShaperTests
{
    [Test]
    public void ZvdMatchesTheReference()
    {
        // m593-input-shaping-zvd: M593 P"zvd" F40.5 with the damping at 0.05
        (float[] amplitudes, uint[] delays) = InputShaper.Impulses(InputShapingType.ZVD, 40.5f, 0.05f);
        Assert.Multiple(() =>
        {
            Assert.That(amplitudes, Is.EqualTo(new[] { 0.2908f, 0.4969f, 0.2123f }).Within(1e-4));
            Assert.That(delays, Is.EqualTo(new uint[] { 0, 9271, 18542 }));
        });
    }

    [Test]
    public void Ei3MatchesTheReference()
    {
        // m593-input-shaping-ei3: M593 P"ei3" F40.5 S0.15
        (float[] amplitudes, uint[] delays) = InputShaper.Impulses(InputShapingType.EI3, 40.5f, 0.15f);
        Assert.Multiple(() =>
        {
            Assert.That(amplitudes, Is.EqualTo(new[] { 0.2969f, 0.2871f, 0.2237f, 0.1313f, 0.06104f }).Within(1e-4));
            Assert.That(delays, Is.EqualTo(new uint[] { 0, 11006, 20022, 28588, 37260 }));
        });
    }

    [Test]
    public void ACustomShaperFillsTheLastAmplitudeAndTakesItsDelays()
    {
        // m593-custom-input-shaper: H0.4:0.7 T0.01:0.02, the delays already in step clocks
        (float[] amplitudes, uint[] delays) = InputShaper.Impulses(InputShapingType.Custom, 40.0f, 0.05f, [0.4f, 0.7f], [7500, 15000]);
        Assert.Multiple(() =>
        {
            Assert.That(amplitudes, Is.EqualTo(new[] { 0.4f, 0.7f, -0.1f }).Within(1e-6), "the last makes the sum 1, negative or not");
            Assert.That(delays, Is.EqualTo(new uint[] { 0, 7500, 15000 }));
        });
    }

    [Test]
    public void ACustomShaperWithoutDelaysSpacesThemHalfADampedPeriodApart()
    {
        (_, uint[] delays) = InputShaper.Impulses(InputShapingType.Custom, 40.5f, 0.05f, [0.5f]);
        Assert.That(delays, Is.EqualTo(new uint[] { 0, 9271 }));
    }

    [Test]
    public void NoShapingIsOneUnitImpulse()
    {
        // m593-input-shaping-disable: the boards are sent a single impulse of 1 at 0
        (float[] amplitudes, uint[] delays) = InputShaper.Impulses(InputShapingType.None, 40.0f, 0.05f);
        Assert.Multiple(() =>
        {
            Assert.That(amplitudes, Is.EqualTo(new[] { 1.0f }));
            Assert.That(delays, Is.EqualTo(new uint[] { 0 }));
        });
    }
}
