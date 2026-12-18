from collections.abc import Iterator
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from public_api.app import create_app
from public_api.settings import Settings


@pytest.fixture
def client(tmp_path: Path) -> Iterator[TestClient]:
    with TestClient(create_app(Settings(database_path=str(tmp_path / "eshop.db")))) as test_client:
        yield test_client
