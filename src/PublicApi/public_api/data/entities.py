from uuid import uuid4

from sqlalchemy import ForeignKey, Numeric, String
from sqlalchemy.orm import Mapped, mapped_column, relationship

from public_api.data.database import Base


class CatalogBrand(Base):
    __tablename__ = "catalog_brands"

    id: Mapped[int] = mapped_column(primary_key=True)
    brand: Mapped[str] = mapped_column(String(100))


class CatalogType(Base):
    __tablename__ = "catalog_types"

    id: Mapped[int] = mapped_column(primary_key=True)
    type: Mapped[str] = mapped_column(String(100))


class CatalogItem(Base):
    __tablename__ = "catalog_items"

    id: Mapped[int] = mapped_column(primary_key=True)
    name: Mapped[str] = mapped_column(String(50))
    description: Mapped[str]
    price: Mapped[float] = mapped_column(Numeric(18, 2, asdecimal=False))
    picture_uri: Mapped[str | None]
    catalog_type_id: Mapped[int] = mapped_column(ForeignKey("catalog_types.id"))
    catalog_brand_id: Mapped[int] = mapped_column(ForeignKey("catalog_brands.id"))

    catalog_type: Mapped[CatalogType] = relationship()
    catalog_brand: Mapped[CatalogBrand] = relationship()


class ApplicationUser(Base):
    __tablename__ = "users"

    id: Mapped[str] = mapped_column(String(36), primary_key=True, default=lambda: str(uuid4()))
    user_name: Mapped[str] = mapped_column(String(256, collation="NOCASE"), unique=True)
    email: Mapped[str] = mapped_column(String(256))
    password_hash: Mapped[str]

    roles: Mapped[list["UserRole"]] = relationship(cascade="all, delete-orphan", lazy="selectin")

    @property
    def role_names(self) -> list[str]:
        return [user_role.role for user_role in self.roles]


class UserRole(Base):
    __tablename__ = "user_roles"

    user_id: Mapped[str] = mapped_column(ForeignKey("users.id"), primary_key=True)
    role: Mapped[str] = mapped_column(String(256), primary_key=True)
