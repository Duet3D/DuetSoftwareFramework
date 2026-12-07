using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetEmulation.Boards;
using DuetEmulation.Captures;
using DuetEmulation.Scenarios;
using DuetEmulation.Traces;

namespace DuetEmulation.Sessions;

/// <summary>Where a step of a session is</summary>
public enum StepState
{
    /// <summary>Running on the stacks</summary>
    Running,

    /// <summary>Done on every stack</summary>
    Done,

    /// <summary>Failed on at least one stack, such as a code that did not finish in time</summary>
    Failed
}

/// <summary>What a step did on one stack</summary>
/// <param name="Started">When it started, in seconds of emulated time</param>
/// <param name="Finished">When it finished, or null while it runs</param>
/// <param name="Reply">The reply of a step that finishes a code</param>
/// <param name="Error">Why it failed, or null</param>
public sealed record StackStepResult(double Started, double? Finished, CodeReply? Reply, string? Error);

/// <summary>Where a step of a session comes, relative to config.g</summary>
public enum StepKind
{
    /// <summary>A step run while config.g was held at its start</summary>
    BeforeConfig,

    /// <summary>config.g itself</summary>
    Config,

    /// <summary>A step run once config.g had</summary>
    Step
}

/// <summary>A step a session ran, and what it did on each stack</summary>
/// <param name="Number">Its number, from 1; it is step <c>Number + 1</c> of a capture, whose step 1 is the start</param>
/// <param name="Kind">Where it comes, relative to config.g</param>
/// <param name="Step">The step; null for config.g</param>
/// <param name="State">Where it is</param>
/// <param name="Stacks">What it did, by stack name</param>
/// <param name="Differences">How the stacks differed in it, when there are two</param>
public sealed record SessionStep(int Number, StepKind Kind, ScenarioStep? Step, StepState State, IReadOnlyDictionary<string, StackStepResult> Stacks,
                                 IReadOnlyList<CaptureDifference> Differences)
{
    /// <summary>The step of the captures it is</summary>
    public int CaptureStep => Number + 1;

    /// <summary>What the step does, as captures name it</summary>
    public string Describe() => Step?.Describe() ?? ConfigStarted.Action;
}

/// <summary>What an output of a board drives</summary>
/// <param name="Mode">Low, High, Pwm, Peripheral or Input</param>
/// <param name="Duty">Its duty for PWM, as a fraction</param>
/// <param name="Frequency">Its frequency for PWM, in Hz</param>
public sealed record OutputState(string Mode, double? Duty, double? Frequency);

/// <summary>What a board's drivers and outputs have done, on one stack</summary>
/// <param name="Address">The board's CAN address</param>
/// <param name="StepCounts">Each driver's step pulses since the board started</param>
/// <param name="Outputs">What each output port drives, by port name</param>
public sealed record BoardState(int Address, IReadOnlyList<ulong> StepCounts, IReadOnlyDictionary<string, OutputState> Outputs);

/// <summary>One stack of a session: its bench, what it has recorded and where its files go</summary>
public sealed class SessionStack(string name, string directory, Recorder recorder)
{
    /// <summary>rrf or dsf</summary>
    public string Name { get; } = name;

    /// <summary>Where its logs, traces and capture go</summary>
    public string Directory { get; } = directory;

    /// <summary>Its recorder</summary>
    public Recorder Recorder { get; } = recorder;

    /// <summary>What it has recorded</summary>
    public MachineCapture Capture => Recorder.Capture;

    internal StepRunner Steps { get; } = new(recorder);
}

/// <summary>Which steps of a session to save as a scenario, and what to call it</summary>
/// <param name="Name">The scenario's name</param>
/// <param name="Description">What it does, written as the comment the file starts with</param>
/// <param name="Steps">The numbers of the steps to keep, all of them if null; config.g is kept whatever they say</param>
/// <param name="ToConfig">The numbers of code steps to move to the end of config.g instead</param>
public sealed record SessionExport(string? Name = null, string? Description = null, IReadOnlyCollection<int>? Steps = null,
                                   IReadOnlyCollection<int>? ToConfig = null);

