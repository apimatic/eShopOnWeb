"""The app's settings, read from environment variables: the field `database_path` is the variable DATABASE_PATH,
matched ignoring case."""

from typing import Annotated

from fastapi import Depends, Request
from pydantic_settings import BaseSettings


class Settings(BaseSettings):
    host: str = "127.0.0.1"
    port: int = 5099
    database_path: str = "data/eshop.db"
    catalog_base_url: str = ""
    maxio_api_key: str = ""
    maxio_site_subdomain: str = ""
    maxio_environment: str = "us"


def get_settings(request: Request) -> Settings:
    return request.app.state.settings


AppSettings = Annotated[Settings, Depends(get_settings)]
