# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 7. `M584` in the rrf-differences bullet about driver codes refused part way

rrf-differences.md section 6.1 says "`M92`, `M350` and `M584` refused part way send the boards what they applied before the refusal. RepRapFirmware keeps it in its own settings and tells no board." The bullet came from e1564c20, which changed `M92`, `M350`, `M906`, `M913` and `M917`, not `M584`. For `M584`, RepRapFirmware also sends what it applied: `DoDriveMapping` records a refused `P` and still sends the steps per mm of every drive it mapped (`rslt = max(rslt, UpdateRemoteStepsPerMmAndMicrostepping(...))`), as `M584Tests.M584WithARefusedPStillSendsTheMappingToTheBoards` says in its remarks. For `M906`, RepRapFirmware sends each drive as it reads it, so that matches too (`M906Tests.M906RefusedPartWayKeepsAndSendsWhatItApplied`). The bullet links the `M92`, `M350` and `M584` scenarios meanwhile.

Options:

- **(a)** Drop `M584` from the bullet, leaving `M92` and `M350`.
- **(b)** Keep the bullet as it is.
- **(c)** Drop `M584`, and add `M913` and `M917` once the emulation bench confirms what RepRapFirmware sends for them.

Recommended: (c), so the bullet names every code that differs and none that does not. Assumed meanwhile: (b). Each option is a one-line documentation change, with nothing fragile; (c) needs an emulation run per code first.

## 8. "A collection of objects, such as `move.axes`, has no value"

rrf-differences.md section 6.3 says a collection of objects has no value while a collection of scalars has. DSF now evaluates `move.axes` to an array of `{object}` stand-ins (`LocalExpressionEvaluation.ObjectResolvesAsAStandIn`), and `echo move.axes` prints `[{object},{object},{object}]`, which is what RepRapFirmware's `ExpressionValue::AppendAsString` prints for an array of object model elements. The only remaining difference is that such a value cannot be stored in a variable, which the bullet before it already says. The bullet is left unlinked meanwhile.

Options:

- **(a)** Remove the bullet.
- **(b)** Keep the bullet and change DSF back to refusing a collection of objects in an expression.

Recommended: (a), since DSF and RepRapFirmware now agree. Assumed meanwhile: neither; the bullet stays as it is, unlinked. (a) is a one-line documentation change. (b) reverses a deliberate change to the expression evaluator, which is moderate work, and fragile because every expression that names a collection would have to be checked for objects.

## 9. "An expression that cannot be evaluated is an error, not null"

rrf-differences.md section 6.3 says this as a difference, but RepRapFirmware also throws for an expression it cannot evaluate (`unknown value '<path>'`); `LocalExpressionEvaluation.UnknownVariableIsAnError` says so in a comment. The bullet was written against DSF's earlier behaviour, when expressions were forwarded to the firmware; only the wording differs now (`cannot evaluate '<expression>'`), which the bullet on reply wording covers. The bullet links `UnknownVariableIsAnError` meanwhile.

Options:

- **(a)** Remove the bullet.
- **(b)** Keep it.

Recommended: (a). Assumed meanwhile: (b). Either is a one-line documentation change, with nothing fragile.

## 10. Input shaping: "the reported position leads the real one while accelerating"

rrf-differences.md section 7 says the expansion boards shape the moves, so the reported position leads the real one while accelerating. RepRapFirmware also has expansion boards shape the moves of their own drivers (`AxisShaper::UpdateRemoteInputShaping`, quoted in `M593Tests`), so its reported position leads in the same way for every driver on a CAN board. The difference is only for drivers on RepRapFirmware's main board, which follows from DSF having none (section 1). No scenario can see the lead, because the scripted controller does not shape. The bullet is left unlinked meanwhile.

Options:

- **(a)** Remove the section.
- **(b)** Keep it, reworded to say the reported position is unshaped for every driver, as it is in RepRapFirmware for drivers on expansion boards.
- **(c)** Keep it as it is.

Recommended: (a), since it follows from section 1. Assumed meanwhile: (c). Each is a documentation change, with nothing fragile; (b) would also want a unit test of the tracked position during a shaped move.

## 11. "Segments already sent to the boards are not recalled"

rrf-differences.md section 8 lists this as a difference, but RepRapFirmware cannot recall a move it has committed either; it is a limit on how soon the pause in the bullet before it can stop. The bullet links `DdaRingTests.TestFeedholdLeavesCommittedMovesAlone` and `AsyncPauseTests.RestorePointIsWhereTheMachineStopped` meanwhile. The bullet on a pause from inside the job file also states sameness ("as in RepRapFirmware"), but as a contrast with the asynchronous pause, which seems intended.

Options:

- **(a)** Fold it into the bullet before it ("... at the earliest segment boundary it can, after the segments already sent to the boards, ...").
- **(b)** Keep it as its own bullet.

Recommended: (a). Assumed meanwhile: (b). Either is a documentation change, with nothing fragile.

## 12. Not asking a board for its switch state before a homing move

rrf-differences.md section 2.3 says `M119` and homing use the state the boards report as it changes, and that no board is asked before a homing move; endstops.md says a switch has nothing to send and that this is deliberate. But endstops.md section 13 lists, as a known limit, that RepRapFirmware's `SwitchEndstop::PrimeAxis` re-enables each remote handle and re-reads its state every move, which is how it notices a board that reset and lost its monitors, and calls the missing `PrepareAsync` on `SwitchEndstopKind` "a method waiting to be written". The two cannot both hold. `ScheduleMoveEndstopTests.NoBoardIsAskedBeforeAHomingMove` and `M119Tests.M119AsksNoBoard` pin the bullet meanwhile.

Options:

- **(a)** Keep the difference: nothing is asked before a homing move, and a board that resets has its monitors re-created when it announces itself (the KNOWN_BUGS entry under Expansion boards that reset). Reword endstops.md section 13 to match.
- **(b)** Port `PrimeAxis` for switches: re-enable each remote handle and read its state before every homing move, remove the bullet, and change the two scenarios.

Recommended: (a), because re-creating monitors on announcement fixes the reset case without a CAN round trip before every homing move. Assumed meanwhile: (a). (a) is a documentation change now and a moderate change in `ExpansionBoardManager` later, not fragile once the announcement path is tested. (b) is a moderate change to `SwitchEndstopKind`, and adds a round trip per board to every homing move, which is fragile if a board is slow to answer.

## 13. The severity of a code DSF does not support

`WRITING_SYSTEM_TESTS.md` says a scenario asserts `Reply.IsError(CodeErrors.NotSupported)` for an unsupported code. A code with no handler, such as `M914`, `M954`, `M576` and `M670`, replies with a warning, as RepRapFirmware's `warningNotSupported` does, and `M914Tests.M914IsNotSupported` asserts that warning. `M569.3` and `M569.8` reply with an error. The new `M954Tests`, `M576Tests` and `M670Tests` assert the warning DSF gives.

Options:

- **(a)** A code with no handler is a warning, as in RepRapFirmware; correct `WRITING_SYSTEM_TESTS.md`.
- **(b)** Every unsupported code is an error, as `WRITING_SYSTEM_TESTS.md` says; change the fallback and the scenarios that assert a warning.

Recommended: (a), since the fallback matches RepRapFirmware and a host sending an unknown code is not stopped by it. Assumed meanwhile: (a). (a) is a documentation change. (b) is a one-line change to the fallback and a handful of scenarios, not fragile, but a deviation from RepRapFirmware that would need its own rrf-differences bullet.
