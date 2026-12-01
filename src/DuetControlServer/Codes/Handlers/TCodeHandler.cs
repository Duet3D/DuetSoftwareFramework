using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Tools;

namespace DuetControlServer.Codes.Handlers;

/// <summary>
/// Class that processes T-codes in the control server
/// </summary>
/// <remarks>
/// A T-code selects the tool that later coordinates are measured to. Nothing here knows how to change
/// a tool - the machine's own <c>tfree</c>, <c>tpre</c> and <c>tpost</c> macros do, and
/// <see cref="ToolManager"/> sequences them
/// </remarks>
/// <param name="toolManager">The tools the machine has, and which one is selected</param>
/// <param name="planner">Holds the restore points T R selects from</param>
/// <param name="jobController">Says whether a code is part of a simulation</param>
/// <param name="model">Object model</param>
internal sealed class TCodeHandler(ToolManager toolManager, Motion.MovePlanner planner, Files.Job.JobController jobController,
                                   Model.ObjectModel model) : ICodeHandler
{
    /// <inheritdoc />
    /// <remarks>
    /// No table: every T code is handled the same way, so there is no number to key on. A T that names
    /// no tool reports the selected one; anything else is a tool change, whose macros must not run
    /// while a queued move still uses the old tool's transform
    /// </remarks>
    public CodeClass? Classify(DuetAPI.Commands.Code code)
        => NamesATool(code) ? CodeClass.FlushAndStandstill : CodeClass.Immediate;

    /// <summary>
    /// Whether a T-code names a tool to change to: by its number, by a T parameter or by a restore point
    /// </summary>
    private static bool NamesATool(DuetAPI.Commands.Code code)
        => code.MajorNumber is not null || code.HasParameter('T') || code.HasParameter('R');

    /// <summary>
    /// Process a T-code that should be interpreted by the control server
    /// </summary>
    /// <param name="code">Code to process</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result of the code if the code completed, else null</returns>
    /// <remarks>
    /// <para>
    /// RepRapFirmware's <c>GCodes::HandleTcode</c>. The tool is the code's number, so <c>T1</c> selects tool 1 and
    /// <c>T-1</c> none; else its T parameter, which is how <c>T{expression}</c> arrives; else the tool restore point R
    /// recorded, so <c>T R1</c> selects the tool a pause recorded. A T with none of these reports which tool is selected.
    /// A tool that does not exist is not an error: the current tool is put down and none is selected.
    /// </para>
    /// <para>
    /// P is a bitmap of which macros to run, as in RepRapFirmware: <c>T1 P0</c> changes the selection
    /// and runs none of them, which is what restores the state after a power failure when the tool is
    /// already in the head
    /// </para>
    /// </remarks>
    public async ValueTask<Message> ProcessAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        // TODO RRF ignores T while M502 runs config.g (runningM502), which needs M502
        int toolNumber;
        if (code.MajorNumber is int number)
        {
            toolNumber = number;
        }
        else if (code.TryGetInt('T', out int fromParameter))
        {
            toolNumber = fromParameter;
        }
        else if (code.HasParameter('R'))
        {
            uint restorePoint = code.GetUInt('R', max: Motion.RestorePoint.NumVisible - 1);
            using (planner.Lock())
            {
                toolNumber = planner.State.RestorePoints[restorePoint].ToolNumber;
            }
        }
        else
        {
            return await ReportSelectedToolAsync(cancellationToken);
        }

        ToolChangeParameters parameters = code.TryGetInt('P', out int flags)
            ? (ToolChangeParameters)flags
            : ToolChangeParameters.All;
        bool simulating = code.IsFromFileChannel && jobController.State.IsSimulating;
        return await toolManager.ChangeToolAsync(code.Channel, toolNumber, parameters, simulating, code, cancellationToken);
    }

    /// <summary>
    /// Say which tool is selected, as a bare T does
    /// </summary>
    private async ValueTask<Message> ReportSelectedToolAsync(CancellationToken cancellationToken)
    {
        using (await model.AccessReadOnlyAsync(cancellationToken))
        {
            int current = model.State.CurrentTool;
            return new Message(MessageType.Success,
                               current >= 0 ? $"Tool {current} is selected" : "No tool is selected");
        }
    }

    /// <summary>
    /// React to an executed T-code before its result is returned
    /// </summary>
    /// <param name="code">Code processed by RepRapFirmware</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result to output</returns>
    public ValueTask CodeExecutedAsync(Commands.Code code, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}
