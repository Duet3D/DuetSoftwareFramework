# Wiki Inaccuracies

The following are places where the wiki disagrees with the RRF source code, or where the wiki is unclear. If you find any more, confirm RRF's behaviour on the emulation bench (`scripts/emulate.py run`, see [src/DuetEmulation/README.md](../../src/DuetEmulation/README.md)) and add them here.

## GCodes

Each GCode that has an inaccuracy should have its own subheading that matches the wiki (ie `### G1: ControlledLinear Move`). Link the wiki and permalink to the RRF source code, and give the emulation scenario that shows RRF's behaviour: its YAML inline, or its path if it is checked in.
