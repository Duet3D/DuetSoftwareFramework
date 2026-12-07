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
        public int Condition { get; set; }
        public int Action { get; set; }
        public bool LastResult { get; set; }
    }

    private static readonly string[] _actionNames = ["emergency stop", "pause", "run macro", "feed hold", "feed hold and abort"];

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
    /// Serialises the evaluation and the stored state of triggers, so that a stale evaluation cannot overwrite a fresh seed
    /// </summary>
    private readonly DuetSharedLibrary.AsyncLock _evaluationLock = new();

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
            await RemoveAsync(triggerNumber, cancellationToken);
            return null;
        }

        if (pParam.Type != typeof(string))
        {
            return new Message(MessageType.Error, "P parameter must be a quoted expression string");
        }
        string triggerExpression = (string)pParam!;

        if (!expressions.ContainsSbcFields(triggerExpression))
        {
            // No SBC fields - let RRF handle M581.1 natively, which replaces any SBC trigger in this slot
            await RemoveAsync(triggerNumber, cancellationToken);
            return null;
        }

        bool hasAction = code.TryGetInt('K', out int action);
        if (hasAction && action is < 0 or > 4)
        {
            return new Message(MessageType.Error, "K parameter must be between 0 and 4");
        }

        string[] watchedPaths = [.. expressions.ExtractFieldPaths(triggerExpression)];
        int condition;
        using (await _evaluationLock.LockAsync(cancellationToken))
        {
            // Clear any existing pin-based RRF trigger for this slot to avoid duplicate firing
            await ExecuteInternalM581Async(code, [new('T', triggerNumber), new('P', -1)], cancellationToken);

            // Evaluate the expression immediately to seed LastResult, so that a true expression
            // at registration time does not cause a spurious trigger on the first OM change.
            // Like in RRF, a trigger whose expression cannot be evaluated is cleared and the code fails
            bool initialResult;
            try
            {
                initialResult = await EvaluateAsync(triggerExpression, cancellationToken);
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

            lock (_triggers)
            {
                // Like in RRF, a replaced trigger keeps its enable condition unless R is given
                condition = code.TryGetInt('R', out int rParam) ? rParam : (_triggers.GetValueOrDefault(triggerNumber)?.Condition ?? 0);
                _triggers[triggerNumber] = new TriggerState
                {
                    Expression = triggerExpression,
                    WatchedPaths = watchedPaths,
                    Condition = condition,
                    Action = hasAction ? action : Math.Min(triggerNumber, 2),
                    LastResult = initialResult
                };
            }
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
    /// Whether any DSF-managed trigger is registered
    /// </summary>
    public bool HasTriggers
    {
        get
        {
            lock (_triggers)
            {
                return _triggers.Count > 0;
            }
        }
    }

    /// <summary>
    /// Remove a DSF-managed trigger, if one is registered for the given slot.
    /// Called when M581 or M581.1 (re)configures or deletes a trigger so RRF takes back ownership.
    /// </summary>
    /// <param name="triggerNumber">Trigger number (0-31)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task RemoveAsync(int triggerNumber, CancellationToken cancellationToken)
    {
        using (await _evaluationLock.LockAsync(cancellationToken))
        {
            lock (_triggers)
            {
                if (_triggers.Remove(triggerNumber))
                {
                    logger.LogInformation("Removed SBC trigger {Number}", triggerNumber);
                }
            }
        }
    }

    /// <summary>
    /// Apply the enable condition and action of an M581 or M581.1 without inputs or expression to a DSF-managed trigger,
    /// or report it if neither is given
    /// </summary>
    /// <param name="triggerNumber">Trigger number (0-31)</param>
    /// <param name="code">M581 or M581.1 code with optional R and K parameters</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result message, or null to pass the code on to RRF</returns>
    public async Task<Message?> UpdateAsync(int triggerNumber, Commands.Code code, CancellationToken cancellationToken)
    {
        bool hasAction = code.TryGetInt('K', out int action);
        if (hasAction && action is < 0 or > 4)
        {
            // RRF rejects the code without changing anything
            return null;
        }

        using (await _evaluationLock.LockAsync(cancellationToken))
        {
            TriggerState? state;
            lock (_triggers)
            {
                if (!_triggers.TryGetValue(triggerNumber, out state))
                {
                    return null;
                }
            }

            bool hasCondition = code.TryGetInt('R', out int condition);
            if (hasCondition)
            {
                // Seed the expression result again like RRF, so that re-enabling the trigger does not fire on a change while it was disabled
                try
                {
                    state.LastResult = await EvaluateAsync(state.Expression, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    lock (_triggers)
                    {
                        _triggers.Remove(triggerNumber);
                    }
                    return new Message(MessageType.Error, e.Message);
                }
                state.Condition = condition;
            }

            if (hasAction)
            {
                // RRF stores the action for M582 and sends no reply
                state.Action = action;
                return null;
            }
            if (hasCondition)
            {
                return new Message();
            }

            string conditionText = state.Condition switch
            {
                < 0 => "if enabled would fire",
                1 => "fires only when printing",
                2 => "fires only when not printing",
                _ => "fires"
            };
            return new Message(MessageType.Success, $"Trigger {triggerNumber} (K{state.Action}, {_actionNames[state.Action]}) {conditionText} {((state.Condition > 0) ? "and" : "when")} expression {{{state.Expression}}} becomes true");
        }
    }

    /// <summary>
    /// Evaluate a trigger expression
    /// </summary>
    /// <param name="expression">Expression to evaluate</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Whether the expression is true</returns>
    private async Task<bool> EvaluateAsync(string expression, CancellationToken cancellationToken)
    {
        Commands.Code evalCode = codeFactory.Create();
        evalCode.Channel = CodeChannel.Trigger;
        return await expressions.EvaluateExpressionToValueAsync(evalCode, expression, false, cancellationToken) is true;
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
                    bool fire;
                    int action;
                    using (await _evaluationLock.LockAsync(stoppingToken))
                    {
                        // Skip a trigger that has been replaced or removed since the snapshot. Like in RRF, a disabled trigger is not evaluated either
                        bool active;
                        lock (_triggers)
                        {
                            active = _triggers.TryGetValue(triggerNum, out TriggerState? current) && current == state && state.Condition >= 0;
                        }
                        if (!active)
                        {
                            continue;
                        }

                        bool newResult = await EvaluateAsync(state.Expression, stoppingToken);
                        fire = newResult && !state.LastResult && IsTriggerConditionMet(state.Condition);
                        state.LastResult = newResult;
                        action = state.Action;
                    }

                    if (fire)
                    {
                        logger.LogInformation("SBC trigger {Number} fired (expression: '{Expression}')", triggerNum, state.Expression);
                        if (action == 0)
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
    /// <param name="condition">0 = always, 1 = only while printing, 2 = only while not printing, anything else = never</param>
    /// <remarks>
    /// This follows the job and not the machine status, which a feed hold hides.
    /// The job processor is not locked because it stays locked while a file is being parsed
    /// </remarks>
    private bool IsTriggerConditionMet(int condition) => condition switch
    {
        0 => true,
        1 => jobProcessor.IsJobRunning,
        2 => !jobProcessor.IsJobRunning,
        _ => false
    };
}
