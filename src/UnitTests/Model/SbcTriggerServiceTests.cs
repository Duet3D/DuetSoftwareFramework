using DuetAPI.ObjectModel;
using DuetControlServer.Model;
using NUnit.Framework;

namespace UnitTests.Model;

/// <summary>When an expression trigger's R condition lets it fire</summary>
[TestFixture]
public class SbcTriggerServiceTests
{
    private static readonly MachineStatus[] Statuses = System.Enum.GetValues<MachineStatus>();

    [TestCaseSource(nameof(Statuses))]
    public void ADisabledTriggerNeverFires(MachineStatus status)
        => Assert.That(SbcTriggerService.ConditionAllows(SbcTriggerService.TriggerCondition.Disabled, status), Is.False);

    [TestCaseSource(nameof(Statuses))]
    public void AnAlwaysTriggerFiresWhateverTheMachineIsDoing(MachineStatus status)
        => Assert.That(SbcTriggerService.ConditionAllows(SbcTriggerService.TriggerCondition.Always, status), Is.True);

    [TestCase(MachineStatus.Processing, true)]
    [TestCase(MachineStatus.Paused, true)]
    [TestCase(MachineStatus.Idle, false)]
    public void APrintingConditionFollowsTheJob(MachineStatus status, bool printing)
        => Assert.Multiple(() =>
        {
            Assert.That(SbcTriggerService.ConditionAllows(SbcTriggerService.TriggerCondition.WhilePrinting, status), Is.EqualTo(printing));
            Assert.That(SbcTriggerService.ConditionAllows(SbcTriggerService.TriggerCondition.WhileNotPrinting, status), Is.EqualTo(!printing));
        });
}
