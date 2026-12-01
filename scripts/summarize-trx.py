#!/usr/bin/env python3
"""Turn TRX test reports into GitHub annotations.

Why this exists: a failed ``dotnet test`` writes its reasons into the console log, and
that log is served from blob storage. On a hosted runner that is fine, but it makes the
failure unreadable from anywhere that cannot reach that storage -- and it means a red
check gives a reviewer a link and nothing else.

Annotations are attached to the check run instead, so a failure states which test failed
and why, right on the pull request.

Usage:
    python3 scripts/summarize-trx.py artifacts/unit-tests artifacts/api-tests

Exits 0 even when there are failures: the job has already failed at that point, and this
step exists to explain it, not to decide it.
"""

from __future__ import annotations

import sys
import xml.etree.ElementTree as ET
from pathlib import Path

TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"
FAILED_OUTCOMES = {"Failed", "Error", "Timeout"}


def escape(text: str) -> str:
    """Escape the characters GitHub uses to delimit workflow commands."""
    return (
        text.replace("%", "%25")
        .replace("\r", "")
        .replace("\n", "%0A")
    )


def annotations_from(trx_path: Path) -> list[str]:
    """Return one ``::error`` line per failing test in the report."""
    lines: list[str] = []

    try:
        tree = ET.parse(trx_path)
    except (ET.ParseError, OSError) as error:
        # A corrupt or truncated report is worth reporting, not worth crashing over.
        return [f"::warning title=Unreadable TRX::{escape(f'{trx_path}: {error}')}"]

    for result in tree.getroot().iter(f"{TRX_NS}UnitTestResult"):
        outcome = result.get("outcome", "")

        if outcome not in FAILED_OUTCOMES:
            continue

        name = result.get("testName", "<unknown test>")

        message = ""
        for node in result.iter(f"{TRX_NS}Message"):
            if node.text:
                message = " ".join(node.text.split())
                break

        # Stack traces drown the actual assertion; the first line is the signal.
        message = message.split(" at ")[0][:900]

        lines.append(f"::error title={escape(name)}::{escape(message)}")

    return lines


def main(argv: list[str]) -> int:
    if len(argv) < 2:
        print("usage: summarize-trx.py <results-directory> [more directories...]", file=sys.stderr)
        return 2

    trx_files = sorted(
        path
        for directory in argv[1:]
        for path in Path(directory).rglob("*.trx")
    )

    if not trx_files:
        # Say what *is* there: "no reports" alone leaves the reader unable to tell an
        # empty directory from a missing one, or from a test run that never started.
        for directory in argv[1:]:
            root = Path(directory)

            if not root.exists():
                print(f"::error title=Missing results::{directory} does not exist.")
                continue

            found = sorted(str(path.relative_to(root)) for path in root.rglob("*") if path.is_file())
            print(
                f"::warning title=No TRX in {directory}::"
                f"{len(found)} file(s): {', '.join(found[:20]) or '(none)'}"
            )

            # A run that produced no TRX at all usually died before executing a test. Its
            # console output is the only explanation available, and the job log is not
            # always reachable, so echo the tail into the annotation.
            emit_console_tail(root)

        return 0


def emit_console_tail(directory: Path) -> None:
    """Annotate the tail of any captured console log, which explains a silent failure."""
    for log_path in sorted(directory.rglob("*.log")):
        try:
            lines = [line.rstrip() for line in log_path.read_text(errors="replace").splitlines() if line.strip()]
        except OSError as error:
            print(f"::warning title=Unreadable log::{escape(f'{log_path}: {error}')}")
            continue

        tail = " / ".join(line.strip() for line in lines[-15:])[:1800]
        print(f"::error title=Output of {log_path}::{escape(tail)}")

    total = 0

    for trx_path in trx_files:
        lines = annotations_from(trx_path)

        if not lines:
            continue

        print(f"--- {trx_path} ({len(lines)} failure(s))")

        for line in lines:
            print(line)

        total += len(lines)

    print(f"::notice::{total} failing test(s) across {len(trx_files)} report(s).")

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
