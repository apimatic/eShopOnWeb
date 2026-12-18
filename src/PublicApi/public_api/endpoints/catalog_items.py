from math import ceil
from typing import Annotated

from fastapi import APIRouter, HTTPException, Query, Response, status
from sqlalchemy import func, select
from sqlalchemy.orm import Session

from public_api.api_model import ApiModel
from public_api.configuration import AppConfiguration, Configuration
from public_api.data.database import DbSession
from public_api.data.entities import CatalogBrand, CatalogItem, CatalogType
from public_api.errors import DuplicateError
from public_api.security import Administrator

router = APIRouter(prefix="/api/catalog-items", tags=["CatalogItemEndpoints"])

PICTURE_BASE_URL_PLACEHOLDER = "http://catalogbaseurltobereplaced"
DEFAULT_PICTURE_URI = "images\\products\\eCatalog-item-default.png"


class CatalogItemDto(ApiModel):
    id: int
    name: str
    description: str
    price: float
    picture_uri: str | None
    catalog_type_id: int
    catalog_brand_id: int


class ListPagedCatalogItemResponse(ApiModel):
    catalog_items: list[CatalogItemDto]
    page_count: int


class CatalogItemResponse(ApiModel):
    catalog_item: CatalogItemDto


class CreateCatalogItemRequest(ApiModel):
    catalog_brand_id: int
    catalog_type_id: int
    description: str
    name: str
    price: float
    picture_uri: str | None = None


class UpdateCatalogItemRequest(CreateCatalogItemRequest):
    id: int


class DeleteCatalogItemResponse(ApiModel):
    status: str = "Deleted"


@router.get("", summary="List catalog items (paged)")
def list_catalog_items(
    session: DbSession,
    configuration: AppConfiguration,
    page_size: Annotated[int, Query(alias="pageSize", ge=0)] = 0,
    page_index: Annotated[int, Query(alias="pageIndex", ge=0)] = 0,
    catalog_brand_id: Annotated[int | None, Query(alias="catalogBrandId")] = None,
    catalog_type_id: Annotated[int | None, Query(alias="catalogTypeId")] = None,
) -> ListPagedCatalogItemResponse:
    filters = []
    if catalog_brand_id is not None:
        filters.append(CatalogItem.catalog_brand_id == catalog_brand_id)
    if catalog_type_id is not None:
        filters.append(CatalogItem.catalog_type_id == catalog_type_id)

    total = session.scalar(select(func.count()).select_from(CatalogItem).where(*filters)) or 0
    query = select(CatalogItem).where(*filters).order_by(CatalogItem.id)
    if page_size > 0:
        query = query.offset(page_index * page_size).limit(page_size)
    items = session.scalars(query)

    page_count = ceil(total / page_size) if page_size > 0 else (1 if total else 0)
    return ListPagedCatalogItemResponse(
        catalog_items=[_to_dto(item, configuration) for item in items], page_count=page_count
    )


@router.get("/{catalog_item_id}", summary="Get a catalog item by id")
def get_catalog_item(catalog_item_id: int, session: DbSession, configuration: AppConfiguration) -> CatalogItemResponse:
    return CatalogItemResponse(catalog_item=_to_dto(_find(session, catalog_item_id), configuration))


@router.post("", status_code=status.HTTP_201_CREATED, summary="Creates a new catalog item")
def create_catalog_item(
    request: CreateCatalogItemRequest,
    response: Response,
    session: DbSession,
    configuration: AppConfiguration,
    _admin: Administrator,
) -> CatalogItemResponse:
    if session.scalar(select(CatalogItem.id).where(CatalogItem.name == request.name)) is not None:
        raise DuplicateError(f"A catalogItem with name {request.name} already exists")
    _require_brand_and_type(session, request.catalog_brand_id, request.catalog_type_id)

    item = CatalogItem(
        name=request.name,
        description=request.description,
        price=request.price,
        catalog_brand_id=request.catalog_brand_id,
        catalog_type_id=request.catalog_type_id,
        picture_uri=DEFAULT_PICTURE_URI,
    )
    session.add(item)
    session.commit()
    response.headers["Location"] = f"api/catalog-items/{item.id}"
    return CatalogItemResponse(catalog_item=_to_dto(item, configuration))


@router.put("", summary="Updates a catalog item")
def update_catalog_item(
    request: UpdateCatalogItemRequest, session: DbSession, configuration: AppConfiguration, _admin: Administrator
) -> CatalogItemResponse:
    item = _find(session, request.id)
    _require_brand_and_type(session, request.catalog_brand_id, request.catalog_type_id)
    item.name = request.name
    item.description = request.description
    item.price = request.price
    item.catalog_brand_id = request.catalog_brand_id
    item.catalog_type_id = request.catalog_type_id
    session.commit()
    return CatalogItemResponse(catalog_item=_to_dto(item, configuration))


@router.delete("/{catalog_item_id}", summary="Deletes a catalog item")
def delete_catalog_item(catalog_item_id: int, session: DbSession, _admin: Administrator) -> DeleteCatalogItemResponse:
    session.delete(_find(session, catalog_item_id))
    session.commit()
    return DeleteCatalogItemResponse()


def _find(session: Session, catalog_item_id: int) -> CatalogItem:
    item = session.get(CatalogItem, catalog_item_id)
    if item is None:
        raise HTTPException(status.HTTP_404_NOT_FOUND, f"Catalog item {catalog_item_id} does not exist.")
    return item


def _require_brand_and_type(session: Session, brand_id: int, type_id: int) -> None:
    if session.get(CatalogBrand, brand_id) is None:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"Catalog brand {brand_id} does not exist.")
    if session.get(CatalogType, type_id) is None:
        raise HTTPException(status.HTTP_400_BAD_REQUEST, f"Catalog type {type_id} does not exist.")


def _to_dto(item: CatalogItem, configuration: Configuration) -> CatalogItemDto:
    picture_uri = item.picture_uri
    if picture_uri:
        picture_uri = picture_uri.replace(PICTURE_BASE_URL_PLACEHOLDER, configuration.get("CatalogBaseUrl") or "")
    return CatalogItemDto(
        id=item.id,
        name=item.name,
        description=item.description,
        price=item.price,
        picture_uri=picture_uri,
        catalog_type_id=item.catalog_type_id,
        catalog_brand_id=item.catalog_brand_id,
    )
