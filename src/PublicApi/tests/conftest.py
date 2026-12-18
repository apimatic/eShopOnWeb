from collections.abc import Iterator
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from public_api.app import create_app
from public_api.configuration import load_configuration


@pytest.fixture
def environ(tmp_path: Path) -> dict[str, str]:
    return {"APPDATA": str(tmp_path / "appdata"), "Database__Path": str(tmp_path / "eshop.db")}


@pytest.fixture
def client(environ: dict[str, str]) -> Iterator[TestClient]:
    with TestClient(create_app(load_configuration(environ))) as test_client:
        yield test_client
