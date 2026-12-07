# pyright: strict
"""The check that src/Documentation/articles/rrf-differences.md and the tests marked [RrfDifference] name the
same tests, which scripts/test.py scripts runs on the repository (tests/scripts/test_rrf_differences.py).

Each bullet of the article ends with links to the tests that assert it, written [Fixture.Test](path), the path
relative to the article. The check fails when a link names a file, fixture or test that does not exist, when a
C# test it links to does not carry [RrfDifference], and when a test that carries it is linked from no bullet. A
native test (a .cpp file) has no attributes, so a link to one is checked only for the file and the test's name.
"""

from __future__ import annotations

import os
import re
from collections.abc import Sequence
from dataclasses import dataclass
from pathlib import Path

from common.repo import ROOT
from common.nunit_filter import RRF_DIFFERENCE
from common.system_tests import Declaration, declarations

ARTICLE = ROOT / 'src' / 'Documentation' / 'articles' / 'rrf-differences.md'
# The C# test projects a linked test may be in
PROJECTS = tuple(ROOT / 'src' / name for name in ('SystemTests', 'UnitTests', 'EmulationTests'))
LINK = re.compile(r'\[(\w+)\.(\w+)\]\(([^)\s]+\.(?:cs|cpp))\)')


@dataclass(frozen=True)
class Link:
    """A link to a test, on a line of the article."""
    line: int
    fixture: str
    test: str
    file: Path


def links(article: Path) -> list[Link]:
    """The links to tests, in the order the article gives them."""
    found: list[Link] = []
    for number, line in enumerate(article.read_text().splitlines(), 1):
        for fixture, test, path in LINK.findall(line):
            found.append(Link(number, fixture, test, Path(os.path.normpath(article.parent / path))))
    return found


def problems(article: Path = ARTICLE, projects: Sequence[Path] = PROJECTS, root: Path = ROOT) -> list[str]:
    """What is wrong, one line each, located in the article or at the test."""
    # A declaration is listed under every name the runner may report it by; the fixture and test of a link
    # are the class and method, which are the last two parts of one of them
    tests: dict[tuple[str, str, str], Declaration] = {}
    for project in projects:
        for name, declaration in declarations(project, root).items():
            fixture, _, test = name.rpartition('.')
            tests[(declaration.file, fixture.rpartition('.')[2], test)] = declaration

    found: list[str] = []
    linked: set[Declaration] = set()
    where = article.relative_to(root)
    for link in links(article):
        at = f'{where}:{link.line}: [{link.fixture}.{link.test}]'
        if not link.file.is_file():
            found.append(f'{at} names {link.file.relative_to(root)}, which does not exist')
            continue
        file = str(link.file.relative_to(root))
        if link.file.suffix == '.cpp':
            if not re.search(rf'\b{link.test}\b', link.file.read_text(errors='replace')):
                found.append(f'{at} names a test {file} does not have')
            continue
        declaration = tests.get((file, link.fixture, link.test))
        if declaration is None:
            found.append(f'{at} names a test {file} does not have')
            continue
        linked.add(declaration)
        if RRF_DIFFERENCE not in declaration.categories:
            found.append(f'{at} links a test that is not marked [{RRF_DIFFERENCE}] ({declaration.location})')

    # A declaration is listed first under its method's name, which is the one a link would give
    reported: set[Declaration] = set()
    for (_, fixture, test), declaration in tests.items():
        if RRF_DIFFERENCE in declaration.categories and declaration not in linked | reported:
            reported.add(declaration)
            found.append(f'{declaration.location}: {fixture}.{test} is marked [{RRF_DIFFERENCE}], but no bullet of '
                         f'{where} links to it')
    return found
