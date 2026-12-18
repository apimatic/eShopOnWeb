# eShopOnWeb PublicApi, in Python

eShopOnWeb's HTTP API, sign-in and the product catalog, ported from ASP.NET Core to Python with
FastAPI, SQLAlchemy and SQLite. The C# application is on the `main` branch.

## Set up on Windows 11

From a fresh clone, run `setup.cmd` in any terminal. It installs [uv](https://docs.astral.sh/uv/)
with winget if it is missing; uv installs Python 3.13 and the pinned packages; then the tests run.

## Run

```powershell
cd src\PublicApi
uv run python -m public_api    # http://127.0.0.1:5099 (PORT and HOST change it), docs at /docs
uv run pytest                  # the tests
```

## Endpoints

| Route | Who may call it |
|---|---|
| `POST /api/authenticate` | anyone |
| `GET /api/catalog-brands`, `/api/catalog-types`, `/api/catalog-items`, `/api/catalog-items/{id}` | anyone |
| `GET /api/plans` (the Maxio site's plans, `handle` and `name`) | anyone |
| `POST /api/catalog-items`, `PUT /api/catalog-items`, `DELETE /api/catalog-items/{id}` | `Administrators` |

`POST /api/authenticate` with `{"username": "...", "password": "..."}` answers with a `token`, sent as
`Authorization: Bearer <token>`. Startup seeds two accounts, both with the password `Pass@word1`:
`demouser@microsoft.com`, a shopper, and `admin@microsoft.com`, in `Administrators`.

## Conventions

- One module per feature in `public_api/endpoints/`, with its `APIRouter`, included in `public_api/app.py`.
- Bodies subclass `ApiModel`: camelCase JSON out, names matched ignoring case in.
- `user: AuthenticatedUser` needs a signed-in caller, `user.user_name`; `admin: Administrator` needs `Administrators`.
- A request the app cannot carry out raises `HTTPException(<4xx>, "<reason>")`, answered as
  `{"detail": "<reason>"}`; other errors answer as the C# app's do (`public_api/errors.py`).
- Tables are SQLAlchemy entities in `public_api/data/entities.py`; `session: DbSession` gives a session.

## Settings

Settings are environment variables. Each is a field of `Settings` in `public_api/settings.py`, read
with pydantic-settings under its own name, ignoring case; endpoints take `settings: AppSettings`.

| Variable | Default |
|---|---|
| `HOST`, `PORT` | `127.0.0.1`, `5099` |
| `DATABASE_PATH` | `data/eshop.db`, under `src/PublicApi` |
| `CATALOG_BASE_URL` | empty |
| `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN` | empty; the Maxio site read by `GET /api/plans` |
| `MAXIO_ENVIRONMENT` | `us` (or `eu`) |

The database is a SQLite file. Startup creates the tables and seeds the demo data; after changing a
table that already exists, delete the file.

