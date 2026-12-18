import jwt
from fastapi.testclient import TestClient

from tests.support import ADMIN, SHOPPER, sign_in

NEW_ITEM = {"catalogBrandId": 1, "catalogTypeId": 1, "name": "Azure Mug", "description": "A mug", "price": 9.5}


def test_a_seeded_shopper_signs_in_with_the_csharp_field_names(client: TestClient) -> None:
    response = client.post("/api/authenticate", json={"Username": SHOPPER, "Password": "Pass@word1"})

    body = response.json()
    assert response.status_code == 200
    assert body["result"] is True
    assert body["token"]
    assert body["username"] == SHOPPER


def test_a_wrong_password_gets_no_token(client: TestClient) -> None:
    body = client.post("/api/authenticate", json={"username": SHOPPER, "password": "wrong"}).json()

    assert body["result"] is False
    assert body["token"] == ""


def test_staff_routes_refuse_a_caller_without_a_token(client: TestClient) -> None:
    response = client.post("/api/catalog-items", json=NEW_ITEM)

    assert response.status_code == 401
    assert response.headers["WWW-Authenticate"] == "Bearer"
    assert response.content == b""


def test_staff_routes_refuse_a_shopper(client: TestClient) -> None:
    response = client.post("/api/catalog-items", json=NEW_ITEM, headers=sign_in(client, SHOPPER))

    assert response.status_code == 403


def test_staff_routes_accept_an_administrator(client: TestClient) -> None:
    response = client.post("/api/catalog-items", json=NEW_ITEM, headers=sign_in(client, ADMIN))

    assert response.status_code == 201


def test_the_token_carries_the_csharp_claims(client: TestClient) -> None:
    def claims(user_name: str) -> dict:
        token = sign_in(client, user_name)["Authorization"].removeprefix("Bearer ")
        return jwt.decode(token, options={"verify_signature": False})

    admin, shopper = claims(ADMIN), claims(SHOPPER)

    assert (admin["unique_name"], admin["role"]) == (ADMIN, "Administrators")
    assert shopper["unique_name"] == SHOPPER and "role" not in shopper
    assert admin["exp"] - admin["nbf"] == 7 * 24 * 3600
