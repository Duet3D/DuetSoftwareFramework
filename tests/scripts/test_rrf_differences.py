# pyright: strict
"""The check that src/Documentation/articles/rrf-differences.md links exactly the tests marked [RrfDifference]:
on made-up articles and sources, and on the repository's own, which is how CI runs it."""

from __future__ import annotations

import tempfile
from pathlib import Path
from unittest import TestCase

from common.rrf_differences import problems

SOURCE = '''namespace Scenarios;

/// <summary>M1</summary>
[TestFixture]
public class M1Tests
{
    [Test]
    [RrfDifference]
    public async Task Differs() { }

    [TestCase(1, TestName = "M1 differs, by name")]
    [TestCase(2)]
    [Test, RrfDifference]
    public void DiffersByCase(int value) { }

    [Test]
    public async Task Agrees() { }
}
'''

FIXTURE = '''namespace Scenarios;

[TestFixture, RrfDifference]
public class M2Tests
{
    [Test]
    public async Task First() { }

    [TestCase(1)]
    public async Task Second(int value) { }

    private static Task<int> HelperAsync() => Task.FromResult(1);
}
'''

LINKED = ('- A difference. [M1Tests.Differs](../../Tests/M1Tests.cs), '
          '[M1Tests.DiffersByCase](../../Tests/M1Tests.cs), [DdaRingTests.TestStops](../../Native/DdaRingTests.cpp)\n')


class RrfDifferencesTest(TestCase):
    def check(self, article: str, sources: dict[str, str] | None = None) -> list[str]:
        """The problems with an article in doc/articles of a tree holding the given sources under Tests."""
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'doc' / 'articles').mkdir(parents=True)
            (root / 'Tests').mkdir()
            (root / 'Native').mkdir()
            (root / 'Native' / 'DdaRingTests.cpp').write_text('static void TestStops() { }\n')
            for name, source in (sources or {'M1Tests.cs': SOURCE}).items():
                (root / 'Tests' / name).write_text(source)
            path = root / 'doc' / 'articles' / 'rrf-differences.md'
            path.write_text(f'# Differences\n\n{article}')
            return problems(path, [root / 'Tests'], root)

    def test_an_article_linking_every_marked_test_passes(self) -> None:
        self.assertEqual(self.check(LINKED), [])

    def test_a_link_to_a_file_that_does_not_exist_fails(self) -> None:
        found = self.check(LINKED + '- Another. [M9Tests.Differs](../../Tests/M9Tests.cs)\n')
        self.assertEqual(found, ['doc/articles/rrf-differences.md:4: [M9Tests.Differs] names Tests/M9Tests.cs, '
                                 'which does not exist'])

    def test_a_link_to_a_fixture_or_test_that_does_not_exist_fails(self) -> None:
        for link in ('[M1Tests.Missing](../../Tests/M1Tests.cs)', '[M9Tests.Differs](../../Tests/M1Tests.cs)',
                     '[DdaRingTests.TestMissing](../../Native/DdaRingTests.cpp)'):
            with self.subTest(link=link):
                found = self.check(f'{LINKED}- Another. {link}\n')
                self.assertEqual(len(found), 1)
                self.assertIn('names a test', found[0])

    def test_a_linked_test_that_is_not_marked_fails(self) -> None:
        found = self.check(LINKED + '- Another. [M1Tests.Agrees](../../Tests/M1Tests.cs)\n')
        self.assertEqual(found, ['doc/articles/rrf-differences.md:4: [M1Tests.Agrees] links a test that is not marked '
                                 '[RrfDifference] (Tests/M1Tests.cs:17)'])

    def test_a_marked_test_that_no_bullet_links_fails(self) -> None:
        found = self.check('- A difference. [M1Tests.Differs](../../Tests/M1Tests.cs)\n')
        self.assertEqual(found, ['Tests/M1Tests.cs:14: M1Tests.DiffersByCase is marked [RrfDifference], but no bullet '
                                 'of doc/articles/rrf-differences.md links to it'])

    def test_a_marked_fixture_marks_each_of_its_tests_and_none_of_its_helpers(self) -> None:
        sources = {'M2Tests.cs': FIXTURE}
        self.assertEqual(self.check('- All of it. [M2Tests.First](../../Tests/M2Tests.cs), '
                                    '[M2Tests.Second](../../Tests/M2Tests.cs)\n', sources), [])
        found = self.check('- Some of it. [M2Tests.First](../../Tests/M2Tests.cs)\n', sources)
        self.assertEqual(len(found), 1)
        self.assertIn('M2Tests.Second is marked [RrfDifference]', found[0])

    def test_the_article_and_the_tests_agree(self) -> None:
        self.assertEqual(problems(), [])
