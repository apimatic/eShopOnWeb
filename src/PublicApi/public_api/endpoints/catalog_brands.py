from fastapi import APIRouter
from sqlalchemy import select

from public_api.api_model import ApiModel
from public_api.data.database import DbSession
from public_api.data.entities import CatalogBrand

router = APIRouter(tags=["CatalogBrandEndpoints"])


class CatalogBrandDto(ApiModel):
    id: int
    name: str


class ListCatalogBrandsResponse(ApiModel):
    catalog_brands: list[CatalogBrandDto]


@router.get("/api/catalog-brands", summary="List catalog brands")
def list_catalog_brands(session: DbSession) -> ListCatalogBrandsResponse:
    brands = session.scalars(select(CatalogBrand).order_by(CatalogBrand.id))
    return ListCatalogBrandsResponse(catalog_brands=[CatalogBrandDto(id=b.id, name=b.brand) for b in brands])
