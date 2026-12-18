from fastapi import APIRouter
from sqlalchemy import select

from public_api.api_model import ApiModel
from public_api.data.database import DbSession
from public_api.data.entities import ApplicationUser
from public_api.security import create_token, verify_password

router = APIRouter(tags=["AuthEndpoints"])


class AuthenticateRequest(ApiModel):
    username: str
    password: str


class AuthenticateResponse(ApiModel):
    result: bool = False
    token: str = ""
    username: str = ""
    is_locked_out: bool = False
    is_not_allowed: bool = False
    requires_two_factor: bool = False


@router.post("/api/authenticate", summary="Authenticates a user")
def authenticate(request: AuthenticateRequest, session: DbSession) -> AuthenticateResponse:
    user = session.scalar(select(ApplicationUser).where(ApplicationUser.user_name == request.username))
    if user is None or not verify_password(request.password, user.password_hash):
        return AuthenticateResponse(username=request.username)
    return AuthenticateResponse(
        result=True, username=request.username, token=create_token(user.user_name, user.role_names)
    )
