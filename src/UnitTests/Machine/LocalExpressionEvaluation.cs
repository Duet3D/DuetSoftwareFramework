using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer;
using DuetControlServer.Codes.Meta;
using DuetControlServer.Codes.Meta.Parsing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DcsModel = DuetControlServer.Model.ObjectModel;
using DcsFilter = DuetControlServer.Model.Filter;

namespace UnitTests.Machine
{
    /// <summary>
    /// Integration tests for the SBC-side expression evaluator wired against a real object model and filter (the
    /// production <see cref="Expressions.ExpressionContext"/>), as opposed to the parser-only tests that use an
    /// in-memory context. These verify the SBC vs. all-fields gating, the live-collection race guard, and # / exists
    /// over real model data
    /// </summary>
    [TestFixture]
    public class LocalExpressionEvaluation
    {
        private sealed class TestLifetime : IHostApplicationLifetime
        {
            public CancellationToken ApplicationStarted => CancellationToken.None;
            public CancellationToken ApplicationStopping => CancellationToken.None;
            public CancellationToken ApplicationStopped => CancellationToken.None;
            public void StopApplication() { }
        }

        private DcsModel _model = null!;
        private DcsFilter _filter = null!;
        private Expressions _expressions = null!;

        [SetUp]
        public void SetUp()
        {
            IOptions<Settings> settings = Options.Create(new Settings());
            _model = new DcsModel(new TestLifetime(), NullLogger<DcsModel>.Instance, settings);
            _filter = new DcsFilter(_model);
            _expressions = new Expressions(_filter, _model, null!);

            // volumes is an SBC-only branch, move is owned by the firmware
            _model.Volumes.Add(new Volume { FreeSpace = 12345 });
            _model.Move.Axes.Add(new Axis { Letter = 'X', MachinePosition = 42.5f });
        }

        private bool TryEval(string expression, bool evaluateAllFields, out object? value)
        {
            IExpressionEvaluationContext context = new Expressions.ExpressionContext(_expressions, () => null, 0, _filter, evaluateAllFields);
            using (_model.AccessReadOnly())
            {
                return MetaExpressionParser.TryEvaluate(expression, context, out value);
            }
        }

