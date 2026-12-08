using System;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace TestShared;

/// <summary>
/// Marks a test that asserts a deliberate difference from RepRapFirmware, added as the RrfDifference test category
/// so that those tests can be run on their own: <c>scripts/test.py system --rrf-differences</c>
/// </summary>
/// <remarks>
/// Each test it marks is linked from its bullet of src/Documentation/articles/rrf-differences.md, and each C# test
/// linked from there carries it, which tests/scripts/test_rrf_differences.py checks. It goes on a fixture only when
/// every test in the fixture asserts a difference. The remarks of each test it marks say in plain English what
/// RepRapFirmware does, what DSF does instead and why, linking RepRapFirmware's source where that shows it
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class RrfDifferenceAttribute : NUnitAttribute, IApplyToTest
{
    /// <summary>The test category it adds</summary>
    public const string Category = "RrfDifference";

    public void ApplyToTest(Test test) => test.Properties.Add(PropertyNames.Category, Category);
}
