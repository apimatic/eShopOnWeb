from collections.abc import AsyncIterator
from contextlib import asynccontextmanager

from fastapi import FastAPI
from sqlalchemy.orm import sessionmaker

from public_api.configuration import Configuration, load_configuration
from public_api.data import entities  # noqa: F401  (registers the tables)
from public_api.data.database import Base, create_database_engine
from public_api.data.seed import seed_database
from public_api.endpoints import auth, catalog_brands, catalog_items, catalog_types
from public_api.errors import add_error_handlers


def create_app(configuration: Configuration | None = None) -> FastAPI:
    configuration = configuration or load_configuration()
    engine = create_database_engine(configuration)
    session_factory = sessionmaker(engine, expire_on_commit=False)

    @asynccontextmanager
    async def lifespan(_app: FastAPI) -> AsyncIterator[None]:
        Base.metadata.create_all(engine)
        with session_factory() as session:
            seed_database(session)
        yield
        engine.dispose()

    app = FastAPI(title="eShopOnWeb PublicApi", version="v1", lifespan=lifespan)
    app.state.configuration = configuration
    app.state.session_factory = session_factory
    add_error_handlers(app)
    for endpoints in (auth, catalog_brands, catalog_types, catalog_items):
        app.include_router(endpoints.router)
    return app
