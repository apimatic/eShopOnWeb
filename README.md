# eShopOnWeb PublicApi, in TypeScript

eShopOnWeb's HTTP API, sign-in and the product catalog, ported from ASP.NET Core to TypeScript
with Express, zod and Node's built-in SQLite. The C# application is on the `main` branch.

## Set up on Windows 11

From a fresh clone, run `setup.cmd` in any terminal. It installs Node.js LTS and
[pnpm](https://pnpm.io/) with winget if they are missing (approve the Windows prompt for the
Node.js installer), installs the pinned packages, then type-checks and runs the tests.

## Run

```powershell
cd src\PublicApi
pnpm start    # http://127.0.0.1:5099
pnpm dev      # the same, restarting when a file changes
pnpm build    # type-check
pnpm test     # the tests
```

`PORT` and `HOST` change the address. `pnpm add <package>` adds a package.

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

- One module per feature in `src/endpoints/`, each returning an Express `Router` built from the
  `AppContext` (settings, database, repositories), and mounted in `src/app.ts`.
- `bind(schema, req.body)` parses a body or query with a zod schema, matching names ignoring case.
- The `authenticate` middleware needs a signed-in caller, whose identity is `currentUser(req).userName`;
  `requireRole(ADMINISTRATORS)` needs the `Administrators` role.
- A request the app cannot carry out throws `new ApiError(<4xx>, "<reason>")`. Every error answers
  `{"statusCode": ..., "message": "..."}`.
- Tables are in `src/data/schema.sql`; repositories in `src/data/` run the SQL.

## Settings

Keys work as in ASP.NET Core: `Section:Key`, case ignored, a later source winning.

1. `src/PublicApi/appsettings.json`
2. User secrets, kept outside the repository: `pnpm user-secrets set Section:Key --from-env <VARIABLE>`
3. Environment variables, spelling `:` as `__`: `Section__Key`

Code reads them from the `AppContext`'s `configuration`, as `configuration.get("Section:Key")`.

The database is the SQLite file at `Database:Path`, `src/PublicApi/data/eshop.db` by default. Startup
runs `schema.sql` and seeds the demo data. After changing a table that already exists, delete the file.
