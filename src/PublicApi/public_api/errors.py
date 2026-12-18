"""Every error answers with the same JSON body: {"statusCode": 409, "message": "..."}.

Raise `HTTPException(status, message)` for a request the app cannot carry out, or `DuplicateError` (409).
"""

import logging

from fastapi import FastAPI, Request, status
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from starlette.exceptions import HTTPException as StarletteHTTPException

logger = logging.getLogger(__name__)


class DuplicateError(Exception):
    pass


def error_response(status_code: int, message: str, headers: dict[str, str] | None = None) -> JSONResponse:
    return JSONResponse({"statusCode": status_code, "message": message}, status_code=status_code, headers=headers)


def add_error_handlers(app: FastAPI) -> None:
    @app.exception_handler(DuplicateError)
    async def duplicate(_request: Request, error: DuplicateError) -> JSONResponse:
        return error_response(status.HTTP_409_CONFLICT, str(error))

    @app.exception_handler(StarletteHTTPException)
    async def http_error(_request: Request, error: StarletteHTTPException) -> JSONResponse:
        return error_response(error.status_code, str(error.detail), error.headers)

    @app.exception_handler(RequestValidationError)
    async def invalid_request(_request: Request, error: RequestValidationError) -> JSONResponse:
        return error_response(status.HTTP_400_BAD_REQUEST, "; ".join(map(_describe, error.errors())))

    @app.exception_handler(Exception)
    async def unexpected(request: Request, error: Exception) -> JSONResponse:
        logger.exception("Unhandled error on %s %s", request.method, request.url.path, exc_info=error)
        return error_response(status.HTTP_500_INTERNAL_SERVER_ERROR, "An unexpected error occurred.")


def _describe(problem: dict) -> str:
    if problem["type"] == "json_invalid":
        return "The body is not valid JSON."
    field = ".".join(map(str, problem["loc"][1:]))
    return f"{field}: {problem['msg']}" if field else problem["msg"]
