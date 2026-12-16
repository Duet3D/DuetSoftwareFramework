# pyright: strict
"""The git worktrees and the branches checked out in them (scripts/worktree.py): adding them as
docs/devel/AGENT_WORKFLOW.md lays them out, and removing them without losing work."""

from __future__ import annotations

import json
import re
import subprocess
import sys
from collections.abc import Sequence
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from itertools import repeat
from pathlib import Path

from common.repo import ROOT, git, jobs, run

# The integration branch, which branches start from and which is never deleted
MAIN = 'experimental/dev'
PREFIX = 'experimental/'
TYPES = ('feat', 'fix', 'docs', 'test', 'build', 'perf', 'refactor', 'ci')
# Where the worktrees are, in the main checkout
FOLDER = '.worktrees'


@dataclass(frozen=True)
class Worktree:
    path: Path
    head: str
    # None on a detached HEAD, which a worktree is also on during a rebase
    branch: str | None
    locked: bool

    @property
    def name(self) -> str:
        return self.path.name


@dataclass(frozen=True)
class PullRequest:
    number: int
    # OPEN, MERGED or CLOSED
    state: str
    draft: bool
    branch: str
    # The last commit pushed to it
    head: str
    base: str

    def __str__(self) -> str:
        state = 'draft' if self.draft and self.state == 'OPEN' else self.state.lower()
        return f'#{self.number} {state} into {self.base}'


def count(number: int, what: str) -> str:
    return f'{number} {what}{"s" if number != 1 else ""}'


def checkouts() -> list[Worktree]:
    """The main checkout, then the worktrees."""
    listed = git('worktree', 'list', '--porcelain', cwd=ROOT)
    if listed.returncode != 0:
        sys.exit(f'Cannot list the worktrees: {listed.stderr.strip()}')
    found: list[Worktree] = []
    for block in listed.stdout.strip().split('\n\n'):
        # Lines are "<key> <value>", or just "<key>" for a flag
        fields = {key: value for key, _, value in (line.partition(' ') for line in block.splitlines())}
        branch = fields.get('branch')
        found.append(Worktree(Path(fields['worktree']), fields.get('HEAD', ''),
                              branch.removeprefix('refs/heads/') if branch else None, 'locked' in fields))
    return found


def main_checkout() -> Path:
    """The main checkout, which git runs in because the worktree this script is in may be the one removed."""
    return checkouts()[0].path


def worktrees() -> list[Worktree]:
    return checkouts()[1:]


def refs(namespace: str) -> list[str]:
    """Short names of the branches under a ref namespace."""
    listed = git('for-each-ref', '--format=%(refname)', namespace, cwd=ROOT).stdout.split()
    return [r.removeprefix(namespace) for r in listed if r != f'{namespace}HEAD']


def branches() -> list[str]:
    """The local and origin branches, for completion."""
    return sorted({*refs('refs/heads/'), *refs('refs/remotes/origin/')})


def names() -> list[str]:
    return [w.name for w in worktrees()]


def fetch(main: Path) -> None:
    fetched = git('fetch', '--quiet', '--no-recurse-submodules', 'origin', cwd=main)
    if fetched.returncode != 0:
        sys.exit(f'Cannot fetch origin: {fetched.stderr.strip()}')


def pull_requests() -> list[PullRequest] | None:
    """The repository's pull requests, or None, saying why, if GitHub cannot be asked."""
    try:
        listed = subprocess.run(['gh', 'pr', 'list', '--state', 'all', '--limit', '10000', '--json',
                                 'number,state,isDraft,headRefName,headRefOid,baseRefName'],
                                cwd=main_checkout(), capture_output=True, text=True)
    except FileNotFoundError:
        print('Cannot list the pull requests: gh is not installed', file=sys.stderr)
        return None
    if listed.returncode != 0:
        print(f'Cannot list the pull requests: {listed.stderr.strip()}', file=sys.stderr)
        return None
    return [PullRequest(p['number'], p['state'], p['isDraft'], p['headRefName'], p['headRefOid'], p['baseRefName'])
            for p in json.loads(listed.stdout)]


def pull_request_of(branch: str, tip: str, found: Sequence[PullRequest]) -> PullRequest | None:
    """The branch's pull request: an open one, or else one that had every commit the branch has, so that a
    branch with commits made since, or a new branch reusing the name, does not count as merged."""
    def has_every_commit(p: PullRequest) -> bool:
        return p.head == tip or git('merge-base', '--is-ancestor', tip, p.head, cwd=ROOT).returncode == 0

    own = [p for p in found if p.branch == branch]
    for state in ('OPEN', 'MERGED', 'CLOSED'):
        for p in own:
            if p.state == state and (state == 'OPEN' or has_every_commit(p)):
                return p
    return None


# What removing would lose

