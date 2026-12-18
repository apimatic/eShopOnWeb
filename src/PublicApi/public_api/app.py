from collections.abc import AsyncIterator
from contextlib import asynccontextmanager

from fastapi import Depends, FastAPI
from sqlalchemy.orm import sessionmaker

from public_api.api_model import bind_query_names_ignoring_case
from public_api.data import entities  # noqa: F401  (registers the tables)
from public_api.data.database import Base, create_database_engine
from public_api.data.seed import seed_database
from public_api.endpoints import auth, catalog_brands, catalog_items, catalog_types, plans
from public_api.errors import JsonResponse, add_error_handlers
from public_api.maxio import create_maxio_client
from public_api.settings import Settings


def create_app(settings: Settings | None = None) -> FastAPI:
    settings = settings or Settings()
    engine = create_database_engine(settings)
    session_factory = sessionmaker(engine, expire_on_commit=False)

    @asynccontextmanager
    async def lifespan(_app: FastAPI) -> AsyncIterator[None]:
        Base.metadata.create_all(engine)
        with session_factory() as session:
            seed_database(session)
        yield
        engine.dispose()
        _app.state.maxio_client.close()

    app = FastAPI(
        title="eShopOnWeb PublicApi", version="v1", lifespan=lifespan, default_response_class=JsonResponse,
        dependencies=[Depends(bind_query_names_ignoring_case)],
    )
    app.state.settings = settings
    app.state.session_factory = session_factory
    app.state.maxio_client = create_maxio_client(settings)
    add_error_handlers(app)
    for endpoints in (auth, catalog_brands, catalog_types, catalog_items, plans):
        app.include_router(endpoints.router)
    return app
