"""Settings, read the way ASP.NET Core reads them, so that a key such as `Maxio:ApiKey` means the same here.

Sources, a later one winning: `appsettings.json`, the user-secrets store (see `user_secrets.py`), then
environment variables. Keys ignore case, and an environment variable spells `:` as `__` (`Maxio__ApiKey`).
"""

import json
import os
from collections.abc import Mapping
from pathlib import Path
from typing import Annotated, Any

from fastapi import Depends, Request

from public_api import PROJECT_DIR
from public_api.user_secrets import read_user_secrets

SEPARATOR = ":"
ENVIRONMENT_SEPARATOR = "__"


class Configuration:
    def __init__(self, *sources: Mapping[str, str]) -> None:
        self._entries: dict[str, tuple[str, str]] = {}
        for source in sources:
            for key, value in source.items():
                self._entries[key.lower()] = (key, value)

    def get(self, key: str, default: str | None = None) -> str | None:
        entry = self._entries.get(key.lower())
        return entry[1] if entry else default

    def require(self, key: str) -> str:
        value = self.get(key)
        if not value:
            raise KeyError(f"The setting {key} is missing or empty.")
        return value

    def section(self, name: str) -> dict[str, str]:
        prefix = name.lower() + SEPARATOR
        return {
            key[len(prefix):]: value
            for lowered, (key, value) in self._entries.items()
            if lowered.startswith(prefix)
        }


def load_configuration(
    environ: Mapping[str, str] = os.environ, project_dir: Path = PROJECT_DIR
) -> Configuration:
    return Configuration(
        flatten(_read_json(project_dir / "appsettings.json")),
        flatten(read_user_secrets(project_dir, environ)),
        {key.replace(ENVIRONMENT_SEPARATOR, SEPARATOR): value for key, value in environ.items()},
    )


def flatten(node: Any, prefix: str = "") -> dict[str, str]:
    if isinstance(node, dict):
        children = node.items()
    elif isinstance(node, list):
        children = enumerate(node)
    else:
        return {prefix: "" if node is None else str(node)}
    flat: dict[str, str] = {}
    for key, child in children:
        flat.update(flatten(child, f"{prefix}{SEPARATOR}{key}" if prefix else str(key)))
    return flat


def _read_json(path: Path) -> Any:
    return json.loads(path.read_text(encoding="utf-8")) if path.exists() else {}


def get_configuration(request: Request) -> Configuration:
    return request.app.state.configuration


AppConfiguration = Annotated[Configuration, Depends(get_configuration)]
