using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DuetEmulation.Captures;

/// <summary>
/// A capture, or two captures of the same script lined up, as a Markdown report to read step by step:
/// each step's replies, the object model paths it changed, the CAN frames and pin changes it caused and
/// the inputs that changed by themselves, with where the two captures differ marked
/// </summary>
/// <remarks>
/// Frames and pin changes of two captures are a <c>diff</c> block: unmarked where both have it, shown as
/// the first sent it, <c>-</c> where only the first has it and <c>+</c> where only the second has it.
/// What the comparison leaves out (<see cref="ComparisonOptions"/>) is left out of the report too, and
/// the report says so; a single capture's object model is shown in full.
/// </remarks>
public static class CaptureReport
{
    /// <summary>The name of the report saved beside a run's captures</summary>
    public const string FileName = "report.md";

    /// <summary>The report of one capture, or of two compared</summary>
    /// <exception cref="ArgumentException">There are not one or two captures</exception>
    public static string Markdown(IReadOnlyList<MachineCapture> captures, ComparisonOptions? options = null)
    {
        if (captures.Count is not (1 or 2))
        {
            throw new ArgumentException($"A report is of one or two captures, not {captures.Count}", nameof(captures));
        }
        options ??= new ComparisonOptions();
        bool compared = captures.Count == 2;
        if (!compared)
        {
            options = options with { IgnoredPaths = [] };
        }

        // A single capture lined up with itself gives its steps, its object model changes by path and its frames
        CaptureAlignment alignment = CaptureComparison.Align(captures[0], captures[^1], options);
        IReadOnlyList<CaptureStep>[] steps = [.. captures.Select(CaptureComparison.Steps)];
        string[] labels = captures.Count == 2 && captures[0].Header.Stack == captures[1].Header.Stack
            ? [$"first ({captures[0].Header.Stack})", $"second ({captures[1].Header.Stack})"]
            : [.. captures.Select(c => c.Header.Stack)];

        StringBuilder report = new();
        Header(report, captures, labels, alignment, options);
        Summary(report, steps, labels, alignment);
        foreach (AlignedStep step in alignment.Steps)
        {
            Step(report, step, steps, labels, alignment, options);
        }
        return report.ToString();
    }

