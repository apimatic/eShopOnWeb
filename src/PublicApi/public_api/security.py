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
    now = datetime.now(UTC)
    claims = {"sub": user_name, "role": sorted(roles), "iat": now, "exp": now + TOKEN_LIFETIME}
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
        raise _unauthorized("Sign in first, and send the token from POST /api/authenticate as a Bearer token.")
    try:
        claims = jwt.decode(
            credentials.credentials, JWT_SECRET_KEY, algorithms=[JWT_ALGORITHM], options={"require": ["sub", "exp"]}
        )
    except jwt.InvalidTokenError:
        raise _unauthorized("The bearer token is not valid, or it has expired.") from None
    return CurrentUser(user_name=claims["sub"], roles=frozenset(claims.get("role", [])))


AuthenticatedUser = Annotated[CurrentUser, Depends(get_current_user)]


def require_role(role: str) -> Callable[[CurrentUser], CurrentUser]:
    def dependency(user: AuthenticatedUser) -> CurrentUser:
        if not user.is_in_role(role):
            raise HTTPException(status.HTTP_403_FORBIDDEN, f"This needs the {role} role.")
        return user

    return dependency


Administrator = Annotated[CurrentUser, Depends(require_role(ADMINISTRATORS))]


def _unauthorized(message: str) -> HTTPException:
    return HTTPException(status.HTTP_401_UNAUTHORIZED, message, headers={"WWW-Authenticate": "Bearer"})


def _encode(raw: bytes) -> str:
    return base64.b64encode(raw).decode()


def _decode(text: str) -> bytes:
    return base64.b64decode(text)
