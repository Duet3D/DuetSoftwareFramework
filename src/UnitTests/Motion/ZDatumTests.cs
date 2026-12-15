using DuetAPI.ObjectModel;
using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// Whether Z's datum was set by probing, as RepRapFirmware's <c>zDatumSetByProbing</c> records it
/// </summary>
[TestFixture]
public class ZDatumTests
{
    [Test]
    public void TheDatumIsNotSetByProbingUntilAProbeSetsIt()
    {
        ZDatum datum = new();
        Assert.That(datum.SetByProbing, Is.False);

        datum.SetByProbe();
        Assert.That(datum.SetByProbing, Is.True);
    }

    [Test]
    public void NamingZReplacesTheProbedDatum()
    {
        ZDatum datum = new();
        datum.SetByProbe();

        datum.Named();

        Assert.That(datum.SetByProbing, Is.False);
    }

    [Test]
    public void UnhomingZLosesTheProbedDatum()
    {
        ZDatum datum = new();
        datum.SetByProbe();
        Axis z = new() { Letter = 'Z', Homed = true };

        datum.MarkNotHomed(z);

        Assert.Multiple(() =>
        {
            Assert.That(z.Homed, Is.False);
            Assert.That(datum.SetByProbing, Is.False);
        });
    }

    [Test]
    public void UnhomingAnotherAxisKeepsTheProbedDatum()
    {
        ZDatum datum = new();
        datum.SetByProbe();
        Axis x = new() { Letter = 'X', Homed = true };

        datum.MarkNotHomed(x);

        Assert.Multiple(() =>
        {
            Assert.That(x.Homed, Is.False);
            Assert.That(datum.SetByProbing, Is.True);
        });
    }
}
