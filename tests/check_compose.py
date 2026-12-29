"""Compare the effective Compose models without contacting a Docker engine."""

import argparse
import difflib
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

ROOT = Path(__file__).resolve().parents[1]


def render(compose_file, env_file, profiles):
    command = [
        "docker", "compose", "--project-directory", str(ROOT),
        "--file", str(compose_file.resolve()), "--env-file", str(env_file),
    ]
    for profile in profiles:
        command.extend(("--profile", profile))
    # Compose gives ambient variables precedence over --env-file. Pass only
    # values used to find the CLI and its installation.
    env = {
        key: os.environ[key]
        for key in ("PATH", "HOME", "USERPROFILE", "SystemRoot")
        if key in os.environ
    }
    output = subprocess.check_output(
        [*command, "config", "--format", "json"], env=env, text=True
    )
    # Top-level x-* keys are Compose extensions, including YAML anchor templates.
    model = {key: value for key, value in json.loads(output).items() if not key.startswith("x-")}
    return (json.dumps(model, sort_keys=True, indent=2) + "\n").splitlines(keepends=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("published", type=Path)
    parser.add_argument("--reference", type=Path, default=ROOT / "docker-compose.yml")
    args = parser.parse_args()
    matches = True
    with TemporaryDirectory() as directory:
        defaults = Path(directory) / "defaults.env"
        defaults.touch()
        for env_file in (defaults, ROOT / "tests" / "compose-overrides.env"):
            for profiles in ((), ("*",)):
                scenario = f"{env_file.name}, {'all' if profiles else 'default'} profiles"
                expected = render(args.reference, env_file, profiles)
                actual = render(args.published, env_file, profiles)
                if expected == actual:
                    print(f"Compose models match ({scenario})")
                    continue
                matches = False
                print(f"Compose models differ ({scenario})")
                print("".join(difflib.unified_diff(
                    expected, actual, fromfile=str(args.reference), tofile=str(args.published)
                )), end="")
    return 0 if matches else 1


if __name__ == "__main__":
    raise SystemExit(main())
