"""The app's SQLite database, at the `Database:Path` setting (relative paths are under src/PublicApi).

Tables are created from the entities at startup. Changing a table that already exists needs a new database:
delete the file and start the app again.
"""

from collections.abc import Iterator
from pathlib import Path
from typing import Annotated

from fastapi import Depends, Request
from sqlalchemy import Engine, create_engine, event
from sqlalchemy.orm import DeclarativeBase, Session

from public_api import PROJECT_DIR
from public_api.configuration import Configuration

DEFAULT_PATH = "data/eshop.db"
BUSY_TIMEOUT_SECONDS = 30


class Base(DeclarativeBase):
    pass


def create_database_engine(configuration: Configuration) -> Engine:
    path = Path(configuration.get("Database:Path") or DEFAULT_PATH)
    if not path.is_absolute():
        path = PROJECT_DIR / path
    path.parent.mkdir(parents=True, exist_ok=True)
    engine = create_engine(f"sqlite:///{path}", connect_args={"timeout": BUSY_TIMEOUT_SECONDS})
    event.listen(engine, "connect", _configure_connection)
    return engine


def _configure_connection(connection, _record) -> None:
    cursor = connection.cursor()
    cursor.execute("PRAGMA foreign_keys = ON")
    cursor.execute("PRAGMA journal_mode = WAL")
    cursor.close()


def get_session(request: Request) -> Iterator[Session]:
    with request.app.state.session_factory() as session:
        yield session


DbSession = Annotated[Session, Depends(get_session)]
