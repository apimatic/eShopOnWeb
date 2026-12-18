import pytest

from public_api.settings import Settings


def test_settings_come_from_environment_variables_of_the_same_name(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("DATABASE_PATH", "elsewhere.db")
    monkeypatch.setenv("PORT", "6001")

    settings = Settings()

    assert settings.database_path == "elsewhere.db"
    assert settings.port == 6001


def test_settings_have_defaults(monkeypatch: pytest.MonkeyPatch) -> None:
    for name in ("HOST", "PORT", "DATABASE_PATH", "CATALOG_BASE_URL"):
        monkeypatch.delenv(name, raising=False)

    assert Settings() == Settings(host="127.0.0.1", port=5099, database_path="data/eshop.db", catalog_base_url="")
