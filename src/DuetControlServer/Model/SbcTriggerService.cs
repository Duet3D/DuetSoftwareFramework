using DuetAPI;
using DuetAPI.Commands;
using DuetAPI.ObjectModel;
using DuetControlServer.Codes;
using DuetControlServer.Link;
using DuetControlServer.Utility;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DuetControlServer.Model;

/// <summary>
/// Singleton hosted service that tracks and evaluates M581.1 expression-based triggers
/// whose expressions reference SBC object model fields (which RRF cannot evaluate)
/// </summary>
/// <param name="codeFactory">Factory to create code instances</param>
/// <param name="eventLogger">Event logger</param>
/// <param name="expressions">Expression evaluator</param>
/// <param name="jobProcessor">Job processor</param>
/// <param name="linkInterface">Link interface</param>
/// <param name="model">Object model</param>
/// <param name="observer">Object model observer</param>
/// <param name="logger">Logger</param>
public sealed class SbcTriggerService(
    CodeFactory codeFactory,
    EventLogger eventLogger,
    Codes.Meta.Expressions expressions,
    Files.JobProcessor jobProcessor,
    LinkInterface linkInterface,
    ObjectModel model,
    Observer observer,
    ILogger<SbcTriggerService> logger) : BackgroundService
{
    private sealed class TriggerState
    {
        public required string Expression { get; init; }
        public required string[] WatchedPaths { get; init; }
        public int Condition { get; init; }
        public bool EmergencyStop { get; init; }
        public bool LastResult { get; set; }
    }

    /// <summary>
    /// Builds a dot-notation path string from an observer path array (uses property names and collection names).
    /// </summary>
    private static string BuildObservedPath(object[] path)
    {
        return string.Join('.', path.Select(static e => e switch
        {
            string s => s,
            ItemPathNode node => node.Name,
            _ => string.Empty
        }).Where(static s => s.Length > 0));
    }

    /// <summary>
    /// Returns true when the observer-reported path is related to at least one of the watched expression paths.
    /// </summary>
    private static bool IsPathRelevant(object[] changedPath, string[] watchedPaths)
    {
        if (watchedPaths.Length == 0)
        {
            return false;
        }

        string observed = BuildObservedPath(changedPath);
        if (observed.Length == 0)
        {
            return false;
        }

        foreach (string watched in watchedPaths)
        {
            if (string.Equals(observed, watched, StringComparison.OrdinalIgnoreCase) ||
                observed.StartsWith(watched + '.', StringComparison.OrdinalIgnoreCase) ||
                watched.StartsWith(observed + '.', StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private readonly Dictionary<int, TriggerState> _triggers = [];
    private readonly AsyncAutoResetEvent _signal = new(false);

    /// <summary>
    /// Subscribes to OM change notifications when started
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        observer.OnPropertyPathChanged += OnObservedPropertyChanged;
        return base.StartAsync(cancellationToken);
    }

    /// <summary>
    /// Unsubscribes from OM change notifications when stopped
    /// </summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        observer.OnPropertyPathChanged -= OnObservedPropertyChanged;
        return base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Register, update, or remove an SBC expression trigger from an M581.1 code.
    /// Returns null if the trigger is deleted or the expression contains no SBC fields (so RRF can handle M581.1 itself),
    /// or a <see cref="Message"/> when the request was fully handled by this service.
    /// </summary>
    /// <param name="code">M581.1 code with T, P, and optional R and K parameters</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result message, or null to pass the code on to RRF</returns>
    public async Task<Message?> ConfigureAsync(Commands.Code code, CancellationToken cancellationToken)
    {
        if (!code.TryGetInt('T', out int triggerNumber) || triggerNumber < 0 || triggerNumber >= 32)
        {
            return new Message(MessageType.Error, "T parameter must be between 0 and 31");
        }

        if (!code.TryGetParameter('P', out CodeParameter? pParam))
        {
            return new Message(MessageType.Error, "P parameter (expression) is required");
        }

        // P-1 (integer) means delete/clear the trigger. RRF clears its slot too, which also resets the action
        if (pParam.Type == typeof(int) && (int)pParam == -1)
        {
            lock (_triggers)
            {
                _triggers.Remove(triggerNumber);
            }
            return null;
        }

        if (pParam.Type != typeof(string))
        {
            return new Message(MessageType.Error, "P parameter must be a quoted expression string");
        }
        string triggerExpression = (string)pParam!;

        if (!expressions.ContainsSbcFields(triggerExpression))
        {
            // No SBC fields — let RRF handle M581.1 natively
            return null;
        }

        bool hasAction = code.TryGetInt('K', out int action);
        if (hasAction && action is < 0 or > 4)
        {
            return new Message(MessageType.Error, "K parameter must be between 0 and 4");
        }

        int condition = code.TryGetInt('R', out int rParam) ? rParam : 0;

        // Clear any existing pin-based RRF trigger for this slot to avoid duplicate firing
        await ExecuteInternalM581Async(code, [new('T', triggerNumber), new('P', -1)], cancellationToken);

        // Evaluate the expression immediately to seed LastResult, so that a true expression
        // at registration time does not cause a spurious trigger on the first OM change.
        // Like in RRF, a trigger whose expression cannot be evaluated is cleared and the code fails
        bool initialResult;
        try
        {
            Commands.Code evalCode = codeFactory.Create();
            evalCode.Channel = CodeChannel.Trigger;
            object? evalResult = await expressions.EvaluateExpressionToValueAsync(evalCode, triggerExpression, false, cancellationToken);
            initialResult = evalResult is bool b && b;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lock (_triggers)
            {
                _triggers.Remove(triggerNumber);
            }
            return new Message(MessageType.Error, e.Message);
        }

        // RRF performs the action of the slot when M582 fires it, but P-1 has reset that to the default
        if (hasAction)
        {
            await ExecuteInternalM581Async(code, [new('T', triggerNumber), new('K', action)], cancellationToken);
        }

        string[] watchedPaths = [.. expressions.ExtractFieldPaths(triggerExpression)];
        lock (_triggers)
        {
            _triggers[triggerNumber] = new TriggerState
            {
                Expression = triggerExpression,
                WatchedPaths = watchedPaths,
                Condition = condition,
                EmergencyStop = hasAction ? action == 0 : triggerNumber == 0,
                LastResult = initialResult
            };
        }

        logger.LogInformation("Registered SBC trigger {Number} with expression '{Expression}' (condition {Condition})", triggerNumber, triggerExpression, condition);
        return new Message();
    }

    /// <summary>
    /// Execute an internal M581 on the channel and stack level of the M581.1 being configured
    /// </summary>
    /// <param name="code">M581.1 code being configured</param>
    /// <param name="parameters">M581 parameters</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Code result</returns>
    private Task<Message?> ExecuteInternalM581Async(Commands.Code code, List<CodeParameter> parameters, CancellationToken cancellationToken)
    {
        Commands.Code m581 = codeFactory.Create();
        m581.Flags = CodeFlags.IsInternallyProcessed | (code.Flags & CodeFlags.IsFromMacro);
        m581.Channel = code.Channel;
        m581.File = code.File;
        m581.Type = CodeType.MCode;
        m581.MajorNumber = 581;
        m581.Parameters = parameters;
        return m581.ExecuteAsync(cancellationToken);
    }

    /// <summary>
    /// Remove a DSF-managed trigger, if one is registered for the given slot.
    /// Called when plain M581 (re)configures or deletes a trigger so RRF takes back ownership.
    /// </summary>
    /// <param name="triggerNumber">Trigger number (0–31)</param>
    public void Remove(int triggerNumber)
    {
        lock (_triggers)
        {
            if (_triggers.Remove(triggerNumber))
            {
                logger.LogInformation("Removed SBC trigger {Number} (superseded by M581)", triggerNumber);
            }
        }
    }

    /// <summary>
    /// Called by the OM observer whenever any property changes.
    /// Signals the evaluation loop only when the changed path is referenced by at least one registered trigger expression
    /// </summary>
    private void OnObservedPropertyChanged(object[] path, PropertyChangeType changeType, object? value)
    {
        lock (_triggers)
        {
            if (_triggers.Values.Any(state => IsPathRelevant(path, state.WatchedPaths)))
            {
                _signal.Set();
            }
        }
    }

    /// <summary>
    /// Background loop that re-evaluates all registered triggers after each batch of OM changes.
    /// Fires the corresponding trigger macro on a false-to-true transition.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Wait for a signal that an observed property has changed, or for cancellation
            try
            {
                await _signal.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // expected on shutdown
                break;
            }

            // Snapshot the current trigger map before evaluating
            (int number, TriggerState state)[] snapshot;
            lock (_triggers)
            {
                snapshot = [.. _triggers.Select(kvp => (kvp.Key, kvp.Value))];
            }

            foreach ((int triggerNum, TriggerState state) in snapshot)
            {
                try
                {
                    Commands.Code evalCode = codeFactory.Create();
                    evalCode.Channel = CodeChannel.Trigger;
                    object? result = await expressions.EvaluateExpressionToValueAsync(evalCode, state.Expression, false, stoppingToken);
                    bool newResult = result is bool b && b;

                    bool fire;
                    lock (_triggers)
                    {
                        fire = newResult && !state.LastResult;
                        state.LastResult = newResult;
                    }

                    if (fire && IsTriggerConditionMet(state.Condition))
                    {
                        logger.LogInformation("SBC trigger {Number} fired (expression: '{Expression}')", triggerNum, state.Expression);
                        if (state.EmergencyStop)
                        {
                            // Request the emergency stop from the link directly so that it cannot wait behind other codes
                            await linkInterface.EmergencyStopAsync(stoppingToken);
                            using (await model.AccessReadWriteAsync(stoppingToken))
                            {
                                model.State.Status = MachineStatus.Halted;
                            }
                        }
                        else
                        {
                            // Let the firmware activate the trigger so that it performs the action of the slot
                            Commands.Code triggerCode = codeFactory.Create();
                            triggerCode.Flags = CodeFlags.IsInternallyProcessed | CodeFlags.Asynchronous;
                            triggerCode.Channel = CodeChannel.Trigger;
                            triggerCode.Type = CodeType.MCode;
                            triggerCode.MajorNumber = 582;
                            triggerCode.Parameters = [new('T', triggerNum), new('S', 1)];
                            _ = triggerCode.ExecuteAsync();
                        }
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // expected on shutdown — just exit the loop without logging a warning
                    break;
                }
                catch (Exception e)
                {
                    // Disable the trigger like RRF does, unless M581.1 has replaced it in the meantime
                    bool disabled;
                    lock (_triggers)
                    {
                        disabled = _triggers.TryGetValue(triggerNum, out TriggerState? current) && current == state && _triggers.Remove(triggerNum);
                    }
                    if (disabled)
                    {
                        await eventLogger.LogOutputAsync(MessageType.Error, $"{e.Message}\nTrigger {triggerNum} disabled", stoppingToken);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Returns true if the trigger condition (R parameter) allows firing given the current print status.
    /// </summary>
    /// <param name="condition">0 = always, 1 = only while printing, 2 = only while not printing</param>
    /// <remarks>
    /// This follows the job and not the machine status, which a feed hold hides.
    /// The job processor is not locked because it stays locked while a file is being parsed
    /// </remarks>
    private bool IsTriggerConditionMet(int condition) => condition switch
    {
        1 => jobProcessor.IsJobRunning,
        2 => !jobProcessor.IsJobRunning,
        _ => true
    };
}
