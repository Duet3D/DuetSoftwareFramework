// The emulation bench's page: the start form as a scenario, as YAML and as the command that starts the same session
import assert from 'node:assert/strict';
import { test } from 'node:test';

globalThis.location = { port: '8770' };
const { formFromScenario, scenarioBody, scenarioText, startCommand } = await import('../../src/DuetEmulator/wwwroot/js/views/start.js');

const form = (changes = {}) => ({
  name: 'session', stacks: ['rrf', 'dsf'], boards: [{ address: 1, type: 'EXP3HC' }], config: 'M564 H0 S0\n', files: [],
  scenario: null, file: null, runSteps: true, hold: false, mode: 'form', yaml: '', ...changes
});

const homing = {
  name: 'homing', description: 'Homes X\nThen stops', stacks: ['rrf'], boards: { 1: 'EXP3HC' }, config: 'M584 X1.0\n',
  files: { 'sys/homex.g': 'G1 H1 X-100\n' }, captureBoot: true, beforeConfig: [{ thermistor: { board: 1, port: 'temp0', celsius: 20 } }],
  steps: [{ code: 'G28 X' }]
};

test('a scenario read into the form is the same scenario when the form is sent', () => {
  const filled = form(formFromScenario(homing));
  assert.deepEqual(scenarioBody(filled), {
    name: 'homing', stacks: ['rrf'], boards: { 1: 'EXP3HC' }, config: 'M584 X1.0\n', files: { 'sys/homex.g': 'G1 H1 X-100\n' },
    captureBoot: true, beforeConfig: homing.beforeConfig, steps: homing.steps
  });
});

test('the steps are left out when they are not to run', () => {
  assert.equal(scenarioBody(form({ ...formFromScenario(homing), runSteps: false })).steps, undefined);
});

test('a scenario with nothing the form does not show leaves nothing behind it', () => {
  assert.equal(formFromScenario({ ...homing, description: null, captureBoot: false, beforeConfig: [], steps: [] }).scenario, null);
});

test('the form is sent as its scenario, starting with its description as the comment a scenario file starts with', () => {
  const text = scenarioText(form(formFromScenario(homing)));
  assert.match(text, /^# Homes X\n#\n# Then stops\n\{/);
  assert.deepEqual(JSON.parse(text.replace(/^#.*\n/gm, '')), scenarioBody(form(formFromScenario(homing))));
});

test('a form the options can describe starts with them', () => {
  assert.equal(startCommand(form({ name: 'mine', stacks: ['dsf'], hold: true })),
    `scripts/emulate.py start --hold --name mine --stack dsf --board 1=EXP3HC --config 'M564 H0 S0'`);
});

test('a scenario file still as it was starts from the file, in the form or as YAML', () => {
  const filled = form(formFromScenario(homing));
  const file = { path: 'src/DuetEmulation/Scenarios/homing.yaml', yaml: '# Homes X\nname: homing\n', text: scenarioText(filled) };
  assert.equal(startCommand({ ...filled, file }), 'scripts/emulate.py start src/DuetEmulation/Scenarios/homing.yaml');
  assert.equal(startCommand({ ...filled, file, mode: 'yaml', yaml: file.yaml, hold: true }),
    'scripts/emulate.py start src/DuetEmulation/Scenarios/homing.yaml --hold');
});

test('anything else starts from the scenario on standard input', () => {
  const filled = form(formFromScenario(homing));
  const file = { path: 'src/DuetEmulation/Scenarios/homing.yaml', yaml: 'name: homing\n', text: scenarioText(filled) };
  assert.equal(startCommand({ ...filled, file, mode: 'yaml', yaml: 'name: changed\n' }),
    `scripts/emulate.py start - <<'EOF'\nname: changed\nEOF`);
  assert.equal(startCommand({ ...filled, file, config: 'M584 X1.1\n' }),
    `scripts/emulate.py start - <<'EOF'\n${scenarioText({ ...filled, config: 'M584 X1.1\n' })}EOF`, 'a file changed in the form');
  assert.equal(startCommand(form({ files: [{ path: 'sys/homex.g', contents: '' }], hold: true })),
    `scripts/emulate.py start - --hold <<'EOF'\n${scenarioText(form({ files: [{ path: 'sys/homex.g', contents: '' }] }))}EOF`,
    'a file on the SD card, which the options cannot give');
});

test('the end of standard input is marked by a word no line of the scenario is', () => {
  assert.equal(startCommand(form({ mode: 'yaml', yaml: 'config: |\n  EOF\nEOF' })),
    `scripts/emulate.py start - <<'EOF1'\nconfig: |\n  EOF\nEOF\nEOF1`);
});
