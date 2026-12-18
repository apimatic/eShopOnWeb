import logging

from fastapi import APIRouter, HTTPException
from maxio_advanced_billing.core import UNSET, ApiError, AuthSchemeError, ResponseDecodeError, SdkConnectionError

from public_api.api_model import ApiModel
from public_api.maxio import MaxioClient

logger = logging.getLogger(__name__)
router = APIRouter(tags=["PlanEndpoints"])

PAGE_SIZE = 200


class PlanDto(ApiModel):
    handle: str | None
    name: str


class ListPlansResponse(ApiModel):
    plans: list[PlanDto]


@router.get("/api/plans", summary="List the plans on the Maxio site")
def list_plans(maxio: MaxioClient) -> ListPlansResponse:
    plans: list[PlanDto] = []
    try:
        page = 1
        while True:
            products = maxio.products.list_products(page=page, per_page=PAGE_SIZE)
            for response in products:
                product = response.product
                if product is UNSET or product.name is UNSET:
                    raise HTTPException(502, "Maxio returned a plan without a name")
                handle = product.handle
                plans.append(PlanDto(handle=None if handle is UNSET else handle, name=product.name))
            if len(products) < PAGE_SIZE:
                return ListPlansResponse(plans=plans)
            page += 1
    except ApiError as e:
        logger.error("Maxio answered %s listing plans", e.status_code)
        raise HTTPException(502, "Maxio refused the request") from e
    except AuthSchemeError as e:
        logger.error("Maxio credentials are not usable")
        raise HTTPException(502, "Maxio credentials are not usable") from e
    except ResponseDecodeError as e:
        raise HTTPException(502, "Maxio sent an unreadable response") from e
    except SdkConnectionError as e:
        raise HTTPException(504, "Maxio did not answer") from e
