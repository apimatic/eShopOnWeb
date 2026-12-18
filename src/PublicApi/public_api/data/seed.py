"""The demo catalog and the two demo accounts, added to an empty database at startup."""

from sqlalchemy import select
from sqlalchemy.orm import Session

from public_api.data.entities import ApplicationUser, CatalogBrand, CatalogItem, CatalogType, UserRole
from public_api.security import ADMINISTRATORS, DEFAULT_PASSWORD, hash_password

PICTURE = "http://catalogbaseurltobereplaced/images/products/{}.png"


def seed_database(session: Session) -> None:
    if session.scalar(select(CatalogBrand.id).limit(1)) is None:
        session.add_all(_brands())
    if session.scalar(select(CatalogType.id).limit(1)) is None:
        session.add_all(_types())
    session.flush()
    if session.scalar(select(CatalogItem.id).limit(1)) is None:
        session.add_all(_items())
    _add_user(session, "demouser@microsoft.com", roles=[])
    _add_user(session, "admin@microsoft.com", roles=[ADMINISTRATORS])
    session.commit()


def _brands() -> list[CatalogBrand]:
    names = ["Azure", ".NET", "Visual Studio", "SQL Server", "Other"]
    return [CatalogBrand(id=index, brand=name) for index, name in enumerate(names, start=1)]


def _types() -> list[CatalogType]:
    names = ["Mug", "T-Shirt", "Sheet", "USB Memory Stick"]
    return [CatalogType(id=index, type=name) for index, name in enumerate(names, start=1)]


def _items() -> list[CatalogItem]:
    rows = [
        (2, 2, ".NET Bot Black Sweatshirt", 19.5),
        (1, 2, ".NET Black & White Mug", 8.50),
        (2, 5, "Prism White T-Shirt", 12),
        (2, 2, ".NET Foundation Sweatshirt", 12),
        (3, 5, "Roslyn Red Sheet", 8.5),
        (2, 2, ".NET Blue Sweatshirt", 12),
        (2, 5, "Roslyn Red T-Shirt", 12),
        (2, 5, "Kudu Purple Sweatshirt", 8.5),
        (1, 5, "Cup<T> White Mug", 12),
        (3, 2, ".NET Foundation Sheet", 12),
        (3, 2, "Cup<T> Sheet", 8.5),
        (2, 5, "Prism White TShirt", 12),
    ]
    return [
        CatalogItem(
            catalog_type_id=type_id,
            catalog_brand_id=brand_id,
            name=name,
            description=name,
            price=price,
            picture_uri=PICTURE.format(index),
        )
        for index, (type_id, brand_id, name, price) in enumerate(rows, start=1)
    ]


def _add_user(session: Session, user_name: str, roles: list[str]) -> None:
    if session.scalar(select(ApplicationUser.id).where(ApplicationUser.user_name == user_name)):
        return
    session.add(
        ApplicationUser(
            user_name=user_name,
            email=user_name,
            password_hash=hash_password(DEFAULT_PASSWORD),
            roles=[UserRole(role=role) for role in roles],
        )
    )
