from typing import Any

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
