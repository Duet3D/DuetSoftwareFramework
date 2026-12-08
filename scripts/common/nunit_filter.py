# pyright: strict
"""What the unit and system commands of scripts/test.py share in composing an NUnit test filter."""

from __future__ import annotations

from collections.abc import Sequence

# The category [RrfDifference] adds (src/TestShared/RrfDifferenceAttribute.cs)
RRF_DIFFERENCE = 'RrfDifference'


def all_of(parts: Sequence[str]) -> str | None:
    """The tests every part selects. Each part is parenthesised when there are several, because it may be
    a disjunction, which the conjunction joining them would otherwise bind tighter than."""
    if len(parts) < 2:
        return parts[0] if parts else None
    return '&'.join(f'({part})' for part in parts)
