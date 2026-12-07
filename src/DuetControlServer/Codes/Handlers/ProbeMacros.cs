using DuetAPI.ObjectModel;
using DuetControlServer.Files;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// Running the macros that deploy and retract a Z probe
/// </summary>
/// <remarks>RepRapFirmware's <c>GCodes::DeployZProbe</c> and <c>GCodes::RetractZProbe</c> (GCodes3.cpp)</remarks>
internal static class ProbeMacros
{
    /// <summary>Base name of the macro that lowers a Z probe into place</summary>
    public const string Deploy = "deployprobe";

    /// <summary>Base name of the macro that lifts a Z probe out of the way</summary>
    public const string Retract = "retractprobe";

    /// <summary>
    /// Run a probe's deploy or retract macro, unless the probe has none to move or M401 has deployed it
    /// </summary>
    /// <param name="model">Object model</param>
    /// <param name="macroRunner">Macro runner</param>
    /// <param name="code">The code that asked for it</param>
    /// <param name="probeNumber">Probe number</param>
    /// <param name="macro"><see cref="Deploy"/> or <see cref="Retract"/></param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>An awaitable task</returns>
    /// <remarks>
    /// The probe's own numbered macro is run if there is one, otherwise the unnumbered one with the probe
    /// number in its K parameter. A probe deployed by M401 stays down until M402, which clears
    /// <c>deployedByUser</c> before it calls this
    /// </remarks>
    public static async ValueTask RunAsync(Model.ObjectModel model, MacroRunner macroRunner, Commands.Code code,
                                           int probeNumber, string macro, CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            Probe? probe = probeNumber < model.Sensors.Probes.Count ? model.Sensors.Probes[probeNumber] : null;
            if (probe is null || probe.Type == ProbeType.None || probe.DeployedByUser)
            {
                return;
            }
        }

        if (!await macroRunner.TryRunAsync(code.Channel, $"{macro}{probeNumber}.g", code, cancellationToken: cancellationToken))
        {
            await macroRunner.TryRunAsync(code.Channel, $"{macro}.g", code,
                                          parameters: new Dictionary<string, object?> { ["K"] = probeNumber },
                                          cancellationToken: cancellationToken);
        }
    }
}
