"""Passwords, the JWT that POST /api/authenticate issues, and the caller's identity and roles from that token.

An endpoint takes `user: AuthenticatedUser` to need a signed-in caller, or `admin: Administrator` to need the
Administrators role; the caller's identity is `user.user_name`.
"""

import base64
import hashlib
import hmac
import secrets
from collections.abc import Callable, Iterable
from dataclasses import dataclass
from datetime import UTC, datetime, timedelta
from typing import Annotated

import jwt
from fastapi import Depends, HTTPException, status
from fastapi.security import HTTPAuthorizationCredentials, HTTPBearer

ADMINISTRATORS = "Administrators"
DEFAULT_PASSWORD = "Pass@word1"
JWT_SECRET_KEY = "SecretKeyOfDoomThatMustBeAMinimumNumberOfBytes"
JWT_ALGORITHM = "HS256"
TOKEN_LIFETIME = timedelta(days=7)

_PASSWORD_HASH = "pbkdf2_sha512"
_PASSWORD_ITERATIONS = 100_000


def hash_password(password: str) -> str:
    salt = secrets.token_bytes(16)
    digest = _derive(password, salt, _PASSWORD_ITERATIONS)
    return f"{_PASSWORD_HASH}${_PASSWORD_ITERATIONS}${_encode(salt)}${_encode(digest)}"


def verify_password(password: str, password_hash: str) -> bool:
    _, iterations, salt, expected = password_hash.split("$")
    return hmac.compare_digest(_derive(password, _decode(salt), int(iterations)), _decode(expected))


def _derive(password: str, salt: bytes, iterations: int) -> bytes:
    return hashlib.pbkdf2_hmac("sha512", password.encode(), salt, iterations, dklen=32)


def create_token(user_name: str, roles: Iterable[str]) -> str:
    """The claims the C# app's token carries: `unique_name`, and `role` once per role (a string for one)."""
    now = datetime.now(UTC)
    claims: dict[str, object] = {"unique_name": user_name}
    role_names = sorted(roles)
    if role_names:
        claims["role"] = role_names[0] if len(role_names) == 1 else role_names
    claims |= {"nbf": now, "exp": now + TOKEN_LIFETIME, "iat": now}
    return jwt.encode(claims, JWT_SECRET_KEY, algorithm=JWT_ALGORITHM)


@dataclass(frozen=True)
class CurrentUser:
    user_name: str
    roles: frozenset[str]

    def is_in_role(self, role: str) -> bool:
        return role in self.roles


_bearer = HTTPBearer(auto_error=False)


def get_current_user(
    credentials: Annotated[HTTPAuthorizationCredentials | None, Depends(_bearer)],
) -> CurrentUser:
    if credentials is None:
        raise _unauthorized("Bearer")
    token = credentials.credentials
    try:
        claims = jwt.decode(token, JWT_SECRET_KEY, algorithms=[JWT_ALGORITHM], options={"require": ["exp"]})
    except jwt.ExpiredSignatureError:
        expired = datetime.fromtimestamp(jwt.decode(token, options={"verify_signature": False})["exp"], UTC)
        raise _unauthorized(
            f"Bearer error=\"invalid_token\", error_description=\"The token expired at '{expired:%m/%d/%Y %H:%M:%S}'\""
        ) from None
    except jwt.InvalidSignatureError:
        raise _unauthorized('Bearer error="invalid_token", error_description="The signature key was not found"') from None
    except jwt.InvalidTokenError:
        raise _unauthorized('Bearer error="invalid_token"') from None
    if not isinstance(claims.get("unique_name"), str):
        raise _unauthorized('Bearer error="invalid_token"')
    roles = claims.get("role", [])
    return CurrentUser(user_name=claims["unique_name"], roles=frozenset([roles] if isinstance(roles, str) else roles))


AuthenticatedUser = Annotated[CurrentUser, Depends(get_current_user)]


def require_role(role: str) -> Callable[[CurrentUser], CurrentUser]:
    def dependency(user: AuthenticatedUser) -> CurrentUser:
        if not user.is_in_role(role):
            raise HTTPException(status.HTTP_403_FORBIDDEN)
        return user

    return dependency


Administrator = Annotated[CurrentUser, Depends(require_role(ADMINISTRATORS))]


def _unauthorized(challenge: str) -> HTTPException:
    return HTTPException(status.HTTP_401_UNAUTHORIZED, headers={"WWW-Authenticate": challenge})


def _encode(raw: bytes) -> str:
    return base64.b64encode(raw).decode()


def _decode(text: str) -> bytes:
    return base64.b64decode(text)