def unsaved(w: Worktree) -> list[str]:
    """The work that is only in a worktree's files or its submodules' clones, which go with it."""
    status = git('status', '--porcelain', '--untracked-files=all', '--ignore-submodules=none', cwd=w.path)
    if status.returncode != 0:
        return [f'its status cannot be read: {status.stderr.strip()}']
    found: list[str] = []
    if changes := len(status.stdout.splitlines()):
        found.append(count(changes, 'uncommitted change'))
    clones = git('submodule', 'foreach', '--quiet', '--recursive',
                 'echo "$(git rev-list --count HEAD --branches --not --remotes)'
                 ' $(git rev-list --walk-reflogs --count refs/stash 2>/dev/null || echo 0) $displaypath"', cwd=w.path)
    if clones.returncode != 0:
        return [*found, f'its submodules cannot be read: {clones.stderr.strip()}']
    for line in clones.stdout.splitlines():
        commits, stashes, path = line.split(' ', 2)
        if int(commits):
            found.append(f'{count(int(commits), "commit")} in {path} not on its origin')
        if int(stashes):
            found.append(f'{count(int(stashes), "stashed change")} in {path}')
    return found


def unpushed(w: Worktree) -> int:
    """How many of a worktree's commits are not on origin, nor, on a detached HEAD, on a branch."""
    elsewhere = ['--remotes'] if w.branch else ['--remotes', '--branches']
    return int(git('rev-list', '--count', w.head, '--not', *elsewhere, cwd=ROOT).stdout)


def in_the_way(w: Worktree) -> str | None:
    """Why a worktree cannot be removed whatever is in it."""
    if w.locked:
        return f'locked; unlock it with: git worktree unlock {w.path}'
    if not w.path.is_dir():
        # It may be in a container or on a host that is not this one, so git worktree prune is not run here
        return f'{w.path} does not exist here; if it was deleted, run: git worktree prune'
    if Path.cwd().is_relative_to(w.path):
        return 'the current directory is in it'
    return None


# list

def describe(w: Worktree, prs: Sequence[PullRequest]) -> str:
    if not w.path.is_dir():
        return 'does not exist here'
    pr = pull_request_of(w.branch, w.head, prs) if w.branch else None
    parts = [str(pr)] if pr else []
    if (commits := unpushed(w)) and not (pr and pr.state == 'MERGED'):
        parts.append(f'{count(commits, "commit")} not on origin')
    return ', '.join([*parts, *unsaved(w), *(['locked'] if w.locked else [])]) or 'nothing unsaved, no pull request'


def show() -> int:
    found = worktrees()
    if not found:
        print('No worktrees')
        return 0
    prs = pull_requests() or []
    with ThreadPoolExecutor() as pool:
        statuses = list(pool.map(describe, found, repeat(prs)))
    on = [w.branch or f'detached at {w.head[:12]}' for w in found]
    name_width, branch_width = max(len(w.name) for w in found), max(map(len, on))
    for w, branch, status in zip(found, on, statuses):
        print(f'{w.name.ljust(name_width)}  {branch.ljust(branch_width)}  {status}')
    return 0


# add

def existing(name: str) -> str | None:
    """The local or origin branch of this name, with or without experimental/."""
    known = branches()
    return next((b for b in (name, PREFIX + name) if b in known), None)


def new_branch(name: str) -> str:
    """The full name for a new branch, refusing one that does not follow the workflow."""
    branch = PREFIX + name.removeprefix(PREFIX)
    if not re.fullmatch(rf'{PREFIX}({"|".join(TYPES)})/[A-Za-z0-9][\w.-]*', branch):
        sys.exit(f'{name} is not a branch, and a new one is named <type>/<description>, '
                 f'where <type> is {", ".join(TYPES)}')
    return branch


def folder_name(branch: str) -> str:
    """A branch's readable description: its name without experimental/ and the type."""
    kind, _, description = branch.removeprefix(PREFIX).partition('/')
    return (description if kind in TYPES and description else branch.removeprefix(PREFIX)).replace('/', '-')


def local(branch: str) -> bool:
    """Whether there is a local branch of this name, saying so if it lacks commits origin's has."""
    if branch not in refs('refs/heads/'):
        return False
    if branch in refs('refs/remotes/origin/'):
        behind = int(git('rev-list', '--count', f'refs/heads/{branch}..refs/remotes/origin/{branch}', cwd=ROOT).stdout)
        if behind:
            print(f'Note: local {branch} is {count(behind, "commit")} behind origin')
    return True


