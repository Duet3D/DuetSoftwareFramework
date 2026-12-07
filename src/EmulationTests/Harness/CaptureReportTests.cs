using System.Collections.Generic;
using System.Text.Json.Nodes;
using DuetEmulation.Captures;
using NUnit.Framework;

namespace EmulationTests.Harness;

/// <summary>Captures as a Markdown report, without an emulator</summary>
[TestFixture]
public class CaptureReportTests
{
    private static MachineCapture Capture(string stack, params CaptureEvent[] events)
    {
        MachineCapture capture = new(new CaptureHeader("homing", stack, new Dictionary<int, string> { [1] = "EXP3HC" }, "M584 X1.0\n"));
        capture.Add(events);
        return capture;
    }

    private static CanFrameSent Frame(double t, string type, int p) => new(t, 0, 1, type, false, "00", new JsonObject { ["P"] = p });

    [Test]
    public void TheHeaderNamesTheRunItsBoardsAndConfig()
    {
        string report = CaptureReport.Markdown([Capture("rrf"), Capture("dsf")]);

        Assert.That(report, Does.StartWith("# homing\n"));
        Assert.That(report, Does.Contain("rrf compared with dsf."));
        Assert.That(report, Does.Contain("| Boards | EXP3HC at 1 |"));
        Assert.That(report, Does.Contain("| Differences | none |"));
        Assert.That(report, Does.Contain("## config.g\n\n```gcode\nM584 X1.0\n```"));
    }

    [Test]
    public void TheTableOfStepsGivesEachStacksReplyAndHowManyDifferences()
    {
        MachineCapture rrf = Capture("rrf", new CodeSent(1, "M115"), new CodeReplied(1.1, "M115", "success", "FIRMWARE_NAME: RepRapFirmware\nmore"));
        MachineCapture dsf = Capture("dsf", new CodeSent(1, "M115"), new CodeReplied(1.2, "M115", "error", "Not supported"));

        string report = CaptureReport.Markdown([rrf, dsf]);

        Assert.That(report, Does.Contain("| Step | Action | rrf reply | dsf reply | Differences |"));
        Assert.That(report, Does.Contain("| 2 | `M115` | FIRMWARE\\_NAME: RepRapFirmware | **error**: Not supported | 1 |"));
        Assert.That(report, Does.Contain("## Step 2: `M115`"));
        Assert.That(report, Does.Contain("| Reply | FIRMWARE\\_NAME: RepRapFirmware<br>more | **error**: Not supported |"));
    }

    [Test]
    public void FramesBothSentAreUnmarkedAndThoseOnlyOneSentAreMarkedWithIt()
    {
        MachineCapture rrf = Capture("rrf", new CodeSent(1, "M569 P1.0"), Frame(1.01, "M569", 0), Frame(1.02, "M915", 1),
                                     new CanFrameSent(1.03, 0, 63, "TimeSync", false, "00", null), new CodeReplied(1.1, "M569 P1.0", "success", ""));
        MachineCapture dsf = Capture("dsf", new CodeSent(1, "M569 P1.0"), Frame(1.01, "M569", 0), Frame(1.02, "M970", 2),
                                     new CodeReplied(1.1, "M569 P1.0", "success", ""));

        string report = CaptureReport.Markdown([rrf, dsf]);

        Assert.That(report, Does.Contain("### CAN\n\n```diff\n  CAN 0->1 M569 {\"P\":0}\n- CAN 0->1 M915 {\"P\":1}\n+ CAN 0->1 M970 {\"P\":2}\n```"));
        Assert.That(report, Does.Not.Contain("TimeSync {"), "periodic frames are left out");
    }

    [Test]
    public void ObjectModelPathsShowEachStacksChangeAndWhereTheyDiffer()
    {
        MachineCapture rrf = Capture("rrf", new ObjectModelSnapshot(0, JsonNode.Parse("""{"fans":[]}""")), new CodeSent(1, "M106 P0 S0.5"),
                                     new ObjectModelChanged(1.1, "fans", new JsonArray(), JsonNode.Parse("""[{"requestedValue":0.5,"rpm":-1}]""")));
        MachineCapture dsf = Capture("dsf", new ObjectModelSnapshot(0, JsonNode.Parse("""{"fans":[]}""")), new CodeSent(1, "M106 P0 S0.5"),
                                     new ObjectModelChanged(1.1, "fans", new JsonArray(), JsonNode.Parse("""[{"requestedValue":0.5}]""")));

        string report = CaptureReport.Markdown([rrf, dsf]);

        Assert.That(report, Does.Contain("| Path | rrf | dsf | |"));
        Assert.That(report, Does.Contain("| `fans[0].requestedValue` | *absent* → `0.5` | *absent* → `0.5` |  |"));
        Assert.That(report, Does.Contain("| `fans[0].rpm` | *absent* → `-1` | *absent* | ≠ |"));
    }

