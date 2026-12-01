#!/usr/bin/env python3
"""Turn TRX test reports into GitHub annotations.

Why this exists: a failed ``dotnet test`` writes its reasons into the console log, and
that log is served from blob storage. On a hosted runner that is fine, but it makes the
failure unreadable from anywhere that cannot reach that storage -- and it means a red
check gives a reviewer a link and nothing else.

Annotations are attached to the check run instead, so a failure states which test failed
and why, right on the pull request.

It also explains the *absence* of a report: a run that dies before writing a TRX leaves no
evidence at all, so the captured console log is echoed instead. That is what turned "the
unit tests fail in one second" into "the test logger name is invalid".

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

# How much of an assertion message or console log to put into one annotation. GitHub caps
# the size, and the useful part is always at the start.
MAX_MESSAGE = 900
MAX_CONSOLE_TAIL = 1800

# How many stack frames to keep. The innermost says what threw, the outer ones say who
# called it - and for a helper like the seeder, the caller is the whole diagnosis.
MAX_FRAMES = 6

# Lines in a captured console log that indicate a server-side failure. A test that gets a
# 500 only sees the status code; the exception behind it is written here by the API.
EXCEPTION_MARKERS = (
    "Exception",
    "Unhandled",
    "fail:",
    "diagnostic",
)


def escape(text: str) -> str:
    """Escape the characters GitHub uses to delimit workflow commands."""
    return text.replace("%", "%25").replace("\r", "").replace("\n", "%0A")


def application_frames(trace: str) -> list[str]:
    """Return the few innermost stack frames that are not from a framework.

    A message like "response status code does not indicate success: 500" says a request
    failed but not where. The innermost frame in this repository says what threw, and the
    ones just outside it say who called it - which is the part that identifies the bug when
    the throwing method is a shared helper.
    """
    skip = ("System.", "Microsoft.", "Xunit", "FluentAssertions", "Grpc.", "MediatR")

    frames: list[str] = []

    for raw in trace.splitlines():
        if len(frames) >= MAX_FRAMES:
            break

        frame = raw.strip()
        if not frame.startswith("at "):
            continue

        name, _, location = frame[3:].partition(" in ")
        name = name.strip()

        if name.startswith(skip):
            continue

        # Keep the file and line: "which call site" is the whole point. The path is long
        # and the same on every run, so only the file name survives.
        if location:
            short = location.strip().rsplit("/", 1)[-1].rsplit("\\", 1)[-1]
            frames.append(f"{name} @ {short}")
        else:
            frames.append(name)

    return frames


def annotations_from(trx_path: Path) -> list[str]:
    """Return one ``::error`` line per failing test in the report."""
    try:
        tree = ET.parse(trx_path)
    except (ET.ParseError, OSError) as error:
        # A corrupt or truncated report is worth reporting, not worth crashing over.
        return [f"::warning title=Unreadable TRX::{escape(f'{trx_path}: {error}')}"]

    lines: list[str] = []

    for result in tree.getroot().iter(f"{TRX_NS}UnitTestResult"):
        if result.get("outcome", "") not in FAILED_OUTCOMES:
            continue

        name = result.get("testName", "<unknown test>")

        message = ""
        trace = ""
        for node in result.iter(f"{TRX_NS}Message"):
            if node.text:
                message = " ".join(node.text.split())
                break

        for node in result.iter(f"{TRX_NS}StackTrace"):
            if node.text:
                trace = node.text
                break

        # Stack traces drown the actual assertion; the first line is the signal, but the
        # first frame from *our* code is what says where it came from. Framework frames
        # (System., Microsoft., xunit, FluentAssertions) are noise we skip over.
        message = message.split(" at ")[0][:MAX_MESSAGE]

        frames = application_frames(trace)
        if frames:
            message = f"{message} [{' <- '.join(frames)}]"[:MAX_MESSAGE]

        lines.append(f"::error title={escape(name)}::{escape(message)}")

    return lines


def emit_console_tail(log_path: Path) -> None:
    """Annotate the tail of a captured console log, which explains a silent failure."""
    try:
        raw = log_path.read_text(errors="replace")
    except OSError as error:
        print(f"::warning title=Unreadable log::{escape(f'{log_path}: {error}')}")
        return

    lines = [line.strip() for line in raw.splitlines() if line.strip()]

    if not lines:
        return

    # A server-side 500 surfaces in the test only as "status code does not indicate
    # success". The exception that caused it is logged here and nowhere else, so those
    # lines are worth more than the tail: the tail is usually the last request, not the
    # first failure.
    interesting = [
        line
        for line in lines
        if any(marker in line for marker in EXCEPTION_MARKERS)
    ]

    if interesting:
        excerpt = " / ".join(interesting[:40])[:MAX_CONSOLE_TAIL + 8000]
        print(f"::error title=Exceptions in {log_path}::{escape(excerpt)}")

    tail = " / ".join(lines[-15:])[:MAX_CONSOLE_TAIL]
    print(f"::error title=Output of {log_path}::{escape(tail)}")


def describe_missing_reports(directories: list[str]) -> None:
    """Explain why there was nothing to summarize, per directory."""
    for directory in directories:
        root = Path(directory)

        if not root.exists():
            print(f"::error title=Missing results::{directory} does not exist.")
            continue

        found = sorted(str(path.relative_to(root)) for path in root.rglob("*") if path.is_file())

        print(
            f"::warning title=No TRX in {directory}::"
            f"{len(found)} file(s): {', '.join(found[:20]) or '(none)'}"
        )

        for log_path in sorted(root.rglob("*.log")):
            emit_console_tail(log_path)


def main(argv: list[str]) -> int:
    directories = argv[1:]

    if not directories:
        print("usage: summarize-trx.py <results-directory> [more directories...]", file=sys.stderr)
        return 2

    trx_files = sorted(path for directory in directories for path in Path(directory).rglob("*.trx"))

    if not trx_files:
        describe_missing_reports(directories)
        return 0

    total = 0

    for trx_path in trx_files:
        lines = annotations_from(trx_path)

        if not lines:
            continue

        print(f"--- {trx_path} ({len(lines)} failure(s))")

        for line in lines:
            print(line)

        total += len(lines)

        # A report exists but no test passed as "failed", which means the failure was the
        # run itself (a crash, a bad filter). The console log says what happened.
        for log_path in sorted(trx_path.parent.rglob("*.log")):
            emit_console_tail(log_path)

    if total == 0:
        print(f"::warning title=No failing tests::{len(trx_files)} report(s), 0 failures recorded.")
        return 0

    print(f"::notice::{total} failing test(s) across {len(trx_files)} report(s).")

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
