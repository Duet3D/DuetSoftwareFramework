using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Behaviour.Interpreter;

/// <summary>What a variable may hold</summary>
[TestFixture]
public class VariableTests : BenchFixture
{
    /// <summary>A variable cannot hold an object model reference, so a collection of objects is refused as an object is</summary>
    /// <remarks>
    /// RRF refuses <c>var a = move</c> with the same error, but stores <c>move.axes</c> as references into its object
    /// model, so <c>var.a[0].letter</c> works there (rrf-differences.md section 6.3)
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