    private static void Header(StringBuilder report, IReadOnlyList<MachineCapture> captures, string[] labels, CaptureAlignment alignment,
                               ComparisonOptions options)
    {
        CaptureHeader header = captures[0].Header;
        bool compared = captures.Count == 2;
        report.AppendLine($"# {Escape(header.Name)}").AppendLine();
        report.AppendLine(compared ? $"{labels[0]} compared with {labels[1]}." : $"On {labels[0]}.").AppendLine();
        report.AppendLine("| | |").AppendLine("|---|---|");
        report.AppendLine($"| Boards | {(header.Boards.Count == 0 ? "main board only" : string.Join(", ", header.Boards.OrderBy(b => b.Key).Select(b => $"{b.Value} at {b.Key}")))} |");
        report.AppendLine($"| Steps | {alignment.Steps.Count} |");
        if (compared)
        {
            report.AppendLine($"| Differences | {(alignment.Differences.Count == 0 ? "none" : alignment.Differences.Count.ToString(CultureInfo.InvariantCulture))} |");
        }
        report.AppendLine();

        List<string> leftOut = [];
        if (options.IgnoredCanTypes.Count > 0)
        {
            leftOut.Add($"CAN messages of the types {string.Join(", ", options.IgnoredCanTypes.Select(t => Code(t)))} are left out.");
        }
        if (compared)
        {
            leftOut.Add(options.IgnoredCanFields.Count > 0
                ? $"A frame both sent is shown as {labels[0]} sent it; its fields {string.Join(", ", options.IgnoredCanFields.Select(t => Code(t)))} are not compared."
                : $"A frame both sent is shown as {labels[0]} sent it.");
            if (options.IgnoredPaths.Count > 0)
            {
                leftOut.Add($"The object model paths {string.Join(", ", options.IgnoredPaths.Select(t => Code(t)))} are left out.");
            }
            leftOut.Add(options.TimeTolerance is double tolerance
                ? string.Create(CultureInfo.InvariantCulture, $"Events more than {tolerance}s apart within their step differ.")
                : "Timing is not compared.");
        }
        if (!options.ComparePins)
        {
            leftOut.Add("Pin changes are left out.");
        }
        report.AppendLine(string.Join(' ', leftOut)).AppendLine();

        if (header.Config.Trim().Length > 0)
        {
            report.AppendLine("## config.g").AppendLine();
            Block(report, "gcode", header.Config.TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')));
        }
    }

    private static void Summary(StringBuilder report, IReadOnlyList<CaptureStep>[] steps, string[] labels, CaptureAlignment alignment)
    {
        bool compared = labels.Length == 2;
        report.AppendLine("## Steps").AppendLine();
        report.AppendLine($"| Step | Action | {string.Join(" | ", labels.Select(l => $"{l} reply"))} |{(compared ? " Differences |" : string.Empty)}");
        report.AppendLine($"|---:|---|{string.Concat(labels.Select(_ => "---|"))}{(compared ? "---:|" : string.Empty)}");
        foreach (AlignedStep step in alignment.Steps)
        {
            IEnumerable<string> replies = steps.Select(s => Short(StepOf(s, step.Number)?.Reply));
            int differences = alignment.Differences.Count(d => d.Step == step.Number);
            report.AppendLine($"| {step.Number} | {Code(step.Action)} | {string.Join(" | ", replies)} |" +
                              (compared ? $" {(differences == 0 ? string.Empty : differences.ToString(CultureInfo.InvariantCulture))} |" : string.Empty));
        }
        report.AppendLine();
    }

    private static void Step(StringBuilder report, AlignedStep step, IReadOnlyList<CaptureStep>[] steps, string[] labels, CaptureAlignment alignment,
                             ComparisonOptions options)
    {
        bool compared = labels.Length == 2;
        CaptureStep?[] own = [.. steps.Select(s => StepOf(s, step.Number))];
        report.AppendLine($"## Step {step.Number}: {Code(step.Action, inTable: false)}").AppendLine();
        if (compared && step.FirstAction is not null && step.SecondAction is not null && step.FirstAction != step.SecondAction)
        {
            report.AppendLine($"{labels[1]}'s step is {Code(step.SecondAction)}.").AppendLine();
        }

        report.AppendLine($"| |{string.Concat(labels.Select(l => $" {l} |"))}").AppendLine($"|---|{string.Concat(labels.Select(_ => "---|"))}");
        report.AppendLine($"| Started |{string.Concat(own.Select(s => $" {(s is null ? "no such step" : Seconds(s.Start))} |"))}");
        if (own.Any(s => s?.Reply is not null))
        {
            report.AppendLine($"| Reply |{string.Concat(own.Select(s => $" {Reply(s?.Reply)} |"))}");
        }
        report.AppendLine();

        if (!step.Compared)
        {
            // The steps differ from here on, so each capture's events are listed as they are
            if (compared)
            {
                report.AppendLine("Not compared: the captures' steps differ by here.").AppendLine();
            }
            for (int i = 0; i < own.Length; i++)
            {
                if (own[i] is CaptureStep s)
                {
                    List<string> lines = [.. s.Events.Where(e => Listed(e, options)).Select(e => $"+{Seconds(e.T - s.Start)} {e.Describe()}")];
                    if (lines.Count > 0)
                    {
                        report.AppendLine($"### On {labels[i]}").AppendLine();
                        Block(report, string.Empty, lines);
                    }
                }
            }
            return;
        }

        ObjectModel(report, step, labels);
        Events(report, "CAN", step.Number, alignment.Can, labels);
        Events(report, "Pins", step.Number, alignment.Pins, labels);

        List<string> inputs = [];
        for (int i = 0; i < own.Length; i++)
        {
            CaptureStep s = own[i]!;
            inputs.AddRange(s.Events.OfType<InputChanged>().Select(e =>
                $"- {(compared ? labels[i] + ": " : string.Empty)}{Code($"{e.Board}.{string.Join('/', e.Ports)} {e.Value}")} {Seconds(e.T - s.Start)} into the step"));
        }
        if (inputs.Count > 0)
        {
            report.AppendLine("### Inputs that changed by themselves").AppendLine();
            report.AppendLine(string.Join('\n', inputs)).AppendLine();
        }

        List<CaptureDifference> other = [.. alignment.Differences.Where(d => d.Step == step.Number && d.Aspect is "time" or "steps")];
        if (other.Count > 0)
        {
            report.AppendLine("### Other differences").AppendLine();
            report.AppendLine(string.Join('\n', other.Select(d => $"- {d.Aspect}: {Escape(d.Description)}"))).AppendLine();
        }
    }

    private static void ObjectModel(StringBuilder report, AlignedStep step, string[] labels)
    {
        if (step.ObjectModel.Count == 0)
        {
            return;
        }
        report.AppendLine("### Object model").AppendLine();
        if (labels.Length == 1)
        {
            report.AppendLine("| Path | Before | After |").AppendLine("|---|---|---|");
            foreach (AlignedPath path in step.ObjectModel)
            {
                report.AppendLine($"| {Code(path.Path)} | {Value(path.FirstBefore)} | {Value(path.First)} |");
            }
        }
        else
        {
            report.AppendLine($"| Path | {labels[0]} | {labels[1]} | |").AppendLine("|---|---|---|---|");
            foreach (AlignedPath path in step.ObjectModel)
            {
                report.AppendLine($"| {Code(path.Path)} | {Change(path.FirstBefore, path.First)} | {Change(path.SecondBefore, path.Second)} | {(path.Same ? string.Empty : "≠")} |");
            }
        }
        report.AppendLine();
    }

    // A value as it was before the step and after it, or once if the step left it as it was
    private static string Change(ModelValue before, ModelValue after) =>
        before.ToString() == after.ToString() ? Value(after) : $"{Value(before)} → {Value(after)}";

    private static string Value(ModelValue value) => value.Present ? Code(value.ToString()) : "*absent*";

    private static void Events(StringBuilder report, string title, int step, IReadOnlyList<AlignedEvent> events, string[] labels)
    {
        List<string> lines = [];
        foreach (AlignedEvent e in events.Where(e => e.IsIn(step)))
        {
            if (labels.Length == 1)
            {
                lines.Add(e.First!.Describe());
                continue;
            }
            string mark = e.Matched ? " " : e.First is not null ? "-" : "+";
            string moved = e.Matched && e.FirstStep != e.SecondStep ? $" (step {e.FirstStep} on {labels[0]}, step {e.SecondStep} on {labels[1]})" : string.Empty;
            lines.Add($"{mark} {(e.First ?? e.Second)!.Describe()}{moved}");
        }
        if (lines.Count > 0)
        {
            report.AppendLine($"### {title}").AppendLine();
            Block(report, labels.Length == 1 ? string.Empty : "diff", lines);
        }
    }

    // What a step that was not compared lists: everything but the snapshot and what the comparison leaves out
    private static bool Listed(CaptureEvent e, ComparisonOptions options) => e switch
    {
        ObjectModelSnapshot => false,
        CanFrameSent frame => !options.IgnoredCanTypes.Contains(frame.Type),
        PinChanged => options.ComparePins,
        _ => true
    };

    private static CaptureStep? StepOf(IReadOnlyList<CaptureStep> steps, int number) => number <= steps.Count ? steps[number - 1] : null;

    private static void Block(StringBuilder report, string language, IEnumerable<string> lines)
    {
        report.AppendLine($"```{language}");
        foreach (string line in lines)
        {
            report.AppendLine(line);
        }
        report.AppendLine("```").AppendLine();
    }

    private static string Reply(CodeReplied? reply) =>
        reply is null ? string.Empty
        : (reply.Severity == "success" ? string.Empty : $"**{reply.Severity}**: ") + (reply.Text.Length == 0 ? "(empty)" : Escape(reply.Text));

    // A reply's first line, cut short, for the table of steps
    private static string Short(CodeReplied? reply)
    {
        if (reply is null)
        {
            return string.Empty;
        }
        string text = reply.Text.Split('\n')[0].TrimEnd('\r');
        text = text.Length > 60 ? text[..59] + "…" : text;
        return Reply(reply with { Text = text });
    }

    private static string Seconds(double seconds) => seconds.ToString("0.000000", CultureInfo.InvariantCulture) + " s";

    // Text in a table cell or a heading, which Markdown must not read as formatting
    private static string Escape(string text)
    {
        StringBuilder escaped = new(text.Length);
        foreach (char c in text.Replace("\r", string.Empty))
        {
            if (c == '\n')
            {
                escaped.Append("<br>");
            }
            else
            {
                if (c is '\\' or '`' or '*' or '_' or '[' or ']' or '<' or '>' or '|' or '#')
                {
                    escaped.Append('\\');
                }
                escaped.Append(c);
            }
        }
        return escaped.ToString();
    }

    // Text as inline code, fenced with enough backticks for any it holds; a table cell needs its pipes escaped even there
    private static string Code(string text, bool inTable = true)
    {
        text = text.Replace("\r", string.Empty).Replace("\n", " ");
        text = inTable ? text.Replace("|", "\\|") : text;
        int longest = 0, run = 0;
        foreach (char c in text)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        string fence = new('`', longest + 1);
        return longest == 0 ? $"{fence}{text}{fence}" : $"{fence} {text} {fence}";
    }
}
