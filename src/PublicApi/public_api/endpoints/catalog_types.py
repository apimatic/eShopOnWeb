from fastapi import APIRouter
from sqlalchemy import select

from public_api.api_model import ApiModel
from public_api.data.database import DbSession
from public_api.data.entities import CatalogType

router = APIRouter(tags=["CatalogTypeEndpoints"])


class CatalogTypeDto(ApiModel):
    id: int
    name: str


class ListCatalogTypesResponse(ApiModel):
    catalog_types: list[CatalogTypeDto]


@router.get("/api/catalog-types", summary="List catalog types")
def list_catalog_types(session: DbSession) -> ListCatalogTypesResponse:
    types = session.scalars(select(CatalogType).order_by(CatalogType.id))
    return ListCatalogTypesResponse(catalog_types=[CatalogTypeDto(id=t.id, name=t.type) for t in types])
