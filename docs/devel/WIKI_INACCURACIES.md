# Wiki Inaccuracies

The following are places where the wiki disagrees with the RRF source code, or where the wiki is unclear. If you find any more, confirm RRF's behaviour on the emulation bench (`scripts/emulate.py run`, see [src/DuetEmulation/README.md](../../src/DuetEmulation/README.md)) and add them here.

## GCodes

Each GCode that has an inaccuracy should have its own subheading that matches the wiki (ie `### G1: ControlledLinear Move`). Link the wiki and permalink to the RRF source code, and give the emulation scenario that shows RRF's behaviour: its YAML inline, or its path if it is checked in.

### G92: Set User Position

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#g92-set-user-position) says "the machine position is updated as necessary taking into account tool offsets and workplace coordinate offsets", so with a workplace origin of X20, `G92 X50` would make the user position 50 and the machine position 70. RRF does not take the workplace offset into account: [SetPositions](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L91-L99) assigns the value to `currentUserPosition` as it is, so the machine position becomes 50 and the reported user position 30. Tool offsets are taken into account, as the wiki says. RRF is more likely to be wrong here than the wiki: reported as [RepRapFirmware#1353](https://github.com/Duet3D/RepRapFirmware/issues/1353).

```yaml
name: g92 workplace origin
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0
  M92 X80
  M564 H0 S0
steps:
  - code: G10 L2 P1 X20
  - code: G92 X50
  - code: echo move.axes[0].machinePosition  # 50.000
  - code: echo move.axes[0].userPosition     # 30.000
```