        [Test]
        public void SbcScalarResolvesLocally()
        {
            Assert.That(TryEval("volumes[0].freeSpace", false, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(12345L));
        }

        [Test]
        public void ObsoleteFieldIsRecorded()
        {
            Expressions.ExpressionContext context = new(_expressions, () => null, 0, _filter, true);
            using (_model.AccessReadOnly())
            {
                Assert.That(MetaExpressionParser.TryEvaluate("move.axes[0].machinePosition + 1", context, out _), Is.True);
                Assert.That(context.ObsoleteFields, Is.Empty);

                Assert.That(MetaExpressionParser.TryEvaluate("move.printingAcceleration > 0", context, out _), Is.True);
                Assert.That(context.ObsoleteFields, Is.EqualTo(new[] { "move.printingAcceleration" }));
            }
        }

        [Test]
        public void SbcScalarInComparisonResolvesLocally()
        {
            Assert.That(TryEval("volumes[0].freeSpace > 1000", false, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(true));
        }

        [Test]
        public void NonSbcScalarForwardsInDefaultMode()
        {
            Assert.That(TryEval("move.axes[0].machinePosition", false, out _), Is.False);
        }

        [Test]
        public void NonSbcScalarResolvesWhenEvaluatingAllFields()
        {
            Assert.That(TryEval("move.axes[0].machinePosition", true, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(42.5f));
        }

        [Test]
        public async Task StringEnumIsSubstitutedByItsJsonName()
        {
            _model.Network.Interfaces.Add(new NetworkInterface { Type = NetworkInterfaceType.Ethernet });
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, "network.interfaces[0].type", true, false), Is.EqualTo("\"ethernet\""));
        }

        [Test]
        public async Task IndexedSbcFieldIsSubstituted()
        {
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, "volumes[0].freeSpace", true, false), Is.EqualTo("12345"));
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, "1 + volumes[ 0 ].freeSpace", true, false), Is.EqualTo("1 +12345"));
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, "{[1] volumes[ 0 ].freeSpace}", true, false), Is.EqualTo("{[1] volumes[ 0 ].freeSpace}"));
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, "move.axes[ 0 ][1].foo", true, false), Is.EqualTo("move.axes[ 0 ][1].foo"));
        }

        [Test]
        public async Task LongTokensAreProcessedInLinearTime()
        {
            string longFunction = new string('a', 300000) + "(1)";
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, longFunction, true, false), Is.EqualTo(longFunction));

            string longIndexChain = "x" + string.Concat(Enumerable.Repeat("[1]", 100000));
            Assert.That(await _expressions.EvaluateExpressionToStringAsync(null!, longIndexChain, true, false), Is.EqualTo(longIndexChain));

            DuetControlServer.Commands.Code code = (DuetControlServer.Commands.Code)RuntimeHelpers.GetUninitializedObject(typeof(DuetControlServer.Commands.Code));
            code.Keyword = KeywordType.Set;
            string longString = '"' + new string('a', 300000) + '"';
            code.KeywordArgument = "global.foo = " + longString;
            Assert.That(await _expressions.EvaluateAsync(code, false), Is.EqualTo(longString));
        }

        [Test]
        public void LiveCollectionForwardsToAvoidRace()
        {
            // The whole collection is a live reference mutated by the SPI task, so it must not be handed out
            Assert.That(TryEval("volumes", false, out _), Is.False);
        }

        [Test]
        public void LengthOfSbcCollectionResolvesLocally()
        {
            Assert.That(TryEval("#volumes", false, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(1));
        }

        [Test]
        public void ExistsOnSbcPath()
        {
            Assert.That(TryEval("exists(volumes[0].freeSpace)", false, out object? present), Is.True);
            Assert.That(present, Is.EqualTo(true));

            Assert.That(TryEval("exists(volumes[9])", false, out object? missing), Is.True);
            Assert.That(missing, Is.EqualTo(false));
        }

        [Test]
        public void ExistsOnNonSbcPathForwardsInDefaultMode()
        {
            Assert.That(TryEval("exists(move.axes[0])", false, out _), Is.False);
        }

        [Test]
        public void ExistsOnNonSbcPathResolvesWhenEvaluatingAllFields()
        {
            Assert.That(TryEval("exists(move.axes[0])", true, out object? value), Is.True);
            Assert.That(value, Is.EqualTo(true));
        }

        [Test]
        public void SbcPathsAreDetected()
        {
            Assert.That(_expressions.IsSbcExpression("volumes", false), Is.True);
            Assert.That(_expressions.IsSbcExpression("volumes[0].freeSpace", false), Is.True);
            Assert.That(_expressions.IsSbcExpression("messages", false), Is.True);
            Assert.That(_expressions.IsSbcExpression("directories.system", false), Is.True);

            // Case-insensitive since the object model is addressed in camelCase
            Assert.That(_expressions.IsSbcExpression("Directories.Web", false), Is.True);

            // Special variables are always resolved locally
            Assert.That(_expressions.IsSbcExpression("iterations", false), Is.True);
            Assert.That(_expressions.IsSbcExpression("line", false), Is.True);
        }

        [Test]
        public void NonSbcPathsAreNotDetected()
        {
            Assert.That(_expressions.IsSbcExpression("move.axes[0].machinePosition", false), Is.False);
            Assert.That(_expressions.IsSbcExpression("heat.heaters[0].current", false), Is.False);
            Assert.That(_expressions.IsSbcExpression("directories.filaments", false), Is.False);
            Assert.That(_expressions.IsSbcExpression("state", false), Is.False);
        }

        [Test]
        public void UnknownPathsAreNotSbcExpressions()
        {
            Assert.That(_expressions.IsSbcExpression("foo", false), Is.False);
            Assert.That(_expressions.IsSbcExpression("move.foo.bar", false), Is.False);
            Assert.That(_expressions.IsSbcExpression(string.Empty, false), Is.False);
            Assert.That(_expressions.IsSbcExpression("move..axes", false), Is.False);

            // No custom functions are registered without plugins
            Assert.That(_expressions.IsSbcExpression("foo", true), Is.False);
        }
    }
}