/// <summary>
/// An interactive session: the boards booted once on one stack or on each side by side, and steps run
/// one at a time on every stack, recorded, compared and kept so that they can be saved as a scenario
/// </summary>
/// <remarks>
/// Steps and object model queries take turns at the benches. What has been recorded, the steps and
/// their comparison can be read from any thread at any time, including while a step runs.
/// </remarks>
public sealed class Session : IAsyncDisposable
{
    private readonly SemaphoreSlim _benches = new(1, 1);
    private readonly CancellationTokenSource _ending = new();
    private readonly Lock _stepsLock = new();
    private readonly List<SessionStep> _steps = [];
    private readonly Scenario _scenario;

    /// <summary>
    /// What the session is: its name, stacks, boards, config.g and files, which a restart boots, and its
    /// steps before config.g as it ran them
    /// </summary>
    public Scenario Scenario
    {
        get
        {
            Scenario scenario = _scenario.Copy();
            scenario.BeforeConfig = [.. Steps.Where(s => s.Kind == StepKind.BeforeConfig).Select(s => s.Step!)];
            scenario.Steps = [];
            return scenario;
        }
    }

    /// <summary>
    /// Whether config.g is still held at its start on every stack, so that the steps run now come before it.
    /// A config.g step that failed before letting config.g carry on leaves it held, to be run again
    /// </summary>
    public bool ConfigHeld => Stacks.All(s => s.Recorder.Bench.ConfigHeld);

    /// <summary>Where its files go</summary>
    public string Directory { get; }

    /// <summary>Its stacks, in the order the scenario named them</summary>
    public IReadOnlyList<SessionStack> Stacks { get; }

    /// <summary>The steps it has run or is running, in order</summary>
    public IReadOnlyList<SessionStep> Steps
    {
        get
        {
            lock (_stepsLock)
            {
                return [.. _steps];
            }
        }
    }

    /// <summary>Raised when a step starts and when it finishes</summary>
    public event Action<SessionStep>? StepChanged;

    /// <summary>Raised when a stack's capture changes, with the index of the first event to read again</summary>
    public event Action<SessionStack, int>? CaptureChanged;

    /// <summary>Raised after each step with what each stack's boards have done</summary>
    public event Action<SessionStack, IReadOnlyList<BoardState>>? BoardsChanged;

    private Session(Scenario scenario, string directory, IReadOnlyList<SessionStack> stacks)
    {
        _scenario = scenario;
        Directory = directory;
        Stacks = stacks;
        foreach (SessionStack stack in stacks)
        {
            stack.Capture.Changed += from => CaptureChanged?.Invoke(stack, from);
        }
    }

    /// <summary>
    /// Boot the scenario's boards on each of its stacks, its files going in a directory per stack under
    /// <paramref name="directory"/>, to where config.g is held at its start; its steps, before config.g and
    /// after it, and config.g itself are left for <see cref="RunAsync"/> and <see cref="RunConfigAsync"/>,
    /// once the caller is following the session
    /// </summary>
    /// <param name="scenario">The boards, config.g, files and stacks</param>
    /// <param name="directory">Where the session's files go</param>
    /// <param name="progress">Told what is booting</param>
    /// <param name="cancellationToken">Cancels booting</param>
    public static async Task<Session> StartAsync(Scenario scenario, string directory, IProgress<string>? progress = null,
                                                 CancellationToken cancellationToken = default)
    {
        Scenario start = scenario.Copy();
        start.Stacks = [.. start.Stacks.Select(s => s.ToLowerInvariant())];
        start.BeforeConfig = [];
        start.Steps = [];
        List<SessionStack> stacks = [];
        try
        {
            foreach (Stack stack in start.StackList())
            {
                string name = stack.ToString().ToLowerInvariant();
                progress?.Report($"Booting {name}");
                string stackDirectory = Path.Combine(directory, name);
                Bench bench = await Bench.StartAsync(stack, start.BoardTypes(), start.Config, stackDirectory, start.Files, holdConfig: true,
                                                     cancellationToken: cancellationToken);
                try
                {
                    Recorder recorder = await Recorder.StartAsync(bench, Recorder.Header(start.Name, stack, start.BoardTypes(), start.Config),
                                                                  start.CaptureBoot, cancellationToken: cancellationToken);
                    stacks.Add(new SessionStack(name, stackDirectory, recorder));
                }
                catch
                {
                    await bench.DisposeAsync();
                    throw;
                }
            }
        }
        catch
        {
            foreach (SessionStack started in stacks)
            {
                await started.Recorder.Bench.DisposeAsync();
            }
            throw;
        }

        return new Session(start, directory, stacks);
    }

