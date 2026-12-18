using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// Marking axes not homed, and whether Z's datum was set by probing, as RepRapFirmware's <c>zDatumSetByProbing</c> records it
/// </summary>
[TestFixture]
public class HomingStateTests
{
    [Test]
    public void TheDatumIsNotSetByProbingUntilAProbeSetsIt()
    {
        HomingState homing = new();
        Assert.That(homing.ZDatumSetByProbing, Is.False);

        homing.ProbeSetZDatum();
        Assert.That(homing.ZDatumSetByProbing, Is.True);
    }

    [Test]
    public void NamingZReplacesTheProbedDatum()
    {
        HomingState homing = new();
        homing.ProbeSetZDatum();

        homing.ZPositionNamed();

        Assert.That(homing.ZDatumSetByProbing, Is.False);
    }

    [Test]
    public void UnhomingZLosesTheProbedDatum()
    {
        HomingState homing = new();
        homing.ProbeSetZDatum();
        Axis z = new() { Letter = 'Z', Homed = true };

        homing.MarkNotHomed(z);

        Assert.Multiple(() =>
        {
            Assert.That(z.Homed, Is.False);
            Assert.That(homing.ZDatumSetByProbing, Is.False);
        });
    }

    [Test]
    public void UnhomingAnotherAxisKeepsTheProbedDatum()
    {
        HomingState homing = new();
        homing.ProbeSetZDatum();
        Axis x = new() { Letter = 'X', Homed = true };

        homing.MarkNotHomed(x);

        Assert.Multiple(() =>
        {
            Assert.That(x.Homed, Is.False);
            Assert.That(homing.ZDatumSetByProbing, Is.True);
        });
    }
}
