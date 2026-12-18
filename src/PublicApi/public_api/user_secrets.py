"""Secrets for local development, kept where `dotnet user-secrets` keeps them: in a JSON file under the user's
profile, outside the repository, named by `[tool.user-secrets] id` in pyproject.toml.

    uv run python -m public_api.user_secrets set Maxio:ApiKey <value>
    uv run python -m public_api.user_secrets list
    uv run python -m public_api.user_secrets remove Maxio:ApiKey
    uv run python -m public_api.user_secrets clear
"""

import argparse
import json
import os
import tomllib
from collections.abc import Mapping
from pathlib import Path
from typing import Any

from public_api import PROJECT_DIR


def secrets_file(project_dir: Path = PROJECT_DIR, environ: Mapping[str, str] = os.environ) -> Path:
    if os.name == "nt":
        root = Path(environ.get("APPDATA") or Path.home() / "AppData" / "Roaming") / "Microsoft" / "UserSecrets"
    else:
        root = Path.home() / ".microsoft" / "usersecrets"
    return root / _user_secrets_id(project_dir) / "secrets.json"


def read_user_secrets(project_dir: Path = PROJECT_DIR, environ: Mapping[str, str] = os.environ) -> dict[str, Any]:
    path = secrets_file(project_dir, environ)
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}


def write_user_secrets(secrets: dict[str, Any], project_dir: Path = PROJECT_DIR) -> Path:
    path = secrets_file(project_dir)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(secrets, indent=2), encoding="utf-8")
    return path


def _user_secrets_id(project_dir: Path) -> str:
    with open(project_dir / "pyproject.toml", "rb") as manifest:
        return tomllib.load(manifest)["tool"]["user-secrets"]["id"]


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(prog="python -m public_api.user_secrets", description=__doc__.split("\n\n")[0])
    commands = parser.add_subparsers(dest="command", required=True)
    set_command = commands.add_parser("set", help="set a secret")
    set_command.add_argument("key")
    set_command.add_argument("value")
    commands.add_parser("list", help="list the secrets' keys; values are not printed")
    remove_command = commands.add_parser("remove", help="remove a secret")
    remove_command.add_argument("key")
    commands.add_parser("clear", help="remove every secret")
    args = parser.parse_args(argv)

    secrets = read_user_secrets()
    if args.command == "list":
        for key in secrets:
            print(f"{key} = ******")
        return
    if args.command == "set":
        secrets[args.key] = args.value
    elif args.command == "remove":
        secrets.pop(args.key, None)
    else:
        secrets = {}
    print(f"Saved to {write_user_secrets(secrets)}")


if __name__ == "__main__":
    main()
