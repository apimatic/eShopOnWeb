# Plan: GET /api/plans (written by the main agent; the scope is one read)

"Plans" on a Maxio site are its products: `ProductResponse.product.{handle,name}`.

## Contract sheet
- `client.products.listProducts(request?: Products.ListProductsRequest, options?): ApiPromise<ProductResponse[], ApiError>` — `GET /products.json`, auth `basicAuth`, error base `ApiError` (payload always `undeclared`).
- Fields used: `page` (query, default 1), `perPage` (query `per_page`, default 20). Nothing else set (archived products are left to Maxio's default).
- Not paged by the SDK: the route walks pages by hand with `perPage: 200`, stops at a short page, with a bound of 50 pages.
- Model: `ProductResponse = { product: Product }`; `Product.name?: string`, `Product.handle?: string | null`.
- Auth: `ClientOptions.basicAuth` = `{ username: MAXIO_API_KEY, password: "x" }` (Maxio's API-key convention; verified against the SDK's basicAuth type before coding).
- Environment: `MAXIO_ENVIRONMENT` ("US"/"EU", case-insensitive) → `ServerEnvironment.Us|Eu`; anything else fails startup. Site: `serverOptions.production.<env>.site = MAXIO_SITE_SUBDOMAIN`.
- Retry: defaults (GET is retried). Logging off. Hooks none. No streaming.
- Durable writes: none. Cross-operation invariants: none. Optional fields: all left out except paging.

## When the API says no (read)
| status | answer | caller reads |
| --- | --- | --- |
| 4xx other than 401/403/429 | same 4xx | `{detail: reason}` from the payload |
| 401 / 403 | 502 | fixed message |
| 429 | 503 | fixed message |
| 5xx, no response, decode | 502 | fixed message |

## Required reading
MUST load typescript-error-handling, typescript-client-initialization, typescript-calling-endpoints, typescript-testing.
