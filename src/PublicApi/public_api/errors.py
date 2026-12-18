"""Errors answer as the C# PublicApi's do.

- `HTTPException(status)` with no reason, as for 401, 403 and 404, and an unknown route or method, has an empty
  body, as ASP.NET Core leaves them.
- `HTTPException(<4xx>, "<reason>")` answers FastAPI's `{"detail": "<reason>"}`.
- A body or query parameter that does not validate answers 400 with ASP.NET Core's problem details; a path
  parameter that does not, 400 with an empty body, as minimal API binding does.
- `DuplicateError` answers 409, and any other exception 500, with `{"StatusCode": ..., "Message": ...}`, as the
  C# app's ExceptionMiddleware writes them.
"""

import logging
import secrets
from http import HTTPStatus

from fastapi import FastAPI, Request, Response, status
from fastapi.exception_handlers import http_exception_handler
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from starlette.exceptions import HTTPException as StarletteHTTPException

logger = logging.getLogger(__name__)


class DuplicateError(Exception):
    pass


class JsonResponse(JSONResponse):
    media_type = "application/json; charset=utf-8"


def add_error_handlers(app: FastAPI) -> None:
    @app.exception_handler(DuplicateError)
    async def duplicate(_request: Request, error: DuplicateError) -> JSONResponse:
        return _error_details(status.HTTP_409_CONFLICT, str(error))

    @app.exception_handler(StarletteHTTPException)
    async def http_error(request: Request, error: StarletteHTTPException) -> Response:
        if error.detail in (None, "", HTTPStatus(error.status_code).phrase):
            return Response(status_code=error.status_code, headers=error.headers)
        return await http_exception_handler(request, error)

    @app.exception_handler(RequestValidationError)
    async def invalid_request(_request: Request, error: RequestValidationError) -> Response:
        problems = error.errors()
        if any(problem["loc"][0] == "path" for problem in problems):
            return Response(status_code=status.HTTP_400_BAD_REQUEST)
        errors: dict[str, list[str]] = {}
        for problem in problems:
            for key, message in _describe(problem):
                errors.setdefault(key, []).append(message)
        return JSONResponse(
            {
                "type": "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                "title": "One or more validation errors occurred.",
                "status": status.HTTP_400_BAD_REQUEST,
                "errors": errors,
                "traceId": f"00-{secrets.token_hex(16)}-{secrets.token_hex(8)}-00",
            },
            status_code=status.HTTP_400_BAD_REQUEST,
            media_type="application/problem+json; charset=utf-8",
        )

    @app.exception_handler(Exception)
    async def unexpected(request: Request, error: Exception) -> JSONResponse:
        logger.exception("Unhandled error on %s %s", request.method, request.url.path, exc_info=error)
        return _error_details(status.HTTP_500_INTERNAL_SERVER_ERROR, str(error) or type(error).__name__)


def _error_details(status_code: int, message: str) -> JSONResponse:
    return JSONResponse({"StatusCode": status_code, "Message": message}, status_code=status_code)


def _describe(problem: dict) -> list[tuple[str, str]]:
    if problem["type"] == "json_invalid":
        return [("$", "The body is not valid JSON."), ("request", "The request field is required.")]
    name = str(problem["loc"][-1]) if len(problem["loc"]) > 1 else "request"
    name = name[:1].upper() + name[1:]
    if problem["type"] == "missing":
        return [(name, f"The {name} field is required.")]
    return [(name, f"The value '{problem.get('input')}' is not valid for {name}.")]
