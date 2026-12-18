"""The Maxio Advanced Billing client, built once from the settings MAXIO_API_KEY, MAXIO_SITE_SUBDOMAIN and
MAXIO_ENVIRONMENT. Maxio's Basic auth takes the API key as the username and any password."""

from typing import Annotated, cast

from fastapi import Depends, Request
from maxio_advanced_billing import MaxioAdvancedBillingClient
from maxio_advanced_billing.core import BasicAuthCredentials
from maxio_advanced_billing.server import Environment

from public_api.settings import Settings


def create_maxio_client(settings: Settings) -> MaxioAdvancedBillingClient:
    environment = settings.maxio_environment.strip().lower() or "us"
    if environment not in ("us", "eu"):
        raise ValueError(f"MAXIO_ENVIRONMENT must be 'us' or 'eu', not {settings.maxio_environment!r}")
    site = {"site": settings.maxio_site_subdomain} if settings.maxio_site_subdomain else {}
    return MaxioAdvancedBillingClient(
        environment=cast(Environment, environment),
        server_config={"production": {environment: site}},  # type: ignore[misc]
        basic_auth=BasicAuthCredentials(username=settings.maxio_api_key, password="x"),
    )


def get_maxio_client(request: Request) -> MaxioAdvancedBillingClient:
    return request.app.state.maxio_client


MaxioClient = Annotated[MaxioAdvancedBillingClient, Depends(get_maxio_client)]
