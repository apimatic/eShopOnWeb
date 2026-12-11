# Maxio Advanced Billing plan: Subscribe flow for eShopOnWeb (.NET)

SDK source (read): `sdk/dotnet/` in the maxio plugin (map `sdk/dotnet/sdk-map.md`, pages `sdk/dotnet/map/operations/{Customers,Subscriptions,ProductFamilies}.md`). Business rules read: `business-rules/{every-request,operations/customers,operations/subscriptions,operations/product-families}.md`, `business-context/introduction/about-the-api/duplicate-prevention.md`.

## 0. Repo survey (conventions to imitate; read-only)

| Pattern | Exemplar to imitate |
| --- | --- |
| PublicApi endpoint: `IEndpoint<IResult, TRequest, deps>` class, `AddRoute` maps `app.MapPost("api/<kebab-route>", [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] ...).Produces<TResponse>().WithTags("<Folder>")`; auto-registered by `AddEndpoints()` / `MapEndpoints()` in `Program.cs` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| One folder per feature, request/response classes in own files named `<Endpoint>.<Request>.cs`, requests/responses derive `BaseRequest` / `BaseResponse(correlationId)` | `src/PublicApi/CatalogItemEndpoints/` (+ `src/PublicApi/BaseRequest.cs`, `BaseResponse.cs`) |
| Alternative style (Ardalis `EndpointBaseAsync`, MVC controller route) exists only for auth | `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` (do not use for new endpoints) |
| Errors: throw; `ExceptionMiddleware` maps `DuplicateException` to 409 `ErrorDetails`, everything else to 500 with `exception.Message` echoed | `src/PublicApi/Middleware/ExceptionMiddleware.cs`, `src/ApplicationCore/Exceptions/DuplicateException.cs` |
| JWT: the only claims issued are `ClaimTypes.Name` (user name) and `ClaimTypes.Role`; there is no NameIdentifier or email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Records live in EF `CatalogContext` (in-memory in dev/tests via `UseOnlyInMemoryDatabase`, SQL Server otherwise); entity type config in `Config/*Configuration.cs` applied by `ApplyConfigurationsFromAssembly`; SQL Server schema is migration-based | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Data/Config/`, `src/Infrastructure/Dependencies.cs` |
| Options binding from `IConfiguration` (`Configure<T>(section)`) | `src/PublicApi/Program.cs` (`BaseUrlConfiguration`) |
| Tests: `tests/PublicApiIntegrationTests` (in-memory via `appsettings.test.json`), `tests/UnitTests` | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

## 1. Scope & sequence

Hero flow Subscribe. Additive; cart/checkout untouched. Three endpoints in `src/PublicApi`, all `[Authorize]` on the JWT scheme, identity taken from the token only (never from a body or query).

| Step | What | Operations |
| --- | --- | --- |
| 1 | Config: bind and validate `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`; register one singleton client; fail the host at startup if invalid | none |
| 2 | `GET /api/subscription-plans`: list the plans of the family named by `Maxio:ProductFamilyHandle` (family id argument is `handle:` + handle), skip archived, return handle, name, price in cents, interval, interval unit, default flag; page through all pages | `client.ProductFamilies.ListProductsForProductFamily` |
| 3 | `POST /api/subscriptions` body `{ planHandle }`: (a) resolve the caller (`ClaimTypes.Name` -> `ApplicationUser` for the stable id and email); (b) validate `planHandle` is in the step-2 list; (c) ensure Maxio customer: claim row (PK userId) -> read-by-reference / create -> record id; (d) claim subscription row (PK userId + planHandle) -> create subscription -> record id; (e) read back and return plan, price, state, next billing date | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Subscriptions.CreateSubscription`, `Subscriptions.ReadSubscription` |
| 4 | `GET /api/my-subscriptions`: rows of the caller's mapping table, each read from Maxio; return plan, price, state, next billing date | `Subscriptions.ReadSubscription` |
| 5 | Reconciliation for unknown outcomes (inside step 3's catch) | `Customers.ReadCustomerByReference`, `Subscriptions.FindSubscription` |

Out of scope (not needed): the `api-call` metered component, payment profiles, webhooks, cancel/upgrade.

Business rules that shape the steps: createCustomer.1 (a customer with the same reference already exists is refused: look up by reference first), createSubscription.8 (a product handle/id is required), createSubscription.21 (customer_id or customer_reference required), createSubscription.19 (a paid product needs a payment method: see Blocker B1), createSubscription.41/42 (omit `next_billing_at`: signup charges are assessed at creation), createSubscription.43 (a failed signup charge means no subscription), createSubscription.10 (product may be null on component-built subscriptions), listProductsForProductFamily rules (handle needs the `handle:` prefix; unknown family is 404; archived products excluded unless requested; empty page ends paging), every-request.21 (per_page max 200), every-request.23 (response timestamps carry the site's offset), every-request.28 (timeout is an unknown outcome), every-request.31 (at most 4 concurrent calls per site), every-request.24 (429 means back off), readSubscription.3 (do not use `previous_state` from the API).

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer using the record's own property names; never flat arguments.
>
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All methods also take `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` and are throw-only (no `...Result` variants). All use `options.BasicAuth`. All are on server group `Production`. None paginates via a `Pageable`; `ListProductsForProductFamily` returns one page as `IReadOnlyList` and exposes `Page`/`PerPage` on the record.

| Controller property | Method signature | Request record + members | Body model + fields | Response + fields read | Error | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (id, or `handle:` + handle); optional: `Page: int` (default 1, min 1), `PerPage: int` (default 20, max 200), `IncludeArchived: bool?`, `Filter`, `Include`, date filters (left out) | none | each `ProductResponse.Product` (`MaxioAdvancedBilling.Models.Product`, required on the envelope): `Id: int?`, `Handle: string?` (handle), `Name: string?`, `PriceInCents: long?` (price_in_cents), `Interval: int?`, `IntervalUnit: MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt: DateTimeOffset?` (archived_at), `RequireCreditCard: bool?` (require_credit_card), `RequestCreditCard: bool?`, `TrialInterval: int?`, `TrialPriceInCents: long?`, `InitialChargeInCents: long?`, `ProductPricePointHandle: string?`, `DefaultProductPricePointId: int?` | Case A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>` in `MaxioAdvancedBilling.Core.Exceptions`; `TryGetString(out string? value)` [404]; `TryGetRawError(out RawError?)` [fallback] | page-based; caller loops `Page` until a page returns fewer than `PerPage` items (empty page past the end) | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs`; business rule listProductsForProductFamily.1-2 |
| `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` (query `reference`) | none | `CustomerResponse.Customer` (required): `Id: int?`, `Reference: string?`, `Email: string?` | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`; 404 = not found (status is the only signal; body not typed) | none | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (nothing marked required on the record) | `CreateCustomerRequest { Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required }`; `CreateCustomer`: `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; optional carried: `Reference (reference): string?` (the lookup key; MUST be set); left out: `Organization` (defaults to first+last name, rule createCustomer.14), address fields, `Locale`, `VatNumber`, `EntityIdentifier*`, `Surcharging`, `BrandingThemeId`, `CcEmails`, `ParentId`, `SalesforceId`, `TaxExempt*` | `CustomerResponse.Customer`: `Id: int?` (id) | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422]; `TryGetRawError(out RawError?)` | none | `map/operations/Customers.md`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`; business rule createCustomer.1 |
| `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (nothing required on the record) | `CreateSubscriptionRequest { Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required }`; `CreateSubscription` carried (all optional on the record, but the endpoint refuses the call without them, rules createSubscription.8/.21): `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?` (set to the claim id, used for reconciliation); left out: `NextBillingAt`, `InitialBillingAt`, `DeferSignup`, `PaymentCollectionMethod` (see U2), payment profile / credit card / bank fields, `Components`, `CouponCode`, `ProductPricePointHandle`, `CustomerAttributes`, `CustomerReference`, `Group`, `Currency` | `SubscriptionResponse.Subscription: MaxioAdvancedBilling.Models.Subscription?` (nullable envelope member): `Id: int?`, `State: MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents: long?`, `CurrentPeriodEndsAt: DateTimeOffset?`, `NextAssessmentAt: DateTimeOffset?`, `Reference: string?`, `Product: MaxioAdvancedBilling.Models.Product?` (null on component-built subscriptions, createSubscription.10), `Customer: MaxioAdvancedBilling.Models.Customer?`, `PaymentCollectionMethod: MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422]; `TryGetRawError(out RawError?)` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Subscription.cs`, `Models/SubscriptionResponse.cs` |
| `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; optional `Include: IReadOnlyList<MaxioAdvancedBilling.Models.Enums.SubscriptionInclude>?` (left out) | none | as CreateSubscription's `Subscription` fields above | Case B: `ApiException<RawError>` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ReadSubscriptionRequest.cs` |
| `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` | `Reference: string?` (nothing required: it must still be sent, an empty lookup is meaningless) | none | as above | Case A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404]; `TryGetRawError(out RawError?)` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs` |

Wire notes: `Reference` on the customer is unique at Maxio (createCustomer.1 refuses a duplicate); there is no member on either write's request record for an idempotency key or `uniqueness_token` (`Models/CreateCustomerRequest.cs`, `Models/CreateSubscriptionRequest.cs` hold only the resource plus `AdditionalProperties`).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` (the caller's value in `POST /api/subscriptions`) must be a non-archived product the family `Maxio:ProductFamilyHandle` currently lists | `Subscriptions.CreateSubscription` (`ProductHandle`) <- `ProductFamilies.ListProductsForProductFamily` | in the subscribe handler before the customer claim is written: call the same plan-listing method `GET /api/subscription-plans` uses, reject with 400 when the handle is absent (a read-product-by-handle lookup is not enough, it would accept products of other families) |
| `CustomerId` passed to `CreateSubscription` must be the id the customer step returned/stored for THIS caller | `Subscriptions.CreateSubscription` (`CustomerId`) <- `Customers.CreateCustomer` / `Customers.ReadCustomerByReference` (stored in the app's customer-link row) | in the subscribe handler: the id is read from the caller's own customer-link row (keyed by the token's user id), never from the request body |
| `ReadSubscription.SubscriptionId` in `/api/my-subscriptions` must be an id this app recorded for the caller | `Subscriptions.ReadSubscription` <- `Subscriptions.CreateSubscription` (stored in the app's subscription-link row) | in the my-subscriptions handler: ids come only from rows filtered by the token's user id |
| `Maxio:ProductFamilyHandle` must name an existing family | `ListProductsForProductFamily` (404 `TryGetString`) | on first plans call: 404 is surfaced as a configuration error (503), not a 500 with a message echo |

### Enum value tables needed

| Enum (namespace `MaxioAdvancedBilling.Models.Enums`, open string enum, static members) | Members used | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending, FailedToCreate, Trialing, Assessing, Active, SoftFailure, PastDue, Suspended, Canceled, Expired, Paused, Unpaid, TrialEnded, OnHold, AwaitingSignup`; return the raw wire value to the caller and treat unknown values as pass-through (open enum, `TryGetKnownValue`) | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day`, `Month` | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic, Remittance, Prepaid, Invoice` | `Models/Enums/CollectionMethod.cs` |

### Client construction / auth / server

- Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`, or DI `services.AddMaxioAdvancedBillingClient(options => ...)`. Options members: `Environment`, `Retry`, `Logging`, `TimeProvider`, `Server`, `Timeout`, `StreamReadTimeout`, `Hooks`, `BasicAuth`, `BasicAuthProvider` (`sdk-map.md`).
- Auth: HTTP Basic: `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (username is the API key, password is `x`; `sdk-map.md` Servers & auth). A missing credential fails the call with `AuthSchemeException` before anything is sent.
- Environments (`MaxioAdvancedBilling.Servers.ServerEnvironment`): `Us` (default, `https://{site}.chargify.com`), `Eu` (`https://{site}.ebilling.maxio.com`). Operations here are all on group `Production`; site variable: `options.Server.Production.Us.Site` / `.Eu.Site` (default `"subdomain"`), base override `options.Server.Production.Us.BaseUrl` (and `.Eu.`). Group `Ebb` is not touched. No sandbox environment is declared by the SDK.
- Retry defaults: `StatusCodesToRetry` 408, 425, 429, 500, 502, 503, 504; `IdempotentMethods` GET, HEAD, PUT, DELETE, OPTIONS; `MaxRetries` 3; `Delay` 1 s; `BackoffFactor` 2; `MaxJitter` 500 ms. POST is not in the list.
- Config mapping: `Maxio:Subdomain` -> `options.Server.Production.Us.Site` (and `.Eu.Site`); `Maxio:BaseUrl` (optional, non-blank) -> `options.Server.Production.Us.BaseUrl` used verbatim; whether it is used verbatim by the SDK is UNVERIFIED (see U3).

### UNVERIFIED / YOUR CALL list (sheet-level)

| ID | Item | Label |
| --- | --- | --- |
| U1 | Maxio may accept a top-level `uniqueness_token` (every-request.33-37, duplicate-prevention.md) but neither request record has a member for it; the only carrier would be the model's `AdditionalProperties`. Whether the SDK serializes extension data at the top level of the body for these two models cannot be confirmed from the map. Treat it as a bonus only, never as the duplicate defence; the DB claim is the defence. | `UNVERIFIED` |
| U2 | Whether a created subscription's `PaymentCollectionMethod`, with no payment method and a payment-not-required product, comes back `Automatic`/`Remittance`/other, and whether omitting it is accepted on this site's architecture (createSubscription.1/.6). Defensive directive: omit the field, read it back, never assume. | `UNVERIFIED` |
| U3 | Whether a value set on `options.Server.Production.Us.BaseUrl` is used verbatim (no `.json` path or site variable rewrite). Defensive directive: after construction log the effective host once at Information and cover with a test that stubs the `HttpClient` and asserts the request URI. | `UNVERIFIED` |
| U4 | Which next-billing date field the response populates (`NextAssessmentAt` vs `CurrentPeriodEndsAt`; updateSubscription.15 says the update response lacks `next_billing_at` and `current_period_ends_at` shows the new date). Directive: return `NextAssessmentAt ?? CurrentPeriodEndsAt` and expose which one was used in a log line; if both null return null, not a guess. | `UNVERIFIED` |
| Y1 | DECIDED: customer `Reference` = `ApplicationUser.Id` (`MaxioCustomerLink.Reference`, `EnsureCustomerAsync`). | decided in code |
| Y2 | `FirstName` and `LastName` are required by `CreateCustomer` but eShopOnWeb users have neither (only `UserName` = email). DECIDED: first name = first token of the email local part, last = remaining tokens or `Customer` (`DeriveNames`). | decided in code |
| Y3 | DECIDED: `MaxioCustomerLink` / `MaxioSubscriptionLink` in `CatalogContext` + migration `AddMaxioSubscriptionLinks`. | decided in code |
| Y4 | Error-to-HTTP mapping: Maxio 422 -> 422/400 with safe message, 429/5xx/timeouts -> 503 with a correlation id, unknown outcome -> 202 pending; `ExceptionMiddleware` echoes `exception.Message` on 500, so Maxio exceptions must be translated before they reach it (change the middleware or translate in the endpoint). DECIDED: `SubscriptionServiceException` mapped in `ExceptionMiddleware` (400/409/422/503); unknown outcome -> 202. | decided in code |
| Y5 | Re-subscribe semantics: a second `POST` for the same (user, plan) after a completed subscribe returns the existing subscription (200), while an in-flight claim returns 409 (`SubscriptionFailure.Conflict`). DECIDED as written (`EnsureSubscriptionAsync`). | decided in code |

## 3. Trap notes

| Step | Hazard (cost) | Skill |
| --- | --- | --- |
| 1 | The SDK project is `LangVersion 14` and targets `net10.0;netstandard2.0`; the repo's `global.json` pins `8.0.x` and `Directory.Build.props` targets `net8.0`; the build can fail on SDK resolution or language version. MUST load `maxio:dotnet-client-initialization` | |
| 1 | DI registration builds the options and the `HttpClient` once; the wrong lifetime or an `HttpClient` timeout of its own silently conflicts with the SDK's `Timeout`. MUST load `maxio:dotnet-client-initialization` | |
| 1 | A credential left null is read from an environment variable by the SDK, so a blank config value can pass unnoticed until the first call throws `AuthSchemeException`. MUST load `maxio:dotnet-authentication` | |
| 2,3,4 | Per-attempt `Timeout` is not a whole-call limit, and GET retries multiply the wait. MUST load `maxio:dotnet-configuration-resilience` | |
| 2 | Paging by hand: the default page is 20 and the cap 200; a result of exactly one full page looks complete. MUST load `maxio:dotnet-configuration-resilience` | |
| 2,3,4 | Every Maxio fact in the response is optional (`T?`): a null `Product`, `Subscription`, `Id` or date turns into a `NullReferenceException` or a wrong answer. MUST load `maxio:dotnet-models` | |
| 3 | Request records vs body models: the record takes `Body`, the body holds the `customer` / `subscription` envelope; a flat call does not compile and a wrong nesting is refused at Maxio. MUST load `maxio:dotnet-calling-endpoints` | |
| 3 | Case A vs Case B catch ladders: `ReadCustomerByReference` and `ReadSubscription` throw `ApiException<RawError>`, the other four throw typed errors; a 404 on `FindSubscription` is typed, on `ReadCustomerByReference` it is only a status. MUST load `maxio:dotnet-error-handling` | |
| 3 | Open string enums are not C# enums; comparing a state with `==` to a literal or switching exhaustively mis-handles an unknown value. MUST load `maxio:dotnet-models` | |
| 3 | POST is outside the SDK's default retried verbs, so the SDK itself will not resend, but the host's own double-click will. MUST load `maxio:dotnet-configuration-resilience` | |
| 3 | A timeout or dropped connection after the request left is an unknown outcome, not a failure. MUST load `maxio:dotnet-error-handling` | |
| Tests | Stubbing the `HttpClient`, constructing SDK exceptions and asserting the outgoing request. MUST load `maxio:dotnet-testing` | |

## 4. REQUIRED READING

Load all of these before implementation starts.

| Skill | Governs |
| --- | --- |
| `maxio:dotnet-getting-started` | map / namespaces / source layout, every step |
| `maxio:dotnet-client-initialization` | step 1 (client, DI, HttpClient lifetime) |
| `maxio:dotnet-authentication` | step 1 (BasicAuth credentials, startup check) |
| `maxio:dotnet-calling-endpoints` | steps 2-5 (request records, requestOptions, cancellation) |
| `maxio:dotnet-models` | steps 2-5 (nullability, open enums, wire names, AdditionalProperties) |
| `maxio:dotnet-error-handling` | steps 3, 5 (catch ladder, Case A/B, unknown outcomes) |
| `maxio:dotnet-configuration-resilience` | steps 1-5 (retries, timeouts, base URL, paging, logging) |
| `maxio:dotnet-testing` | tests |

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials bound from `IConfiguration` keys `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl` into an options class validated with `ValidateOnStart` (host refuses to start): `ApiKey` non-blank, `ProductFamilyHandle` non-blank, `Subdomain` non-blank unless `BaseUrl` is set, `BaseUrl` (if set) an absolute https URI. Password is the constant `x`. `BasicAuth` is always set in code, so the SDK's env-var fallback never supplies it. A blank part is checked as well as a missing one. (decided in code) |
| 2 | Secret sourcing & rotation | `Maxio:ApiKey` comes from user-secrets in dev / environment (`__` form) or a vault-backed provider in production; never in `appsettings.json`. Options are built once when the singleton client is first resolved, so a rotated key needs a process restart. Rotation without restart is not required (decided in code). |
| 3 | Total timeout budget | Per-attempt `options.Timeout` = 30 s. Whole-call budget enforced in each endpoint handler by a `CancellationTokenSource` linked to the request abort token and `CancelAfter(60 s)` for the subscribe handler (customer step + subscription step share it) and 30 s for the reads. GET retries (3 by default) can exceed a per-attempt number, so the reads' total is bound by the linked token, not by `Timeout`. Maxio itself can take up to 120 s (every-request.28), so a write that hits the budget is an unknown outcome (row 11). Decided: 20s per attempt (`MaxioServiceCollectionExtensions`), 60s subscribe / 30s read budgets (`MaxioSubscriptionService`). |
| 4 | Write-retry ownership | Both writes are POST: outside the SDK's `IdempotentMethods`, so the SDK never resends them; `Retry` is left at its defaults for the GET reads, and the writes are additionally called with `RequestOptions` retries off where the skill shows how. Only the application may retry a write, and only after the claim/reconciliation below. |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: real key is the member `CreateCustomer.Reference` (unique at Maxio, rule createCustomer.1) set to the eShop user id; reconciliation `ReadCustomerByReference`. `CreateSubscription`: no real key on the request record; `Idempotency-Key` header is not a key and is not cited. Reconciliation: the claim id is sent in `CreateSubscription.Reference` and searched with `FindSubscription`. A `uniqueness_token` via `AdditionalProperties` is UNVERIFIED (U1) and is never relied on. |
| 6 | Observability | Information: plan list count, claim created, customer reused vs created, subscription created (Maxio ids, state), claim released. Warning: 4xx from Maxio (typed 422 messages, 404 family), 429. Error: 5xx, timeouts, unknown outcome, reconciliation failure. Correlation: the app's `BaseRequest.CorrelationId()` on every line; from error bodies log `StatusCode` and the 422 error list text (no tokens); log Maxio `Customer.Id`/`Subscription.Id`. No request or response bodies. |
| 7 | Sensitive data | This scope carries personal data (name, email) in `CreateCustomer`; no card or bank data (payment method not required). `LogRequestBody` off, `options.Logging.LoggerFactory` assigned explicitly (so `MAXIO_ADVANCED_BILLING_LOG=trace` cannot force body logging), and own logs never echo the body. The form-body deny-list is N/A (JSON bodies only). |
| 8 | Environment selection | Group `Production` only (group `Ebb` not touched). Default `ServerEnvironment.Us` -> `https://{Maxio:Subdomain}.chargify.com`. EU-hosted accounts and any non-standard host set `Maxio:BaseUrl`, used verbatim as base address, which overrides the derived URL (U3). The SDK declares no sandbox: test traffic stays away from the live site by using a separate Maxio test site (its own subdomain and API key per deployment) and, in automated tests, an `HttpClient` stub; the same build serves different sites/catalogs by config alone (`Maxio:ProductFamilyHandle` is never hard-coded). |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS below. |
| 10 | Partial results | See PAGED READS below. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES below. |

**DUPLICATE CLAIMS**

Order for each: claim -> SDK call -> record the result; the claim is released when the provider refuses the call. Store: the app's own EF `CatalogContext` (in-memory in dev and tests; SQL Server otherwise, which needs an EF migration under `src/Infrastructure/Data/Migrations`), one entity per claim with a primary key. In-memory EF refuses a duplicate primary key too.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` (ensure customer) | table `MaxioCustomerLink` in `CatalogContext`; columns `UserId` (PK, the eShop `ApplicationUser.Id`), `MaxioCustomerId` (nullable until recorded), `Reference`, `Status` (Claiming / Linked / Unknown), `CreatedUtc` | primary key on `UserId`: the insert (a `SaveChangesAsync` of the claim row before any SDK call) throws on the second claimant | `catch (DbUpdateException)` (and, if the row is already tracked in the same context, `InvalidOperationException`) around the claim `SaveChangesAsync`; the loser reads the winner's row: `Linked` -> reuse its id; `Claiming`/`Unknown` -> wait-free refusal (409) or settle via reconciliation | `EnsureCustomerAsync` (claim `SaveChangesAsync`), then `CreateCustomerClaimedAsync` (`Customers.CreateCustomer`) |
| `Subscriptions.CreateSubscription` | table `MaxioSubscriptionLink` in `CatalogContext`; columns `UserId` + `PlanHandle` (composite PK), `ClaimId` (guid, sent as `Reference`), `MaxioSubscriptionId` (nullable), `Status` (Claiming / Active / Unknown), `CreatedUtc` | composite primary key (`UserId`, `PlanHandle`): double-click of the same plan is refused at the claim insert, before the SDK call | `catch (DbUpdateException)` (plus `InvalidOperationException` for a same-context duplicate) around the claim `SaveChangesAsync`; the loser maps to `DuplicateException` (409) when the row is `Claiming`/`Unknown`, or returns the stored subscription (Y5) when `Active` | `EnsureSubscriptionAsync` (claim `SaveChangesAsync`), then `CreateSubscriptionClaimedAsync` (`Subscriptions.CreateSubscription`) |

Claim release: the claim row is deleted when Maxio refuses the call with a typed 422 (`TryGetErrorListResponse1` / `TryGetCustomerErrorResponse1`), when the provider is certain not to have acted (`AuthSchemeException`, a 4xx status), or when reconciliation proves absence. It is never deleted on timeout/connection failure (row stays `Unknown`).

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` (plans) | `PerPage` max 200 per page; app also caps pages walked at 10 (2000 plans) as a runaway guard | the plans response carries `IsComplete: bool` (false when the 10-page guard stopped the walk before an empty/short page); the subscribe validation treats an incomplete list as 503, never as "plan absent" | `ListPlansCoreAsync` sets `SubscriptionPlanList.IsComplete`; `SubscribeAsync` maps incomplete+absent to Unavailable |

`ReadSubscription` / `ReadCustomerByReference` / `FindSubscription` return one item; `my-subscriptions` reads one item per stored row (bounded by the app's own table), no Maxio list is paged. The list response carries `Count`, and a Maxio failure on one row yields that row with `Available = false` rather than dropping it silently.

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | `Reference` = the eShop user id (`MaxioCustomerLink.Reference`) | catch in `CreateCustomerClaimedAsync` -> `SettleCustomerAsync` | `MaxioSubscriptionServiceTests.SubscriptionConnectionFailure_IsSettledByReference_NotReportedAsFailure` (subscription write; the customer path shares the same settle shape, not separately tested) |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` (404 = `TryGetNoContent` means it was never created) | `Reference` = the claim's `ClaimId` | catch in `CreateSubscriptionClaimedAsync` -> `SettleSubscriptionAsync` | `MaxioSubscriptionServiceTests.SubscriptionConnectionFailure_IsSettledByReference_NotReportedAsFailure` |

Settling: in the write's own `catch` (`SdkConnectionException`, `SdkTimeoutException`, a non-typed `ApiException`/5xx, `ResponseDeserializationException`), before returning, the code runs the re-read: found -> record id and mark Linked/Active and return normally; not found (404) -> delete the claim (safe to retry); the re-read itself fails -> row stays `Unknown`, endpoint answers 202 with a pending message, and the next call to `POST /api/subscriptions` or `GET /api/my-subscriptions` for that user runs the same settle step before anything else. Reads in the settle step use a fresh short budget independent of the exhausted one.

## 6. Assumptions & Blockers

**RESOLVED at implementation:** B1 materialised live: with default (automatic) collection Maxio answered 422 "No payment method was on file" for `eshop-pro`. The code now sends `PaymentCollectionMethod = Remittance` (documented rules createSubscription.19/.40; no card needed) and the sandbox accepted it (subscription active). U2 settled for this site. B2: `global.json` rollForward set to `latestMajor`; SDK `ProjectReference` is machine-local.

**Blockers**

- B1: The task states the seeded plans have payment method "not required", but rule createSubscription.19 says Maxio refuses (422) a subscription to a paid product, or one whose options require payment information, when no payment method is sent, and `eshop-pro` is $299/mo. The plan calls `CreateSubscription` with no payment profile. `Product.RequireCreditCard` / `RequestCreditCard` are read in the plan list: if a plan reports `RequireCreditCard == true`, the plans endpoint marks it `subscribable: false` and subscribe refuses it with a clear 422 instead of calling Maxio. If the seeded catalog does not behave as the task states, the main agent must ask the user before adding any card-collection step (out of scope: it would need payment tokens and card-handling).
- B2: Build environment. The SDK's csproj is `LangVersion 14` / `net10.0;netstandard2.0` while the repo is `net8.0` with `global.json` `sdk 8.0.x` (rollForward latestFeature); the machine has SDKs 9.0.309 and 10.0.x only. The solution may not restore/build until `global.json` is relaxed (or the .NET 10 SDK is used). Changing `global.json` is a project edit the user did not ask for: surface it and decide before implementation. Also the `ProjectReference` to the plugin's SDK is machine-local (per `dotnet-getting-started`).

**Assumptions** (minor unless stated)

- A1: eShopOnWeb has no customer names; Y2 decision (derive first/last name from the user name) is assumed acceptable; email = `ApplicationUser.Email` (falls back to `UserName`, which seeded users have as an email).
- A2: `ClaimTypes.Name` is the only identity claim in the JWT, so identity is resolved by `UserManager.FindByNameAsync(User.Identity.Name)` to the stable `Id`; no new claim is added to the token service. If the user is not found: 401.
- A3: One subscription per (user, plan) is the duplicate boundary; a user may hold different plans. If the user wants one active subscription per user overall, make the composite PK just `UserId` (one-line change on the claim row).
- A4: `Maxio:BaseUrl`, when set, wins over the subdomain-derived address; `Maxio:Subdomain` is then not required.
- A5: Plan price shown is `Product.PriceInCents` with `Interval`/`IntervalUnit`; "default" is the plan whose `Id` equals `DefaultProductPricePointId`'s product, or, absent that, the first plan: the task says `eshop-pro` is the default; the endpoint exposes only what the list returns and the app does not hard-code `eshop-pro`.
- A6: Plans are not cached (each call reads Maxio); a short in-memory cache (60 s) is allowed but must not be used for the subscribe validation.
- A7: The seeded component `api-call` is ignored; an unrelated site architecture rule (createSubscription.1/.6 on `payment_collection_method`) is dodged by not sending the field (U2).
- A8: Maxio's concurrency limit of 4 per site (every-request.31) is respected by the app's request volume; no extra limiter is added in this scope.
