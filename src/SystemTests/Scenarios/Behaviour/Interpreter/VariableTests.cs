using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Behaviour.Interpreter;

/// <summary>What a variable may hold</summary>
[TestFixture]
public class VariableTests : BenchFixture
{
    /// <summary>A variable cannot hold an object model reference, so a collection of objects is refused as an object is</summary>
    /// <remarks>
    /// RepRapFirmware refuses a single object such as <c>var a = move</c> with "Cannot assign a value of type
    /// 'object' to a variable", as DSF does, but takes an array of objects such as <c>move.axes</c>, storing each
    /// element as a reference into its live object model, so <c>var.a[0].letter</c> works there
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/ObjectModel/Variable.cpp#L52-L95">Variable::Assign</see>).
    /// A DSF variable holds a copy of a value, not a reference into the object model, so it would hold nothing a
    /// macro could read back; DSF refuses the array as it refuses the object (rrf-differences.md section 6.3)
    /// </remarks>
    [TestCase("var a = move.axes")]
    [TestCase("global a = move.axes")]
    [RrfDifference]
    public async Task AVariableCannotHoldACollectionOfObjects(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError("Cannot assign an array of objects to a variable"));
            Assert.That(await bench.Host.ExecuteCodeAsync("echo exists(global.a)"), Reply.IsSuccess("false"), "no global is created");
        });
    }
}