def add(name: str, base: str | None, folder: str | None) -> int:
    main = main_checkout()
    fetch(main)
    branch = existing(name)
    if branch:
        if base:
            sys.exit(f'{branch} already exists, so it cannot be given a base')
        if used := next((w for w in checkouts() if w.branch == branch), None):
            sys.exit(f'{branch} is already checked out in {used.path}')
        options, start = ([], branch) if local(branch) else (['--track', '-b', branch], f'origin/{branch}')
    else:
        branch = new_branch(name)
        on = existing(base or MAIN)
        if not on:
            sys.exit(f'There is no branch {base or MAIN} to start from')
        # A local base may have commits that are not pushed yet; the local integration branch is only ever out of date
        start = on if on != MAIN and local(on) else f'origin/{on}'
        # Tracking the base would aim a plain git push at it
        options = ['--no-track', '-b', branch]

    path = main / FOLDER / (folder or folder_name(branch))
    if path.exists():
        sys.exit(f'{path} already exists; give another name with --folder')
    if not run(['git', 'worktree', 'add', *options, path, start], cwd=main):
        return 1
    if not run(['git', 'submodule', 'update', '--init', '--recursive', '--jobs', str(jobs())], cwd=path):
        print(f'The worktree is in {path}, but its submodules are not all checked out. Finish with\n'
              f'  git -C {path} submodule update --init --recursive', file=sys.stderr)
        return 1
    print(f'{branch} is checked out in {path}')
    return 0


# remove and prune

def delete_branch(main: Path, branch: str) -> bool:
    deleted = git('branch', '-D', branch, cwd=main)
    if deleted.returncode != 0:
        print(f'{branch}: cannot delete the branch: {deleted.stderr.strip()}', file=sys.stderr)
    return deleted.returncode == 0


def delete(main: Path, w: Worktree, keep_branch: bool = False) -> bool:
    """Delete a worktree and its branch, whatever is in them."""
    # git refuses to remove any worktree with submodules checked out unless forced
    removed = git('worktree', 'remove', '--force', str(w.path), cwd=main)
    if removed.returncode != 0:
        print(f'{w.name}: cannot remove the worktree: {removed.stderr.strip()}', file=sys.stderr)
        return False
    if not w.branch or w.branch == MAIN or keep_branch:
        print(f'{w.name}: removed' + (f', {w.branch} kept' if w.branch else ''))
        return True
    if not delete_branch(main, w.branch):
        return False
    print(f'{w.name}: removed, with {w.branch} (was {w.head[:12]})')
    return True


def find(name: str, found: Sequence[Worktree]) -> Worktree:
    """The worktree in a folder, at a path or with a branch checked out."""
    matches = [w for w in found if name in (w.name, w.branch) or (w.branch and PREFIX + name == w.branch)
               or Path(name).resolve() == w.path]
    if not matches:
        sys.exit(f'There is no worktree {name}; the worktrees are: {", ".join(w.name for w in found) or "none"}')
    if len(matches) > 1:
        sys.exit(f'{name} could be any of: {", ".join(str(w.path) for w in matches)}')
    return matches[0]


def remove(wanted: Sequence[str], keep_branch: bool, force: bool) -> int:
    main, found = main_checkout(), worktrees()
    ok = True
    # Found before any is removed, so a wrong name removes nothing
    for w in dict.fromkeys([find(name, found) for name in wanted]):
        if why := in_the_way(w):
            print(f'{w.name}: not removed, {why}', file=sys.stderr)
            ok = False
            continue
        lost = [] if force else unsaved(w)
        if not force and not (w.branch and (keep_branch or w.branch == MAIN)) and (commits := unpushed(w)):
            pr = pull_request_of(w.branch, w.head, pull_requests() or []) if w.branch else None
            if not pr or pr.state != 'MERGED':
                lost.append(f'{count(commits, "commit")} not on origin')
        if lost:
            print(f'{w.name}: not removed, this would be lost (--force discards it): {", ".join(lost)}', file=sys.stderr)
            ok = False
            continue
        ok = delete(main, w, keep_branch) and ok
    return 0 if ok else 1


def prune(with_branches: bool, dry_run: bool) -> int:
    main = main_checkout()
    fetch(main)
    prs = pull_requests()
    if prs is None:
        return 1
    ok = True
    for w in worktrees():
        pr = pull_request_of(w.branch, w.head, prs) if w.branch and w.branch != MAIN else None
        if not pr or pr.state != 'MERGED':
            print(f'{w.name}: kept, {pr or "no merged pull request has all its commits"}')
            continue
        if why := in_the_way(w) or ', '.join(unsaved(w)):
            print(f'{w.name}: kept though {pr}: {why}')
            continue
        if dry_run:
            print(f'{w.name}: would be removed, with {w.branch}: {pr}')
        else:
            ok = delete(main, w) and ok

    if with_branches:
        used = {MAIN, *(w.branch for w in checkouts())}
        for branch in refs('refs/heads/'):
            if branch in used:
                continue
            tip = git('rev-parse', f'refs/heads/{branch}', cwd=main).stdout.strip()
            pr = pull_request_of(branch, tip, prs)
            if not pr or pr.state != 'MERGED':
                continue
            if dry_run:
                print(f'{branch}: would be deleted: {pr}')
            elif delete_branch(main, branch):
                print(f'{branch}: deleted (was {tip[:12]})')
            else:
                ok = False
    return 0 if ok else 1
