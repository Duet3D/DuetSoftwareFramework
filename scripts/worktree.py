#!/usr/bin/env python3
# pyright: strict
"""Manage the git worktrees in .worktrees and their branches, one worktree per branch.

    scripts/worktree.py list                        each worktree's branch, pull request and unsaved work
    scripts/worktree.py add fix/m308-port           create experimental/fix/m308-port from experimental/dev on
                                                    origin, in .worktrees/m308-port with its submodules
    scripts/worktree.py add feat/b --base feat/a    stack a new branch on another one
    scripts/worktree.py add test/g28                check out a branch that exists, here or on origin
    scripts/worktree.py remove m308-port            remove a worktree and its local branch
    scripts/worktree.py prune                       remove every worktree whose pull request has been merged

Branches may be given without experimental/. A new one is named <type>/<description>, as
docs/devel/AGENT_WORKFLOW.md describes, and its folder is the description.

remove refuses a worktree with work that is nowhere else: uncommitted changes, commits that are neither on
origin nor in a merged pull request, and commits or stashes in its submodules, whose clones are deleted with
it. prune leaves such a worktree alone. Ignored files, such as build output, are deleted. Branches on origin
are never deleted.
"""

from __future__ import annotations

import sys
from collections.abc import Sequence

from common.cli import complete_with, parse, parser
from common.worktrees import add, branches, names, prune, remove, show


def main(argv: Sequence[str] | None = None) -> int:
    p = parser(__doc__)
    commands = p.add_subparsers(dest='command', required=True)
    commands.add_parser('list', help='list the worktrees and what is unsaved in them')

    add_parser = commands.add_parser('add', help='add a worktree for a new or existing branch')
    complete_with(add_parser.add_argument('branch', help='the branch: <type>/<description> for a new one'), branches)
    complete_with(add_parser.add_argument('--base', '-b', help='the branch a new one starts from '
                                                               '(default: experimental/dev on origin)'), branches)
    add_parser.add_argument('--folder', '-f', help="the worktree's folder in .worktrees (default: the branch's description)")

    remove_parser = commands.add_parser('remove', help='remove worktrees and their local branches')
    complete_with(remove_parser.add_argument('names', nargs='+', metavar='name',
                                             help="a worktree's folder, path or branch"), names)
    remove_parser.add_argument('--keep-branch', '-k', action='store_true', help='remove only the worktree')
    remove_parser.add_argument('--force', '-f', action='store_true', help='discard work that is nowhere else')

    prune_parser = commands.add_parser('prune', help='remove the worktrees whose pull requests have been merged')
    prune_parser.add_argument('--branches', action='store_true',
                              help='also delete merged local branches that have no worktree')
    prune_parser.add_argument('--dry-run', '-n', action='store_true', help='only say what would be removed')
    args = parse(p, argv)

    if args.command == 'add':
        return add(args.branch, args.base, args.folder)
    if args.command == 'remove':
        return remove(args.names, args.keep_branch, args.force)
    if args.command == 'prune':
        return prune(args.branches, args.dry_run)
    return show()


if __name__ == '__main__':
    sys.exit(main())
