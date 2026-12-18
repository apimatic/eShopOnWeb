from fastapi.testclient import TestClient

from public_api.security import DEFAULT_PASSWORD

SHOPPER = "demouser@microsoft.com"
ADMIN = "admin@microsoft.com"


def sign_in(client: TestClient, user_name: str) -> dict[str, str]:
    response = client.post("/api/authenticate", json={"Username": user_name, "Password": DEFAULT_PASSWORD})
    return {"Authorization": f"Bearer {response.json()['token']}"}
