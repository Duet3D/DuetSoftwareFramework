# pyright: strict
"""worktree.py on real git repositories in a temporary directory: an origin with a submodule, and a clone
of it. Only GitHub's pull requests are faked."""

from __future__ import annotations

import os
import subprocess
import tempfile
from collections.abc import Callable
from pathlib import Path
from unittest import TestCase
from unittest.mock import patch

import worktree
from common import worktrees
from common.repo import Command
from common.worktrees import MAIN, PullRequest
from .support import run_main

GIT_ENVIRONMENT = {
    'GIT_CONFIG_GLOBAL': os.devnull, 'GIT_CONFIG_SYSTEM': os.devnull,
    'GIT_AUTHOR_NAME': 'Test', 'GIT_AUTHOR_EMAIL': 'test@example.com',
    'GIT_COMMITTER_NAME': 'Test', 'GIT_COMMITTER_EMAIL': 'test@example.com',
    # A submodule may only be cloned from a local path if this is allowed
    'GIT_CONFIG_COUNT': '1', 'GIT_CONFIG_KEY_0': 'protocol.file.allow', 'GIT_CONFIG_VALUE_0': 'always',
}


def git(cwd: Path, *args: str) -> str:
    return subprocess.run(['git', *args], cwd=cwd, check=True, capture_output=True, text=True).stdout.strip()


def run_quietly(command: Command, cwd: Path) -> bool:
    return subprocess.run(command, cwd=cwd, capture_output=True).returncode == 0


def commit(cwd: Path, name: str) -> str:
    """Commit a new file, and return the commit."""
    (cwd / name).write_text(name)
    git(cwd, 'add', name)
    git(cwd, 'commit', '--quiet', '-m', name)
    return git(cwd, 'rev-parse', 'HEAD')