    [Test]
    public void ASingleCaptureIsReportedWithoutComparing()
    {
        MachineCapture dsf = Capture("dsf", new ObjectModelSnapshot(0, JsonNode.Parse("""{"boards":[{"name":"MB6HC"}]}""")), new CodeSent(1, "M950 F0 C\"1.out3\""),
                                     Frame(1.01, "M950", 0), new ObjectModelChanged(1.1, "boards[0].name", JsonValue.Create("MB6HC"), JsonValue.Create("Duet")),
                                     new PinChanged(1.2, 1, ["out3"], "Low", null, null), new CodeReplied(1.3, "M950 F0 C\"1.out3\"", "success", ""));

        string report = CaptureReport.Markdown([dsf]);

        Assert.That(report, Does.Contain("On dsf."));
        Assert.That(report, Does.Not.Contain("Differences"));
        Assert.That(report, Does.Contain("| Step | Action | dsf reply |"));
        Assert.That(report, Does.Contain("| Path | Before | After |\n|---|---|---|\n| `boards[0].name` | `\"MB6HC\"` | `\"Duet\"` |"),
                    "a single capture's object model is shown in full, the main board's included");
        Assert.That(report, Does.Contain("### CAN\n\n```\nCAN 0->1 M950 {\"P\":0}\n```"));
        Assert.That(report, Does.Contain("### Pins\n\n```\nPIN 1.out3 Low\n```"));
    }

    [Test]
    public void StepsThatNoLongerPairUpListEachStacksEvents()
    {
        MachineCapture rrf = Capture("rrf", new CodeSent(1, "G28"), new CodeReplied(1.5, "G28", "success", ""));
        MachineCapture dsf = Capture("dsf", new CodeSent(1, "G28 X"), Frame(1.2, "M915", 3), new CodeReplied(1.5, "G28 X", "success", ""));

        string report = CaptureReport.Markdown([rrf, dsf]);

        Assert.That(report, Does.Contain("dsf's step is `G28 X`."));
        Assert.That(report, Does.Contain("Not compared: the captures' steps differ by here."));
        Assert.That(report, Does.Contain("### On dsf\n\n```\n+0.200000 s CAN 0->1 M915 {\"P\":3}\n+0.500000 s < (empty)\n```"));
    }

    [Test]
    public void InputsThatChangedByThemselvesAreListedByStack()
    {
        MachineCapture rrf = Capture("rrf", new CodeSent(1, "G1 H1 X-100"), new InputChanged(1.25, 1, ["io0.in"], "high"));
        MachineCapture dsf = Capture("dsf", new CodeSent(2, "G1 H1 X-100"), new InputChanged(2.5, 1, ["io0.in"], "high"));

        string report = CaptureReport.Markdown([rrf, dsf]);

        Assert.That(report, Does.Contain("### Inputs that changed by themselves\n\n- rrf: `1.io0.in high` 0.250000 s into the step\n- dsf: `1.io0.in high` 0.500000 s into the step"));
    }

    [Test]
    public void TwoCapturesOfOneStackAreToldApart()
    {
        string report = CaptureReport.Markdown([Capture("dsf"), Capture("dsf")]);

        Assert.That(report, Does.Contain("first (dsf) compared with second (dsf)."));
    }

    [Test]
    public void TextIsSafeInTablesAndCode()
    {
        MachineCapture rrf = Capture("rrf", new CodeSent(1, "echo \"a|b`c\""), new CodeReplied(1.1, "echo \"a|b`c\"", "warning", "a|b <c> *d*"));

        string report = CaptureReport.Markdown([rrf]);

        Assert.That(report, Does.Contain("## Step 2: `` echo \"a|b`c\" ``"));
        Assert.That(report, Does.Contain("| Reply | **warning**: a\\|b \\<c\\> \\*d\\* |"));
    }
}
