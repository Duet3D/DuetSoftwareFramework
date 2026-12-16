using DuetControlServer.Motion;
using NUnit.Framework;

namespace UnitTests.Motion;

/// <summary>
/// How many taps a probe makes at a point and the height error it settles on, as RepRapFirmware's
/// <c>InitialiseTaps</c> and <c>CheckIfMoreTapsNeeded</c> (GCodes6.cpp) decide them
/// </summary>
[TestFixture]
public class ProbeTapsTests
{
    /// <summary>Make one tap that triggered with a height error, and judge it</summary>
    private static bool Tap(ProbeTaps taps, float heightError)
    {
        taps.Tapped();
        taps.Triggered(heightError);
        return taps.CheckIfMoreTapsNeeded();
    }

    [Test]
    public void OneTapIsEnoughWhenOnlyOneIsAllowed()
    {
        ProbeTaps taps = new(maxTaps: 1, tolerance: 0.03f, fastThenSlow: false);

        Assert.That(Tap(taps, 0.2f), Is.False, "nothing to be inconsistent with");
        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.True);
            Assert.That(taps.HeightError, Is.EqualTo(0.2f));
        });
    }

    [Test]
    public void TwoTapsThatAgreeAreAveraged()
    {
        ProbeTaps taps = new(maxTaps: 5, tolerance: 0.03f, fastThenSlow: false);

        Tap(taps, 0.20f);
        Assert.That(taps.AcceptReading, Is.False, "one tap of five is not enough to agree with anything");
        taps.NextTap();
        Tap(taps, 0.22f);

        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.True);
            Assert.That(taps.TapsDone, Is.EqualTo(2));
            Assert.That(taps.HeightError, Is.EqualTo(0.21f).Within(1e-6f));
        });
    }

    [Test]
    public void TapsThatNeverAgreeAreAveragedAndInconsistent()
    {
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.01f, fastThenSlow: false);

        Tap(taps, 0.1f);
        taps.NextTap();
        Tap(taps, 0.2f);
        taps.NextTap();
        bool inconsistent = Tap(taps, 0.4f);

        Assert.Multiple(() =>
        {
            Assert.That(inconsistent, Is.True, "Z probe readings not consistent");
            Assert.That(taps.AcceptReading, Is.True);
            Assert.That(taps.HeightError, Is.EqualTo(0.7f / 3).Within(1e-6f), "the mean of every counted tap");
        });
    }

    [Test]
    public void ZeroToleranceAveragesEveryTapWithoutComplaint()
    {
        ProbeTaps taps = new(maxTaps: 2, tolerance: 0.0f, fastThenSlow: false);

        Tap(taps, 0.1f);
        taps.NextTap();

        Assert.That(Tap(taps, 0.1f), Is.False, "no tolerance means always average, so there is nothing to warn about");
        Assert.That(taps.HeightError, Is.EqualTo(0.1f).Within(1e-6f));
    }

    [Test]
    public void TheFastTapOfFastThenSlowProbingIsNotCounted()
    {
        ProbeTaps taps = new(maxTaps: 1, tolerance: 0.03f, fastThenSlow: true);
        Assert.That(taps.SpeedIndex, Is.Zero, "the first tap is at the fast speed");

        Tap(taps, 5.0f);
        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.False, "the fast tap is followed by a slow one");
            Assert.That(taps.HeightErrorSum, Is.Zero, "and its reading is not accumulated");
            Assert.That(taps.SpeedIndex, Is.EqualTo(1));
        });

        taps.NextTap();
        Tap(taps, 0.3f);
        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.True);
            Assert.That(taps.HeightError, Is.EqualTo(0.3f));
        });
    }

    [Test]
    public void AFailedTapHasNoHeightError()
    {
        ProbeTaps taps = new(maxTaps: 1, tolerance: 0.03f, fastThenSlow: false);
        taps.Tapped();
        taps.Failed();
        taps.CheckIfMoreTapsNeeded();

        Assert.Multiple(() =>
        {
            Assert.That(taps.HadProbingError, Is.True);
            Assert.That(taps.HeightError, Is.Zero);
            Assert.That(taps.AcceptReading, Is.True);
        });
    }

    [Test]
    public void AFailedTapIsRememberedAfterLaterTapsTrigger()
    {
        ProbeTaps taps = new(maxTaps: 2, tolerance: 0.03f, fastThenSlow: false);
        taps.Tapped();
        taps.Failed();
        taps.CheckIfMoreTapsNeeded();
        taps.NextTap();
        Tap(taps, 0.2f);

        Assert.Multiple(() =>
        {
            Assert.That(taps.HadProbingError, Is.False, "the last tap triggered");
            Assert.That(taps.AnyTapFailed, Is.True, "the first did not");
        });
    }

    [Test]
    public void BeforeTheBedIsFoundTheLiftIsMeasuredFromZ0AndDivesAreNotLimited()
    {
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.03f, fastThenSlow: false);
        Tap(taps, 0.3f);

        Assert.Multiple(() =>
        {
            Assert.That(taps.BedFound, Is.False);
            Assert.That(taps.LiftHeight([5.0f, 2.0f], 1.5f), Is.EqualTo(3.8f).Within(1e-6f), "the second dive height above the last tap");
            Assert.That(taps.LowestDive([5.0f, 2.0f], 1.5f), Is.EqualTo(float.NegativeInfinity));
        });
    }

    [Test]
    public void ADatumSetFromATapPutsTheBedAtZ0()
    {
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.03f, fastThenSlow: true);
        Tap(taps, 7.0f);
        taps.DatumSet();

        Assert.Multiple(() =>
        {
            Assert.That(taps.BedFound, Is.True);
            Assert.That(taps.LiftHeight([5.0f, 2.0f], 1.5f), Is.EqualTo(3.5f).Within(1e-6f), "the second dive height above the trigger height");
            Assert.That(taps.LowestDive([5.0f, 2.0f], 1.5f), Is.EqualTo(-0.5f).Within(1e-6f), "the second dive height below the trigger height");
        });
    }

    /// <summary>
    /// Taps that leave the datum alone lift and dive from where it would have put Z0, as taps that set it do from
    /// Z0, whatever the datum says
    /// </summary>
    [Test]
    public void TapsThatFindTheBedWithoutSettingTheDatumMeasureFromWhereItWouldBe()
    {
        const float zero = 13.5f, trigger = 1.5f;
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.03f, fastThenSlow: true);
        Tap(taps, zero);                                    // the fast tap, stopped at zero + trigger
        taps.FoundBed(zero);
        Assert.Multiple(() =>
        {
            Assert.That(taps.LiftHeight([5.0f, 2.0f], trigger), Is.EqualTo(zero + 3.5f).Within(1e-5f), "up by the second dive height");
            Assert.That(taps.LowestDive([5.0f, 2.0f], trigger), Is.EqualTo(zero - 0.5f).Within(1e-5f));
        });

        taps.NextTap();
        Tap(taps, zero + 0.1f);                             // the first slow tap, which counts
        taps.FoundBed(zero + 0.1f);
        Assert.Multiple(() =>
        {
            Assert.That(taps.HeightError, Is.EqualTo(zero + 0.1f).Within(1e-5f), "the reading is still measured from Z0");
            Assert.That(taps.LiftHeight([5.0f, 2.0f], trigger), Is.EqualTo(zero + 3.6f).Within(1e-5f));
        });

        taps.NextTap();
        Tap(taps, zero + 0.11f);                            // agrees with the first slow tap
        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.True);
            Assert.That(taps.LiftHeight([5.0f, 2.0f], trigger), Is.EqualTo(zero + 0.1f + 6.5f).Within(1e-5f),
                        "the first dive height above the trigger height");
        });
    }

    /// <summary>G30 H is taken off the height the taps measure, not off where the probe stopped, so the lifts ignore it</summary>
    [Test]
    public void TheHeightOffsetIsTakenOffTheReadingButNotTheLift()
    {
        const float heightOffset = 2.0f, trigger = 1.0f;
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.01f, fastThenSlow: false, heightOffset);
        Tap(taps, 0.0f);
        taps.DatumSet();
        taps.NextTap();
        Tap(taps, 0.5f);

        Assert.Multiple(() =>
        {
            Assert.That(taps.AcceptReading, Is.False);
            Assert.That(taps.HeightError, Is.EqualTo(0.5f - heightOffset).Within(1e-6f), "the reading has H taken off");
            Assert.That(taps.LiftHeight([5.0f, 1.0f], trigger), Is.EqualTo(0.5f + 1.0f + trigger).Within(1e-6f),
                        "the second dive height above where the probe stopped");
        });
    }

    [Test]
    public void AFailedTapAfterTheBedIsFoundLiftsFromTheBed()
    {
        const float zero = 13.5f;
        ProbeTaps taps = new(maxTaps: 3, tolerance: 0.03f, fastThenSlow: false);
        Tap(taps, zero);
        taps.FoundBed(zero);
        taps.NextTap();
        taps.Tapped();
        taps.Failed();
        taps.CheckIfMoreTapsNeeded();

        Assert.That(taps.LiftHeight([5.0f, 2.0f], 1.5f), Is.EqualTo(zero + 3.5f).Within(1e-5f), "never below where the dive ended");
    }

    [TestCase(true, 5.0f, 2.0f, 0.3f, 6.5f)]
    [TestCase(false, 5.0f, 2.0f, 0.3f, 3.8f)]
    [TestCase(false, 2.0f, 5.0f, 0.3f, 3.5f)]
    public void TheStartingHeightIsMeasuredFromZ0(bool firstTap, float firstDive, float secondDive, float error, float expected)
    {
        Assert.That(ProbeTaps.StartingHeight([firstDive, secondDive], 1.5f, firstTap, error), Is.EqualTo(expected).Within(1e-6f));
    }
}