class WorktreeTest(TestCase):
    def setUp(self) -> None:
        self.enterContext(patch.dict(os.environ, GIT_ENVIRONMENT))
        root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        library, self.origin, self.clone = root / 'library', root / 'origin', root / 'clone'
        for repository in (library, self.origin):
            git(root, 'init', '--quiet', '-b', MAIN, str(repository))
            commit(repository, 'first')
        git(self.origin, 'submodule', '--quiet', 'add', str(library), 'lib')
        git(self.origin, 'commit', '--quiet', '-m', 'lib')
        # So that the clone can push to any branch
        git(self.origin, 'switch', '--quiet', '--detach')
        git(root, 'clone', '--quiet', '-b', MAIN, str(self.origin), str(self.clone))
        self.prs: list[PullRequest] | None = []
        self.enterContext(patch.object(worktrees, 'ROOT', self.clone))
        self.enterContext(patch.object(worktrees, 'run', run_quietly))
        self.enterContext(patch.object(worktrees, 'pull_requests', lambda: self.prs))

    def script(self, *argv: str, status: int = 0) -> str:
        """What the script prints, having checked its exit status."""
        returned, out = run_main(worktree.main, *argv)
        self.assertEqual(returned, status, out)
        return out

    def path(self, folder: str) -> Path:
        return self.clone / '.worktrees' / folder

    def added(self, branch: str, *options: str) -> Path:
        self.script('add', branch, *options)
        return self.path(branch.split('/')[-1])

    def merged(self, branch: str, head: str, number: int = 1) -> None:
        assert self.prs is not None
        self.prs.append(PullRequest(number, 'MERGED', False, branch, head, MAIN))

    def branches(self) -> list[str]:
        return git(self.clone, 'for-each-ref', '--format=%(refname:lstrip=2)', 'refs/heads').split()

    # add

    def test_add_starts_a_new_branch_from_the_integration_branch_on_origin(self) -> None:
        git(self.origin, 'switch', '--quiet', MAIN)
        latest = commit(self.origin, 'second')
        tree = self.added('fix/port')
        self.assertEqual(git(tree, 'symbolic-ref', '--short', 'HEAD'), 'experimental/fix/port')
        self.assertEqual(git(tree, 'rev-parse', 'HEAD'), latest)
        self.assertTrue((tree / 'lib' / 'first').is_file(), 'the submodule is checked out')
        self.assertEqual(git(tree, 'for-each-ref', '--format=%(upstream)', 'refs/heads/experimental/fix/port'), '')

    def test_add_stacks_on_a_local_branch_with_commits_not_pushed(self) -> None:
        lower = commit(self.added('feat/lower'), 'lower')
        upper = self.added('experimental/feat/upper', '--base', 'feat/lower')
        self.assertEqual(git(upper, 'rev-parse', 'HEAD'), lower)

    def test_add_checks_out_a_local_branch(self) -> None:
        git(self.clone, 'branch', 'fix/old-name')
        self.assertEqual(git(self.added('fix/old-name'), 'symbolic-ref', '--short', 'HEAD'), 'fix/old-name')

    def test_add_checks_out_a_branch_on_origin_and_tracks_it(self) -> None:
        git(self.origin, 'branch', 'experimental/test/g28', MAIN)
        self.script('add', 'test/g28', '--folder', 'review')
        self.assertEqual(git(self.path('review'), 'rev-parse', '--abbrev-ref', '@{upstream}'),
                         'origin/experimental/test/g28')

    def test_add_refuses(self) -> None:
        self.added('fix/port')
        cases = [
            (['add', 'port'], 'a new one is named <type>/<description>'),
            (['add', 'chore/port'], 'a new one is named <type>/<description>'),
            (['add', 'fix/port'], 'already checked out'),
            (['add', 'fix/port', '--base', MAIN], 'cannot be given a base'),
            (['add', 'test/port'], 'already exists; give another name with --folder'),
            (['add', 'fix/other', '--base', 'feat/missing'], 'no branch feat/missing'),
        ]
        for argv, message in cases:
            with self.subTest(argv=argv):
                self.assertIn(message, self.script(*argv, status=1))
        self.assertEqual(self.branches(), [MAIN, 'experimental/fix/port'])

    # remove

    def test_remove_deletes_the_worktree_and_its_branch(self) -> None:
        for name in ('port', 'fix/port', 'experimental/fix/port', str(self.path('port'))):
            with self.subTest(name=name):
                tree = self.added('fix/port')
                (tree / '.git-ignored').touch()
                (self.clone / '.git' / 'info' / 'exclude').write_text('.git-ignored\n')
                self.script('remove', name)
                self.assertFalse(tree.exists())
                self.assertEqual(self.branches(), [MAIN])

    def test_remove_refuses_to_lose_work_unless_forced(self) -> None:
        def stash(tree: Path) -> None:
            for text in ('one', 'two'):
                (tree / 'lib' / 'first').write_text(text)
                git(tree / 'lib', 'stash')

        def commit_on_a_submodule_branch(tree: Path) -> None:
            git(tree / 'lib', 'switch', '--quiet', '-c', 'work')
            commit(tree / 'lib', 'new')
            git(tree / 'lib', 'switch', '--quiet', '--detach', 'HEAD~')

        def detach(tree: Path) -> None:
            git(tree, 'switch', '--quiet', '--detach')
            commit(tree, 'new')

        cases: list[tuple[str, Callable[[Path], object], str]] = [
            ('untracked', lambda tree: (tree / 'new').touch(), '1 uncommitted change'),
            ('modified', lambda tree: (tree / 'first').write_text('changed'), '1 uncommitted change'),
            ('committed', lambda tree: commit(tree, 'new'), '1 commit not on origin'),
            ('detached', detach, '1 commit not on origin'),
            ('submodule-branch', commit_on_a_submodule_branch, '1 commit in lib not on its origin'),
            ('submodule-stash', stash, '2 stashed changes in lib'),
        ]
        for name, change, lost in cases:
            with self.subTest(name):
                tree = self.added(f'fix/{name}')
                change(tree)
                self.assertIn(f'(--force discards it): {lost}\n', self.script('remove', name, status=1))
                self.assertTrue(tree.exists())
                self.assertIn(f'experimental/fix/{name}', self.branches())
                self.script('remove', name, '--force')
                self.assertFalse(tree.exists())

    def test_remove_accepts_commits_that_are_on_origin_or_merged(self) -> None:
        pushed = self.added('fix/pushed')
        commit(pushed, 'pushed')
        git(pushed, 'push', '--quiet', 'origin', 'HEAD')
        # As after a squash merge whose branch was deleted on origin
        self.merged('experimental/fix/squashed', commit(self.added('fix/squashed'), 'squashed'))
        self.script('remove', 'pushed', 'squashed')
        self.assertEqual(self.branches(), [MAIN])

    def test_remove_keeps_the_branch_if_asked(self) -> None:
        commit(self.added('fix/port'), 'new')
        self.script('remove', 'port', '--keep-branch')
        self.assertFalse(self.path('port').exists())
        self.assertIn('experimental/fix/port', self.branches())

    def test_remove_refuses_worktrees_in_use_locked_or_unknown(self) -> None:
        tree = self.added('fix/port')
        self.assertIn('no worktree clone', self.script('remove', 'port', 'clone', status=1))
        with patch.object(Path, 'cwd', return_value=tree / 'lib'):
            self.assertIn('current directory', self.script('remove', 'port', '--force', status=1))
        git(self.clone, 'worktree', 'lock', str(tree))
        self.assertIn('locked', self.script('remove', 'port', '--force', status=1))
        self.assertTrue(tree.exists())

    # prune

    def test_prune_removes_only_merged_worktrees_with_nothing_unsaved(self) -> None:
        self.merged('experimental/fix/done', commit(self.added('fix/done'), 'done'), 1)
        self.merged('experimental/fix/dirty', commit(self.added('fix/dirty'), 'dirty'), 2)
        (self.path('dirty') / 'new').touch()
        self.merged('experimental/fix/continued', commit(self.added('fix/continued'), 'continued'), 3)
        commit(self.path('continued'), 'more')
        # Nothing to tell it from a merged branch but its having no pull request
        self.added('fix/fresh')
        reopened = commit(self.added('fix/reopened'), 'reopened')
        self.merged('experimental/fix/reopened', reopened, 4)
        assert self.prs is not None
        self.prs.append(PullRequest(5, 'OPEN', True, 'experimental/fix/reopened', reopened, MAIN))

        self.assertIn('done: would be removed', self.script('prune', '--dry-run'))
        self.assertTrue(self.path('done').exists())
        out = self.script('prune')
        self.assertIn('dirty: kept though #2 merged into experimental/dev: 1 uncommitted change', out)
        self.assertIn('reopened: kept, #5 draft', out)
        kept = ['continued', 'dirty', 'fresh', 'reopened']
        self.assertEqual(sorted(p.name for p in (self.clone / '.worktrees').iterdir()), kept)
        self.assertEqual(self.branches(), [MAIN, *(f'experimental/fix/{name}' for name in kept)])

    def test_prune_deletes_merged_branches_without_a_worktree_if_asked(self) -> None:
        for name in ('fix/done', 'fix/kept'):
            git(self.clone, 'branch', name)
        tip = git(self.clone, 'rev-parse', 'HEAD')
        self.merged('fix/done', tip)
        self.merged(MAIN, tip)
        self.script('prune')
        self.script('prune', '--branches', '--dry-run')
        self.assertEqual(self.branches(), [MAIN, 'fix/done', 'fix/kept'])
        self.script('prune', '--branches')
        self.assertEqual(self.branches(), [MAIN, 'fix/kept'])

    def test_prune_removes_nothing_without_the_pull_requests(self) -> None:
        self.added('fix/port')
        self.prs = None
        self.script('prune', status=1)
        self.assertTrue(self.path('port').exists())

    # list

    def test_list_shows_the_pull_request_and_what_is_unsaved(self) -> None:
        self.assertEqual(self.script('list'), 'No worktrees\n')
        head = commit(self.added('fix/port'), 'new')
        (self.path('port') / 'untracked').touch()
        self.prs = [PullRequest(7, 'OPEN', True, 'experimental/fix/port', head, MAIN)]
        self.assertEqual(self.script('list'), 'port  experimental/fix/port  #7 draft into experimental/dev, '
                                              '1 commit not on origin, 1 uncommitted change\n')
        # Without GitHub the rest is still listed
        self.prs = None
        self.assertIn('port  experimental/fix/port  1 commit not on origin', self.script('list'))
