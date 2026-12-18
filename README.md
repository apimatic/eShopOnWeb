# eShopOnWeb PublicApi, in TypeScript

eShopOnWeb's HTTP API, sign-in and the product catalog, ported from ASP.NET Core to TypeScript
with Express, zod and Node's built-in SQLite. The C# application is on the `main` branch.

## Set up on Windows 11

From a fresh clone, run `setup.cmd` in any terminal. It installs Node.js LTS and [pnpm](https://pnpm.io/)
with winget if they are missing (approve the Windows prompt for Node.js), installs the pinned packages,
then type-checks and runs the tests.

## Run

```powershell
cd src\PublicApi
pnpm start    # http://127.0.0.1:5099 (PORT and HOST change it); pnpm dev restarts on changes
pnpm build    # type-check
pnpm test     # the tests
```

## Endpoints

| Route | Who may call it |
|---|---|
| `POST /api/authenticate` | anyone |
| `GET /api/catalog-brands`, `/api/catalog-types`, `/api/catalog-items`, `/api/catalog-items/{id}` | anyone |
| `POST /api/catalog-items`, `PUT /api/catalog-items`, `DELETE /api/catalog-items/{id}` | `Administrators` |

`POST /api/authenticate` with `{"username": "...", "password": "..."}` answers with a `token`, sent as
`Authorization: Bearer <token>`. Startup seeds two accounts, both with the password `Pass@word1`:
`demouser@microsoft.com`, a shopper, and `admin@microsoft.com`, in `Administrators`.

## Conventions

- One module per feature in `src/endpoints/`, returning a `Router` built from the `AppContext`, mounted in `src/app.ts`.
- `bind(schema, req.body)` parses a body or query with a zod schema, matching names ignoring case.
- `authenticate` needs a signed-in caller, `currentUser(req).userName`; `requireRole(ADMINISTRATORS)` needs `Administrators`.
- A request the app cannot carry out throws `new ApiError(<4xx>, "<reason>")`; every error answers
  `{"statusCode": ..., "message": "..."}`.
- Tables are in `src/data/schema.sql`; the repositories in `src/data/` run the SQL.

## Settings

Keys work as in ASP.NET Core, `Section:Key` with case ignored; code reads them from the `AppContext`'s
`configuration`. A later source wins:

1. `src/PublicApi/appsettings.json`
2. User secrets, kept outside the repository: `pnpm user-secrets set Section:Key --from-env <VARIABLE>`
3. Environment variables, spelling `:` as `__`: `Section__Key`

The database is the SQLite file at `Database:Path`, `src/PublicApi/data/eshop.db` by default. Startup
runs `schema.sql` and seeds the demo data; after changing a table that already exists, delete the file.
