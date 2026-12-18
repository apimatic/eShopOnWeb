from typing import Any
from urllib.parse import parse_qsl, urlencode

from fastapi import Request
from fastapi.dependencies.models import Dependant
from fastapi.routing import APIRoute
from pydantic import BaseModel, ConfigDict, model_validator
from pydantic.alias_generators import to_camel


class ApiModel(BaseModel):
    """A request or response body. Its JSON names are camelCase, as ASP.NET Core writes them, and a request's names
    are matched ignoring case, as ASP.NET Core binds them: clients of the C# app send `{"Username": ...}`."""

    model_config = ConfigDict(alias_generator=to_camel, validate_by_name=True, serialize_by_alias=True)

    @model_validator(mode="before")
    @classmethod
    def _bind_names_ignoring_case(cls, data: Any) -> Any:
        if not isinstance(data, dict):
            return data
        names: dict[str, str] = {}
        for name, field in cls.model_fields.items():
            names[name.lower()] = name
            if field.alias:
                names[field.alias.lower()] = field.alias
        return {names.get(str(key).lower(), key): value for key, value in data.items()}



def bind_query_names_ignoring_case(request: Request) -> None:
    """Matches query parameter names ignoring case, as ASP.NET Core binds them: `?PageSize=5` is `pageSize`.
    An app-wide dependency, so it runs before the endpoint reads its own query parameters."""
    route = request.scope.get("route")
    if not isinstance(route, APIRoute) or not request.scope.get("query_string"):
        return
    names = {field.alias.lower(): field.alias for field in _query_params(route.dependant)}
    pairs = parse_qsl(request.scope["query_string"].decode("latin-1"), keep_blank_values=True)
    if any(names.get(key.lower(), key) != key for key, _ in pairs):
        fixed = [(names.get(key.lower(), key), value) for key, value in pairs]
        request.scope["query_string"] = urlencode(fixed).encode("latin-1")
        request.__dict__.pop("_query_params", None)


def _query_params(dependant: Dependant) -> list:
    return [*dependant.query_params, *(p for d in dependant.dependencies for p in _query_params(d))]
