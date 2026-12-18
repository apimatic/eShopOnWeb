import json
from pathlib import Path

from public_api.configuration import load_configuration
from public_api.user_secrets import secrets_file


def test_an_environment_variable_overrides_appsettings_using_double_underscores(environ: dict[str, str]) -> None:
    configuration = load_configuration({**environ, "Database__Path": "elsewhere.db", "Maxio__BaseUrl": "http://mock"})

    assert configuration.get("Database:Path") == "elsewhere.db"
    assert configuration.get("maxio:baseurl") == "http://mock"
    assert configuration.section("Maxio") == {"BaseUrl": "http://mock"}


def test_user_secrets_sit_between_appsettings_and_the_environment(environ: dict[str, str]) -> None:
    path = secrets_file(environ=environ)
    path.parent.mkdir(parents=True)
    path.write_text(json.dumps({"Maxio:ApiKey": "from-secrets", "Maxio:Subdomain": "from-secrets"}))

    configuration = load_configuration({**environ, "MAXIO__SUBDOMAIN": "from-environment"})

    assert configuration.get("Maxio:ApiKey") == "from-secrets"
    assert configuration.get("Maxio:Subdomain") == "from-environment"


def test_the_secrets_file_is_outside_the_repository() -> None:
    repository = Path(__file__).resolve().parents[3]

    assert not secrets_file().is_relative_to(repository)
