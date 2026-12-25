#!/usr/bin/env python3
"""Fails when a filled setting or a key is found. Prints file and setting names, never values.

check_secrets.py source            check the files tracked by git (run it before the build)
check_secrets.py package <folder>  check a build that is about to be packaged
"""
import json
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
SECRET_NAME = re.compile(r"password|secret|token|key|username|account|credential|postgres|connectionstring", re.I)
# Settings that may be filled in the repository. The Application Insights keys have been public for years and only
# allow sending telemetry.
APP_INSIGHTS = r"(InstrumentationKey=)?(cb42b604-984b-41a3-97a5-444b012c0087|3df6ba2b-5da0-48c3-8b3d-162fd285f253|935b97a7-871d-4595-849d-cf99a5f716ca)(;[A-Za-z]+=[^;@]*)*"
ALLOWED = {
    "ConnectionStrings:FirstPointOutboundMessageURL": r"https://[a-z0-9.]+/[A-Za-z0-9/_]+",
    "ConnectionStrings:FirstPointOutboundMMSMessageURL": r"https://[a-z0-9.]+/[A-Za-z0-9/_]+",
    "ConnectionStrings:NonMmsFallback": r"[A-Za-z]{1,12}",
    "ApplicationInsights:InstrumentationKey": APP_INSIGHTS,
    "ApplicationInsights:ConnectionString": APP_INSIGHTS,
}
FORBIDDEN_FILE = re.compile(r"(^|/)(secrets\.json|\.env|[^/]*\.(env|pfx|p12|pem|key|publishsettings|pubxml\.user))$", re.I)


def filled(node, path=""):
    """Yields the names of settings that hold a value they may not hold."""
    items = node.items() if isinstance(node, dict) else enumerate(node) if isinstance(node, list) else None
    if items is not None:
        for key, value in items:
            yield from filled(value, f"{path}:{key}" if path else str(key))
    elif node not in (None, "") and not isinstance(node, bool):
        if path.startswith("ConnectionStrings:") or SECRET_NAME.search(path):
            if not re.fullmatch(ALLOWED.get(path, r"(?!)"), str(node)):
                yield path


def is_settings(path):
    return path.name.lower().startswith("appsettings") and path.name.lower().endswith(".json")


def check(folder, names, originals=None):
    problems = []
    for name in names:
        path = folder / name
        if FORBIDDEN_FILE.search(name):
            problems.append(f"{name}: this kind of file does not belong here")
        if is_settings(path):
            data = path.read_bytes()
            try:
                problems += [f"{name}: {setting} is filled" for setting in filled(json.loads(data.decode("utf-8-sig")))]
            except ValueError:
                problems.append(f"{name}: not readable as JSON")
            if originals is not None and data not in originals:
                problems.append(f"{name}: differs from every settings file in the repository")
    return problems


def tracked():
    out = subprocess.run(["git", "-C", ROOT, "ls-files", "-z"], capture_output=True, text=True, check=True).stdout
    return [name for name in out.split("\0") if name]


def main(args):
    if args == ["source"]:
        folder, problems = ROOT, check(ROOT, tracked())
    elif len(args) == 2 and args[0] == "package":
        folder = pathlib.Path(args[1]).resolve()
        names = [p.relative_to(folder).as_posix() for p in folder.rglob("*") if p.is_file()]
        if not any(is_settings(folder / name) for name in names):
            sys.exit("no settings file found, is this a build?")
        originals = {(ROOT / name).read_bytes() for name in tracked() if is_settings(ROOT / name)}
        problems = check(folder, names, originals)
    else:
        sys.exit(__doc__)
    for problem in problems:
        print("PROBLEM", problem)
    scan = subprocess.run(["gitleaks", "dir", str(folder) if args[0] == "package" else ".", "--no-banner", "--redact=100", "--verbose",
                           "--config", str(ROOT / ".gitleaks.toml"), "--gitleaks-ignore-path", str(ROOT)], cwd=ROOT)
    if problems or scan.returncode:
        sys.exit("Secrets check failed. Nothing may be uploaded.")
    print("no secrets found in", folder.name)


if __name__ == "__main__":
    main(sys.argv[1:])
