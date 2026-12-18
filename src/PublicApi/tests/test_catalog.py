from fastapi.testclient import TestClient

from tests.support import ADMIN, sign_in


def test_lists_the_seeded_brands_and_types(client: TestClient) -> None:
    brands = client.get("/api/catalog-brands").json()["catalogBrands"]
    types = client.get("/api/catalog-types").json()["catalogTypes"]

    assert [brand["name"] for brand in brands] == ["Azure", ".NET", "Visual Studio", "SQL Server", "Other"]
    assert len(types) == 4


def test_pages_and_filters_items(client: TestClient) -> None:
    page = client.get("/api/catalog-items", params={"pageSize": 5, "pageIndex": 2}).json()
    dotnet = client.get("/api/catalog-items", params={"catalogBrandId": 2}).json()

    assert len(page["catalogItems"]) == 2
    assert page["pageCount"] == 3
    assert {item["catalogBrandId"] for item in dotnet["catalogItems"]} == {2}


def test_an_administrator_creates_updates_and_deletes_an_item(client: TestClient) -> None:
    admin = sign_in(client, ADMIN)
    new_item = {"catalogBrandId": 1, "catalogTypeId": 1, "name": "Azure Mug", "description": "A mug", "price": 9.5}

    created = client.post("/api/catalog-items", json=new_item, headers=admin)
    item_id = created.json()["catalogItem"]["id"]
    updated = client.put("/api/catalog-items", json={**new_item, "id": item_id, "price": 11}, headers=admin)
    deleted = client.delete(f"/api/catalog-items/{item_id}", headers=admin)

    assert created.headers["Location"] == f"api/catalog-items/{item_id}"
    assert updated.json()["catalogItem"]["price"] == 11
    assert deleted.json() == {"status": "Deleted"}
    assert client.get(f"/api/catalog-items/{item_id}").status_code == 404



def test_query_names_match_ignoring_case(client: TestClient) -> None:
    page = client.get("/api/catalog-items?PageSize=3&PAGEINDEX=1").json()

    assert [item["id"] for item in page["catalogItems"]] == [4, 5, 6]


def test_a_duplicate_name_is_a_conflict(client: TestClient) -> None:
    existing = {"catalogBrandId": 2, "catalogTypeId": 2, "name": "Roslyn Red T-Shirt", "description": "x", "price": 1}

    response = client.post("/api/catalog-items", json=existing, headers=sign_in(client, ADMIN))

    assert response.status_code == 409
    assert response.json() == {"StatusCode": 409, "Message": "A catalogItem with name Roslyn Red T-Shirt already exists"}


def test_an_invalid_body_is_a_bad_request_with_problem_details(client: TestClient) -> None:
    response = client.post("/api/catalog-items", json={"name": "No price"}, headers=sign_in(client, ADMIN))

    assert response.status_code == 400
    assert response.headers["Content-Type"] == "application/problem+json; charset=utf-8"
    assert response.json()["errors"]["Price"] == ["The Price field is required."]
