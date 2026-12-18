# eShopOnWeb PublicApi, in Python

eShopOnWeb's HTTP API, sign-in and the product catalog, ported from ASP.NET Core to Python with
FastAPI, SQLAlchemy and SQLite. The C# application is on the `main` branch.

## Set up on Windows 11

From a fresh clone, run `setup.cmd` in any terminal. It installs [uv](https://docs.astral.sh/uv/)
with winget if it is missing; uv installs Python 3.13 and the pinned packages; then the tests run.

## Run

```powershell
cd src\PublicApi
uv run python -m public_api    # http://127.0.0.1:5099, documentation at /docs
uv run pytest                  # the tests
```

`PORT` and `HOST` (or `--port` and `--host`) change the address. `uv add <package>` adds a package.

## Sign in

`POST /api/authenticate` with `{"username": "...", "password": "..."}` answers with a `token`. Send it
as `Authorization: Bearer <token>`. The demo accounts are seeded at startup:

| Account | Password | Role |
|---|---|---|
| `demouser@microsoft.com` | `Pass@word1` | shopper |
| `admin@microsoft.com` | `Pass@word1` | `Administrators` |

## Endpoints

| Route | Who may call it |
|---|---|
| `POST /api/authenticate` | anyone |
| `GET /api/catalog-brands`, `GET /api/catalog-types` | anyone |
| `GET /api/catalog-items` (`pageSize`, `pageIndex`, `catalogBrandId`, `catalogTypeId`), `GET /api/catalog-items/{id}` | anyone |
| `POST /api/catalog-items`, `PUT /api/catalog-items`, `DELETE /api/catalog-items/{id}` | `Administrators` |

## Conventions

- One module per feature in `public_api/endpoints/`, each with its `APIRouter`, included in `public_api/app.py`.
- Request and response bodies subclass `ApiModel`: camelCase JSON out, names matched ignoring case in.
- A parameter `user: AuthenticatedUser` needs a signed-in caller, whose identity is `user.user_name`;
  `admin: Administrator` needs the `Administrators` role.
- A request the app cannot carry out raises `HTTPException(<4xx>, "<reason>")`. Every error answers
  `{"statusCode": ..., "message": "..."}`.
- Tables are SQLAlchemy entities in `public_api/data/entities.py`; `session: DbSession` gives an endpoint a session.

## Settings

Keys work as in ASP.NET Core: `Section:Key`, case ignored, a later source winning.

1. `src/PublicApi/appsettings.json`
2. User secrets, kept outside the repository:
   `uv run python -m public_api.user_secrets set Section:Key --from-env <VARIABLE>`
3. Environment variables, spelling `:` as `__`: `Section__Key`

An endpoint reads them through `configuration: AppConfiguration`, as `configuration.get("Section:Key")`.

The database is the SQLite file at `Database:Path`, `src/PublicApi/data/eshop.db` by default. Startup
creates the tables and seeds the demo data. After changing a table that already exists, delete the file.
