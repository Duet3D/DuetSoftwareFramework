# Agent workflow

How AI agents (and the people working with them) organise, check and submit work in this repository. It covers process only: how to build and test this project, its architecture and its rules for the code itself live in the project's own docs (below). Where this file and the harness's own defaults disagree, this file wins.

## Project values

The rest of this file refers to these by name.

| Placeholder        | Meaning                                                                                     | Value in this repository                                                                                  |
| ------------------ | ------------------------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------- |
| `<main>`           | The integration branch                                                                      | `experimental/dev`                                                                                        |
| `<check>`          | Fast checks, run after every change (seconds), filtered to the relevant tests if applicable | See [Checks](#checks)                                                                                     |
| `<full-check>`     | Everything CI runs, including slow tests; run before opening a pull request                 | See [Checks](#checks)                                                                                     |
| `<worktrees>`      | Folder for worktrees, inside the repository and ignored by git                              | `.worktrees`                                                                                              |
| `<agents-doc>`     | The project's build-and-test guide for agents                                               | [AGENTS.md](../../AGENTS.md)                                                                              |
| `<user-docs>`      | Where user facing docs are stored                                                           | [src/Documentation/articles](../../src/Documentation/articles), published as the DSF wiki                |
| `<developer-docs>` | Where developer docs are stored                                                             | [docs/devel](.), with environment setup in [DEVELOPER.md](../../DEVELOPER.md)                             |
| `<decision-doc>`   | Decisions log                                                                               | [docs/devel/DECISIONS.md](DECISIONS.md)                                                                   |
| `<questions>`      | Decisions waiting for the maintainer                                                        | [docs/devel/QUESTIONS.md](QUESTIONS.md)                                                                   |
| `<known-issues>`   | Open bugs and limits                                                                        | [docs/devel/KNOWN_BUGS.md](KNOWN_BUGS.md)                                                                 |
| `<manual-testing>` | Checks automated tests can't judge                                                          | [docs/devel/MANUAL_TESTING.md](MANUAL_TESTING.md)                                                         |

### Checks

`<check>` is a build of what changed followed by the tests that cover it, filtered as [AGENTS.md](../../AGENTS.md) describes under Tests:

```bash
scripts/build.py <target>                                              # what the change touches
scripts/test.py unit --filter 'FullyQualifiedName~<Class>'             # C# unit tests
scripts/test.py system --filter 'FullyQualifiedName~<Fixture>'         # or --code <code>
scripts/test.py native                                                 # after changing DuetRealtimeCore
pyright && scripts/test.py scripts                                     # after changing scripts/
scripts/test.py page                                                   # after changing the emulation bench's page
```

`<full-check>` is what the Build and Test and Submodules workflows in `.github/workflows` run:

```bash
scripts/build.py dsf firmware
pyright
scripts/test.py scripts
scripts/test.py page
scripts/codegen.py --check
scripts/codegen.py --verify
scripts/test.py unit
scripts/test.py system --skip-known-gaps
scripts/test.py native
scripts/doctor.py submodules
```

CI does not run the emulation tests: run `scripts/test.py emulation --build` as well when a change touches the firmware or the link between DuetControlServer and DuetCANMaster.

## Environment

- Work inside the project's devcontainer (`.devcontainer`), whose image CI also builds and runs in.
- If you need a tool that isn't installed then ask for the container to be rebuilt, explaining why you need the new tool.
- Run `<check>` after every change and `<full-check>` before opening a pull request.

## Where things are written down

Each kind of knowledge has one home, and docs link rather than repeat each other:

- `<user-docs>`: how to install, upgrade, use, etc. the project. Everything that an end user needs to know.
- `<developer-docs>`: how to build, test, package, try changes, rules to follow.
- `<agents-doc>`: agent specific rules on top of the `<user-docs>` & `<developer-docs>`. Link to the other docs as needed.
- `<decision-doc>`: the decisions log.
- `<known-issues>`, `<questions>` as in the table above.
- Invariants the core data structures always satisfy are listed in one file and ideally checked by property tests.

When a change alters behaviour that a doc describes, update the doc in the same PR.

Never use mannered prose.

## How work is organised

- **Reuse before adding.** Before implementing a feature or fix, look for existing code that could be improved to do the job. Never add a second mechanism for something the code already does. Implementations must be robust and maintainable. Reused code should live in a sensible shared location, refactor if necessary.
- **Refactor first.** If a feature would benefit from refactoring existing code, do the refactoring in its own PR first, then stack the feature's PR on top of it.
- **Tests before implementation.** The behaviour that we want should be asserted before implementation.
- **Small, stacked PRs.** Keep each PR focused, with its tests. Split anything big into a stack of PRs, as [Stacked pull requests](#stacked-pull-requests) describes, each one a step that makes sense alone and passes `<full-check>`.
- **Branches** are named `experimental/<type>/<description>` with conventional-commit types: `experimental/feat/…`, `experimental/fix/…`, `experimental/docs/…`, `experimental/test/…`, `experimental/build/…`, `experimental/perf/…`, `experimental/refactor/…`, `experimental/ci/…`. A branch starts from `<main>`, or from the branch below it when it is part of a stack.
- **Worktrees.** One per branch, so several changes can go on side by side and `<main>` stays clean. The folder is named after the branch's readable description, never a generated name, and lives in `<worktrees>` so the development environment sees it. `<base>` is `<main>`, or the branch below it in a stack:

  ```sh
  scripts/worktree.py add <type>/<description>                  # from <main>, as it is on origin
  scripts/worktree.py add <type>/<description> --base <base>    # on the branch below it in a stack
  scripts/worktree.py list                                      # each worktree's pull request and unsaved work
  scripts/worktree.py remove <description>                      # the worktree and its local branch
  scripts/worktree.py prune                                     # every worktree whose pull request is merged
  ```

  `add` also checks out the submodules, and takes a branch that already exists, here or on origin. Remove the worktree and its branch once its pull request is merged. `remove` refuses to lose work that is nowhere else, including commits in the worktree's submodules; use `--force` only on work you know is not wanted.
- **Commits.** Commit as you go, each commit a step that passes `<check>`. Every subject is `type(area): what changed`: `type` is one of the conventional-commit types the branches use (`feat`, `fix`, `docs`, `test`, `build`, `perf`, `refactor`, `ci`) and `area` is the part of the code it changes, which is never left out (`fix(heat): M143 sends the number of monitors it sets`, `test(g30): …`, `docs(known-bugs): …`). A subject without a type, such as `heat: …` or `tests: …`, is wrong. The body says why.
- **No attribution trailers.** Commit messages and pull request descriptions carry no `Co-Authored-By` or other co-author or attribution line, whatever the agent harness's own commit or pull request guidance says. This rule overrides it.

## Subagents

- Give each separate piece of work its own worktree and its own subagent. Create the worktree yourself, as above, and point the subagent at it. Never use a harness option that creates worktrees itself (such as an agent tool's `isolation: "worktree"`): it generates names such as `worktree-agent-<id>`, and here it bases them on the repository's default branch rather than `<main>`.
- A subagent knows only its brief. The brief names the worktree, the branch and the branch it is based on, states the goal and what is already ruled out, and repeats the rules that apply to the work: the `type(area): …` commit subject form, no attribution trailers, the project's rules for scripts, reuse before adding, `<check>` after every change.

## Pull requests

Every branch reaches `<main>` through a pull request, which the maintainer merges. An agent never merges into `<main>` itself, nor into any other branch of a stack.

An agent opens a pull request into this repository as a draft as soon as its branch is ready, without asking first. The contributor (the person the agent is working for) reviews the draft; only once they approve it is it marked ready for the maintainer's review. Once you are satisfied a branch has no issues:

1. Check its commit messages and reword any whose subject is not `type(area): …` or that has an attribution trailer. Check that every deliberate deviation the branch's code makes is recorded where `<agents-doc>` says deviations are recorded.
2. Rebase onto its base (`<main>`, or the branch below it in a stack) and run `<full-check>` again on the result.
3. Push the branch and open the pull request into its base as a draft (`gh pr create --draft --base <base>`).
4. Ask the contributor to review it, giving the PR's link in your report. Address what they raise, then once they approve it, mark it ready (`gh pr ready <number>`). When working without them, leave it a draft.

The pull request's title says what the branch brings, and its description covers:

- Why the change was needed (the bug or request behind it).
- What changed.
- Why this implementation was chosen over the alternatives.
- How it was tested (including anything tried by hand or on real hardware).
- What is left open: questions, limits, follow-ups.

The maintainer merges it once it is out of draft, CI is green and they have reviewed it. Then remove the worktree and its branch (`scripts/worktree.py remove`).

### Stacked pull requests

A change too big to review as one PR is split into a stack: a chain of branches, each based on the one below it, with the bottom one based on `<main>`. Each branch gets its own PR into the branch below it, so its diff shows only its own step.

- Split along the steps the work takes: a refactor, then the tests, then the feature, or one subsystem at a time. Each PR must make sense alone, build, and pass `<full-check>` with only the PRs below it merged.
- Open each PR as a draft as soon as its branch is ready; do not wait for the rest of the stack. A PR further up may be opened while those below it are still in review. Each PR is approved and marked ready on its own.
- Once a stack has two PRs open, and again each time another is opened, link them into a Stack on GitHub with `gh stack link --base <main> <pr> <pr> …`, naming every PR in the stack, bottom first. The `--base` is needed because the repository's default branch is not `<main>`. The command only adds to a Stack and leaves drafts as drafts; never pass `--open`. The devcontainer installs the `gh stack` extension when it starts.
- Each PR's description starts with the stack: every PR in it, bottom first, with this one marked. Update the descriptions of the others whenever a PR is added to the stack.
- A change to a lower branch, such as a review fix, is committed on that branch. Then rebase each branch above it onto the one below, bottom up, each in its own worktree, rerun `<check>`, and push with `git push --force-with-lease`.
- The maintainer merges a stack bottom first. Once a PR has merged, rebase the branch above it onto `<main>`, retarget its PR (`gh pr edit <number> --base <main>`), push it with `--force-with-lease`, and then remove the merged branch's worktree and delete the branch.

## Publishing

Pull requests into this repository are opened as drafts without approval, and marked ready once the contributor approves them, as [Pull requests](#pull-requests) describes. Anything else an agent submits to a shared service is published: a pull request into any other repository, an issue, or a comment or review on a pull request or issue, in this repository or any other. Before submitting it:

1. Write the whole text as it will be published: the repository, the title and the body, including any report or log it attaches.
2. Show it to the maintainer and have it approved, giving a link to the text file.
3. Submit exactly the approved text. Any change to it, however small, is approved again first.

When working without the maintainer, write the text to a file, link it in your report and submit nothing until it is approved.

## Questions to the maintainer

- A decision is the maintainer's when it sets a behaviour, a default or a name users will keep, or when it changes what was asked for, such as whether to change a test or a reference they did not ask about. Anything a report would phrase as a choice for them ("Decision for you", "Do you want…", "If you'd rather…", "Either way…") is such a question.
- Only questions about the code's implementation, its tests or its behaviour go in `<questions>`. Any other question, such as one about process, the environment, access or approving text to publish, is asked in the session or in your report and is not recorded there.
- Record every such question in `<questions>` as soon as it comes up, numbered after the last one there and in `<decision-doc>`, with its context, the options as a lettered list (**(a)**, **(b)**, …, one per item, never run together with semicolons), the one you recommend and the answer you assume meanwhile, each named by its letter.
- Every question links to the code it is about, so the maintainer can read it before deciding: each function or line it describes, in the reference implementation and in this project, as links to the file and line, and the tests, scenarios or captures that show the behaviour. A question that describes code without linking it is incomplete.
- Do not stop the work to ask it, whether or not the maintainer is in the session: record it and carry on with the assumed answer. Stop only when no reasonable answer can be assumed and the work cannot go on without one.
- Status reports and final summaries mention questions in `<questions>` only by their number, never restating them in prose, so the maintainer has one place to read and answer them.
- Each answer states how difficult it is to implement and how fragile the finished implementation would be, so the maintainer can judge whether to change it later.
- If you are unsure of the answer, say so and carry on with the assumption that seems best.
- Answered questions move to `<decision-doc>`'s decisions log.

## Testing

- Prefer asserting the behaviour that matters, not the implementation. Tests that check what the code does are generally more valuable than testing how it does it.
- No fixed sleeps: wait for the expected state, and on timeout report the last state seen.
- Integration tests run against the real dependency (headless if need be) in isolated sessions with fresh configuration, so test files can run in parallel.
- Attach screenshots of any visual change to the PR.
- What automated tests can't judge (feel, flicker, real hardware, real apps, accessibility tools) goes in `<manual-testing>`, ideally as a guided script that sets up each check, asks the person OK / problem / skip, cleans up on any exit and writes a report to attach to the PR.
- Generated docs media (screenshots, GIFs) is produced by a script, never by hand: after any visual change, regenerate it, look at what changed and commit it with the change. The script compares with a tolerance, so a rerun changes a file only when the UI did.

## Rules

- **Test helpers** are imported only by tests and other test helpers, so they never reach shipped code.
- **Files are shared as links.** A report or message that points the reader at a file gives a Markdown link to it (`[rrf-issue.md](/abs/path/rrf-issue.md)`, or a path relative to the repository for a file in it), never the bare path, so it opens with a click. This includes files outside the repository, such as drafts in a scratch folder.
- **Markdown is never hard-wrapped.** Each paragraph, list item and table cell is one line; only real structure (blank lines, list items, headings, code blocks) gets line breaks. Code comments keep their normal wrapping. Code that writes Markdown writes it unwrapped too.
- **Scripts are strictly typed Python, never shell scripts** (Makefile recipes and one-line hooks aren't scripts; compiled test helpers may stay in their own language): clean under pyright in strict mode, as `pyrightconfig.json` configures it and CI runs it.
