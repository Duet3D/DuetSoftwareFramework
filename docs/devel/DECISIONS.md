# Decisions

Decisions the maintainer has made, numbered in the order they were made. Each records the context, the options as a lettered list, the decision by its letter, and how difficult it is to implement and how fragile the result is. Questions still waiting for an answer are in [QUESTIONS.md](QUESTIONS.md); how they get here is in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 1. RRF references that record `move.motionSystems[].userPosition` are marked known-bad

[RepRapFirmware#1352](https://github.com/Duet3D/RepRapFirmware/issues/1352): RRF reports `move.motionSystems[].userPosition` from `raw.coords`, the head position in machine coordinates, where it should match `move.axes[].userPosition`. The regression references `g53-machine-coordinates`, `g68-rotate-coordinates` and `g29-probe-on-mapped-tool-carriage` record RRF's value, which DSF is to correct (`G92Tests.TheMotionSystemUserPositionIsTheAxesUserPosition`).

Options:

- **(a)** Mark the cases `known_bad` now.
- **(b)** Mark them once DSF reports the field.
- **(c)** Leave them until RRF's fix is re-recorded.

Decision: (a), they are marked `known_bad` with `kind: bug` and a link to #1352 now. A small edit to three cases, not fragile, but to be undone when RRF's fix is re-recorded.

## 2. `G92` keeps ignoring the workplace offset, as RRF does

[RepRapFirmware#1353](https://github.com/Duet3D/RepRapFirmware/issues/1353): RRF's `G92` ignores the workplace offset, unlike the wiki and NIST RS274NGC (after `G10 L2 P1 X20`, `G92 X50` makes the machine position 50 and the user position 30).

Options:

- **(a)** Keep RRF's behaviour until the issue is answered.
- **(b)** Change the scenarios now to expect the workplace offset to be applied, as a KnownGap.

Decision: (a), DSF keeps RRF's behaviour. `G92Tests.G92IgnoresTheWorkplaceOrigin` pins it and links the issue, and `WIKI_INACCURACIES.md` keeps its entry. Following RRF's fix later is a small change to DSF's `G92` handler and one scenario; the fragile part is the exception that system macros need to keep setting the machine position.

## 3. `G92` in a system macro

With `G92` applying the workplace offset, homing files that use it to set the machine position would need an exception.

Options:

- **(a)** `G92` sets machine coordinates in a system macro.
- **(b)** As (a), and also after `G53`.
- **(c)** No exception: `G92` applies the workplace offset everywhere.
- **(d)** Decide when RRF answers #1353.

Decision: (d), as no exception is needed while `G92` keeps RRF's behaviour (decision 2).
