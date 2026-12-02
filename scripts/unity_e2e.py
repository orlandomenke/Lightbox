#!/usr/bin/env python3
r"""Run the Unity link's end-to-end test against a real Unity Editor. Local-only.

    python3 scripts/unity_e2e.py            # build, then run the round trip
    python3 scripts/unity_e2e.py --fresh    # delete the fixture project first
    python3 scripts/unity_e2e.py --editor 6000.6.0b9
    python3 scripts/unity_e2e.py --sheets C:\path\to\sheets --grid hero.png=8x2

With --sheets, every PNG in that folder also goes round the trip (it is copied
into the fixture project, never into the repository), and a picture of how each
was sliced is written for a person to check -- the path is printed.

What it proves, and what it needs, is in docs/DESIGN-unity-link.md under
"The end-to-end test". In short: Unity 6.5 or later, an active licence, and
Unity's CLI 1.1 or later (`unity`). The fixture project is generated into
%LOCALAPPDATA%\Lightbox\unity-e2e\LightboxLinkE2E (never into the repository);
the first run creates it and spends a few minutes on Unity's first import.

The test (UnityLinkEndToEndTests) skips itself unless LIGHTBOX_UNITY_E2E=1,
which is how CI sees it. This script sets that, and treats a skip as a failure:
asked to run the round trip, it either runs it or says why it could not.
"""
from __future__ import annotations

import argparse
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROJECT = ROOT / "tests" / "Lightbox.App.Tests" / "Lightbox.App.Tests.csproj"
# Run through `dotnet`, not the apphost: an application-control policy can refuse an unsigned .exe in a build folder.
DLL_NAME = "Lightbox.App.Tests.dll"


def default_fixture() -> Path:
    base = os.environ.get("LOCALAPPDATA") or str(Path.home() / ".local" / "share")
    return Path(base) / "Lightbox" / "unity-e2e" / "LightboxLinkE2E"


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    ap.add_argument("--fresh", action="store_true",
                    help="delete the generated fixture project first (closes its Editor if one is open)")
    ap.add_argument("--editor", help="Unity Editor version to use, e.g. 6000.5.9f1 (default: newest 6.5+ release)")
    ap.add_argument("--project", type=Path, help="where the fixture project lives (default: %(default)s)",
                    default=None)
    ap.add_argument("--sheets", type=Path, help="also run every PNG in this folder round the trip")
    ap.add_argument("--grid", action="append", default=[], metavar="FILE=CxR",
                    help="slice a sheet that neither Unity nor Lightbox can cut as a CxR grid (repeatable)")
    ap.add_argument("--report", type=Path, help="where the slicing pictures go (default: beside the fixture)")
    ap.add_argument("--only-sheets", action="store_true", help="skip the made-up fixture; run only --sheets")
    ap.add_argument("--no-build", action="store_true", help="run the last build as it is")
    args = ap.parse_args()

    env = dict(os.environ, LIGHTBOX_UNITY_E2E="1")
    fixture = args.project or default_fixture()
    if args.project:
        env["LIGHTBOX_UNITY_E2E_PROJECT"] = str(args.project)
    if args.editor:
        env["LIGHTBOX_UNITY_EDITOR_VERSION"] = args.editor
    if args.sheets:
        env["LIGHTBOX_UNITY_E2E_SHEETS"] = str(args.sheets.resolve())
    if args.grid:
        env["LIGHTBOX_UNITY_E2E_GRIDS"] = ";".join(args.grid)
    if args.report:
        env["LIGHTBOX_UNITY_E2E_REPORT"] = str(args.report.resolve())

    if args.fresh and fixture.exists():
        # The same marker the test writes when it makes the project: without
        # it this folder is somebody's real game, and is never deleted.
        if not (fixture / ".lightbox-e2e-fixture").exists():
            print(f"Refusing to delete {fixture}: it has no .lightbox-e2e-fixture, so this test did not make it.",
                  file=sys.stderr)
            return 1
        unity = shutil.which("unity")
        if unity:
            subprocess.run([unity, "close", str(fixture), "--force", "--timeout", "60"],
                           capture_output=True, env=dict(env, UNITY_NON_INTERACTIVE="1"))
        print(f"Deleting the fixture project {fixture}")
        shutil.rmtree(fixture)

    if not args.no_build:
        print("Building the App test project...")
        # Quiet unless it fails: the app's own XAML warnings would bury the result.
        build = subprocess.run(["dotnet", "build", str(PROJECT), "-v", "q", "-nologo"], cwd=ROOT,
                               capture_output=True, text=True, encoding="utf-8", errors="replace")
        if build.returncode != 0:
            print(build.stdout + build.stderr)
            return build.returncode

    exe = ROOT / "tests" / "Lightbox.App.Tests" / "bin" / "Debug" / "net10.0" / DLL_NAME
    if not exe.exists():
        print(f"No test build at {exe}; run without --no-build.", file=sys.stderr)
        return 1

    print("Running the Unity link round trip (UnityLinkEndToEndTests)...", flush=True)
    # Without --sheets the real-sheet test has nothing to run on; leave it out
    # rather than report its skip as a failure.
    hero, sheets = "*.ARedrawnSpriteReachesTheTextureUnityLoadsAndNothingElseMoves", "*.EveryRealSheetSurvivesTheRoundTrip"
    # The exported-sheet importer (B511) and timing write-back (Q311) run with the made-up fixture.
    importer = "*.TheShippedImporterKeepsOrderAndIdentityAcrossAReimport"
    timing = "*.AHoldAndASwapReachTheClipUnityPlaysAndNothingElseMoves"
    # A sheet that starts empty and grows through the link (Q315).
    grow = "*.ASheetStartedEmptyGrowsInUnityAndNoEarlierSpriteMoves"
    base = ["-method", hero, "-method", importer, "-method", timing, "-method", grow]
    which = (["-method", sheets] if args.only_sheets
             else [*base, "-method", sheets] if args.sheets else base)
    run = subprocess.run(["dotnet", str(exe), *which, "-showLiveOutput"],
                         cwd=ROOT, env=env, capture_output=True, text=True, encoding="utf-8", errors="replace")
    out = run.stdout + run.stderr
    # The runner prints each output line twice (live, then in the summary);
    # the live lines carry the test's name and are the ones worth reading.
    for line in out.splitlines():
        if "[OUTPUT]" in line:
            print("  " + line.split("[OUTPUT]", 1)[1].strip())
        elif re.search(r"\[(FAIL|SKIP)\]|Assert|Exception|Expected|Actual|Stack Trace|\.cs\(\d+|TEST EXECUTION|Total:", line):
            print(line)

    summary = re.search(r"Total: (\d+), Errors: (\d+), Failed: (\d+), Skipped: (\d+)", out)
    if not summary:
        print("The test runner did not report a result.", file=sys.stderr)
        return run.returncode or 1
    total, errors, failed, skipped = map(int, summary.groups())
    if total == 0:
        print("No Unity end-to-end test matched.", file=sys.stderr)
        return 1
    if skipped:
        print("\nSKIPPED — the round trip did not run here; the reason is above.", file=sys.stderr)
        return 2
    if errors or failed:
        print("\nFAILED", file=sys.stderr)
        return 1
    print("\nPASSED: Unity -> Lightbox (MCP) -> write back -> Unity")
    return 0


if __name__ == "__main__":
    sys.exit(main())
