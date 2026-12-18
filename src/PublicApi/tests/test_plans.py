from types import SimpleNamespace
from pathlib import Path

from fastapi.testclient import TestClient
from maxio_advanced_billing.core import UNSET

from public_api.app import create_app
from public_api.settings import Settings


class FakeProducts:
    def list_products(self, *, page: int, per_page: int):
        item = lambda handle, name: SimpleNamespace(product=SimpleNamespace(handle=handle, name=name))
        return [item("basic", "Basic"), item(UNSET, "Legacy")] if page == 1 else []


def test_lists_the_maxio_plans(tmp_path: Path) -> None:
    app = create_app(Settings(database_path=str(tmp_path / "eshop.db")))
    app.state.maxio_client = SimpleNamespace(products=FakeProducts(), close=lambda: None)
    with TestClient(app) as client:
        response = client.get("/api/plans")

    assert response.status_code == 200
    assert response.json() == {"plans": [{"handle": "basic", "name": "Basic"}, {"handle": None, "name": "Legacy"}]}