    /// <summary>
    /// Run steps one after another on every stack, after any steps already running, stopping at one that
    /// fails; while config.g is held, they come before it
    /// </summary>
    /// <returns>What each step did</returns>
    public async Task<IReadOnlyList<SessionStep>> RunAsync(IEnumerable<ScenarioStep> steps, CancellationToken cancellationToken = default)
    {
        List<ScenarioStep> list = [.. steps];
        list.ForEach(s => s.Validate());
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ending.Token);
        await _benches.WaitAsync(linked.Token);
        try
        {
            List<SessionStep> results = [];
            foreach (ScenarioStep step in list)
            {
                SessionStep result = await RunOneAsync(ConfigHeld ? StepKind.BeforeConfig : StepKind.Step, step,
                                                       (stack, token) => stack.Steps.RunAsync(step, token), linked.Token);
                results.Add(result);
                if (result.State == StepState.Failed)
                {
                    break;
                }
            }
            return results;
        }
        finally
        {
            _benches.Release();
        }
    }

    /// <summary>
    /// Let config.g carry on from its hold on every stack, after any steps already running, as a step of its
    /// own; the steps run after it come after config.g
    /// </summary>
    /// <returns>What config.g did</returns>
    /// <exception cref="InvalidOperationException">config.g has already run on a stack</exception>
    public async Task<SessionStep> RunConfigAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ending.Token);
        await _benches.WaitAsync(linked.Token);
        try
        {
            string[] released = [.. Stacks.Where(s => !s.Recorder.Bench.ConfigHeld).Select(s => s.Name)];
            if (released.Length > 0)
            {
                throw new InvalidOperationException($"config.g has already run on {string.Join(" and ", released)}");
            }
            return await RunOneAsync(StepKind.Config, null, async (stack, token) =>
            {
                await stack.Recorder.RunConfigAsync(cancellationToken: token);
                return null;
            }, linked.Token);
        }
        finally
        {
            _benches.Release();
        }
    }

    private async Task<SessionStep> RunOneAsync(StepKind kind, ScenarioStep? step, Func<SessionStack, CancellationToken, Task<CodeReply?>> run,
                                                CancellationToken cancellationToken)
    {
        Dictionary<string, StackStepResult> results = Stacks.ToDictionary(s => s.Name, s => new StackStepResult(s.Recorder.Now, null, null, null));
        SessionStep record;
        lock (_stepsLock)
        {
            record = new SessionStep(_steps.Count + 1, kind, step, StepState.Running, results, []);
            _steps.Add(record);
        }
        StepChanged?.Invoke(record);

        foreach (SessionStack stack in Stacks)
        {
            double started = stack.Recorder.Now;
            try
            {
                CodeReply? reply = null;
                string? error = null;
                try
                {
                    reply = await run(stack, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The stacks go on: what a step that failed left behind is in the capture
                    error = await CatchUpAfterAsync(stack, e, cancellationToken);
                }
                results[stack.Name] = new StackStepResult(started, stack.Recorder.Now, reply, error);
            }
            catch (OperationCanceledException)
            {
                results[stack.Name] = new StackStepResult(started, stack.Recorder.Now, null, "Cancelled");
                Finish(record with { State = StepState.Failed, Stacks = results });
                throw;
            }
        }

        IReadOnlyList<CaptureDifference> differences = Stacks.Count == 2
            ? [.. Align().Differences.Where(d => d.Step == record.CaptureStep)]
            : [];
        record = Finish(record with
        {
            State = results.Values.Any(r => r.Error is not null) ? StepState.Failed : StepState.Done,
            Stacks = results,
            Differences = differences
        });

        foreach (SessionStack stack in Stacks)
        {
            BoardsChanged?.Invoke(stack, await BoardStatesAsync(stack, cancellationToken));
        }
        return record;
    }

    // Record what a stack did up to its failure, and return why it failed
    private static async Task<string> CatchUpAfterAsync(SessionStack stack, Exception failure, CancellationToken cancellationToken)
    {
        try
        {
            await stack.Recorder.CatchUpAsync(cancellationToken);
            return failure.Message;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"{failure.Message} (then catching up failed: {e.Message})";
        }
    }

    private SessionStep Finish(SessionStep record)
    {
        lock (_stepsLock)
        {
            _steps[record.Number - 1] = record;
        }
        StepChanged?.Invoke(record);
        return record;
    }

    /// <summary>What each stack's boards have done: every driver's steps and every output, read at the benches between steps</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<BoardState>>> BoardStatesAsync(CancellationToken cancellationToken = default) =>
        await UseBenchesAsync(async token =>
        {
            Dictionary<string, IReadOnlyList<BoardState>> states = [];
            foreach (SessionStack stack in Stacks)
            {
                states[stack.Name] = await BoardStatesAsync(stack, token);
            }
            return (IReadOnlyDictionary<string, IReadOnlyList<BoardState>>)states;
        }, cancellationToken);

    private static async Task<IReadOnlyList<BoardState>> BoardStatesAsync(SessionStack stack, CancellationToken cancellationToken)
    {
        Bench bench = stack.Recorder.Bench;
        List<BoardState> states = [];
        foreach (EmulatedBoard board in bench.System.Boards.Where(b => b.Type.IsExpansion))
        {
            List<ulong> steps = [];
            for (int driver = 0; driver < board.Type.StepPins.Count; driver++)
            {
                steps.Add(await bench.Io.StepCountAsync(board.Address, driver, cancellationToken));
            }
            Dictionary<string, OutputState> outputs = [];
            foreach (BoardPort port in BoardPorts.Of(board.Type).Where(p => p.Kind == PortKind.Output))
            {
                PinOutput output = bench.System.Io.Last(board.Address, port.Name) ?? new PinOutput(PinMode.Input, 0, 0);
                bool pwm = output.Mode == PinMode.Pwm;
                outputs[port.Name] = new OutputState(output.Mode.ToString(), pwm ? output.Duty : null, pwm ? output.Frequency : null);
            }
            states.Add(new BoardState(board.Address, steps, outputs));
        }
        return states;
    }

    /// <summary>
    /// Use the benches between steps, such as to query each stack's object model: after the steps
    /// running now, and before any started later
    /// </summary>
    public async Task<T> UseBenchesAsync<T>(Func<CancellationToken, Task<T>> use, CancellationToken cancellationToken = default)
    {
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ending.Token);
        await _benches.WaitAsync(linked.Token);
        try
        {
            return await use(linked.Token);
        }
        finally
        {
            _benches.Release();
        }
    }

    /// <summary>The two stacks' captures lined up and compared, as they stand</summary>
    /// <exception cref="InvalidOperationException">The session runs on one stack</exception>
    public CaptureAlignment Align(ComparisonOptions? options = null) => Stacks.Count == 2
        ? CaptureComparison.Align(Stacks[0].Capture, Stacks[1].Capture, options)
        : throw new InvalidOperationException("The session runs on one stack, so there is nothing to compare");

    /// <summary>
    /// The session as a scenario that replays it: its stacks, boards and files, config.g with
    /// any codes moved to it, and the steps chosen, before config.g and after it
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A step to keep or move does not exist, or one to move is not a code run after config.g
    /// </exception>
    public Scenario Export(SessionExport export)
    {
        IReadOnlyList<SessionStep> steps = Steps;
        HashSet<int> keep = [.. export.Steps ?? steps.Select(s => s.Number)];
        HashSet<int> toConfig = [.. export.ToConfig ?? []];
        foreach (int number in keep.Union(toConfig).Where(n => n < 1 || n > steps.Count))
        {
            throw new ArgumentException($"The session has no step {number}");
        }
        foreach (SessionStep step in toConfig.Select(n => steps[n - 1]).Where(s => s.Kind != StepKind.Step || s.Step!.Code is null))
        {
            throw new ArgumentException($"Step {step.Number} ({step.Describe()}) is not a code run after config.g, so it cannot go in config.g");
        }

        Scenario scenario = Scenario;
        List<string> config = [.. scenario.Config.Split('\n').Select(l => l.TrimEnd('\r'))];
        while (config.Count > 0 && config[^1].Length == 0)
        {
            config.RemoveAt(config.Count - 1);
        }
        config.AddRange(steps.Where(s => toConfig.Contains(s.Number)).Select(s => s.Step!.Code!));
        IEnumerable<SessionStep> kept = steps.Where(s => keep.Contains(s.Number) && !toConfig.Contains(s.Number));
        scenario.Name = string.IsNullOrWhiteSpace(export.Name) ? scenario.Name : export.Name.Trim();
        scenario.Description = string.IsNullOrWhiteSpace(export.Description) ? scenario.Description : export.Description.Trim();
        scenario.Config = config.Count == 0 ? string.Empty : string.Join('\n', config) + "\n";
        scenario.BeforeConfig = [.. kept.Where(s => s.Kind == StepKind.BeforeConfig).Select(s => s.Step!)];
        scenario.Steps = [.. kept.Where(s => s.Kind == StepKind.Step).Select(s => s.Step!)];
        return scenario;
    }

    /// <summary>The captures as they stand, as a Markdown report step by step, compared when there are two</summary>
    public string Report(ComparisonOptions? options = null) => CaptureReport.Markdown([.. Stacks.Select(s => s.Capture)], options);

    /// <summary>Save each stack's capture in its directory, and their differences and report beside them</summary>
    /// <returns>The files written, by stack name, by "differences" for the comparison and by "report" for the report</returns>
    public IReadOnlyDictionary<string, string> Save()
    {
        Dictionary<string, string> saved = [];
        foreach (SessionStack stack in Stacks)
        {
            saved[stack.Name] = stack.Capture.Save(stack.Directory);
        }
        if (Stacks.Count == 2)
        {
            string path = Path.Combine(Directory, "differences.txt");
            File.WriteAllText(path, CaptureComparison.Report(Align().Differences, Stacks[0].Capture, Stacks[1].Capture));
            saved["differences"] = path;
        }
        saved["report"] = Path.Combine(Directory, CaptureReport.FileName);
        File.WriteAllText(saved["report"], Report());
        return saved;
    }

    /// <summary>End the session: stop what is running, save the captures and shut the benches down</summary>
    public async ValueTask DisposeAsync()
    {
        await _ending.CancelAsync();
        await _benches.WaitAsync();
        try
        {
            Save();
            foreach (SessionStack stack in Stacks)
            {
                await stack.Recorder.Bench.DisposeAsync();
            }
        }
        finally
        {
            _benches.Release();
            _ending.Dispose();
        }
    }
}
