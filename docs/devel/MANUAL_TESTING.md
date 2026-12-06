# Manual testing

Checks that automated tests can't judge, such as behaviour on real hardware, each ideally as a guided script that sets up the check, asks the person OK / problem / skip, cleans up on any exit and writes a report to attach to the PR or merge commit.

Comparing G-code behaviour on real boards with RepRapFirmware is automated by the regression suite, described in [AGENTS.md](../../AGENTS.md#regression-suite-real-hardware). Deploying a build to a Pi to try it by hand is described in [DEVELOPER.md](../../DEVELOPER.md#deploy-to-a-remote-duetpisbc).

No guided checks yet.
