# Maxio Advanced Billing plan — Subscribe flow for eShopOnWeb PublicApi

SDK root (plugin-relative): `sdk/dotnet/` · map: `sdk/dotnet/sdk-map.md` · business rules: `business-rules/` (ids cited as `createCustomer.1` etc.). Every row's source label is a map page, a map-named file, `UNVERIFIED`, or `YOUR CALL — not in the map`.

## 1. Scope & sequence

| # | Step | Operations / what |
| --- | --- | --- |
| 1 | Config + client: bind `Maxio:` section (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl` optional) into an options type validated on start; register `AddMaxioAdvancedBillingClient` in `src/PublicApi/Program.cs` | none (client construction, §2 client facts) |
| 2 | Persistence: two new entities in the app's own DB (`CatalogContext`) holding the userId↔Maxio customer link and the per-plan subscription claim (see DUPLICATE CLAIMS); EF configs, `DbSet`s, a Specification per lookup, SQL Server migration (in-memory ignores migrations) | EF Core only |
| 3 | `GET /api/subscription-plans`: list the plans offered by the product family `handle:{Maxio:ProductFamilyHandle}`, return handle/name/price/interval; no ids or handles hard-coded | `Products`-in-family: `ProductFamilies.ListProductsForProductFamily` (manual page loop) |
| 4 | `POST /api/subscriptions` (body: plan handle): (a) check handle is in the offered set (step 3's read); (b) claim customer link row; (c) ensure Maxio customer; (d) claim subscription row; (e) create subscription; (f) record result, return plan/price/state/next-billing-date | `Plans read` → `Customers.ReadCustomerByReference` → `Customers.CreateCustomer` → `Subscriptions.CreateSubscription`; reconcile: `Customers.ReadCustomerByReference`, `Subscriptions.FindSubscription` |
| 5 | `GET /api/my-subscriptions`: read the caller's locally recorded subscription ids and fetch each from Maxio | `Subscriptions.ReadSubscription` (one per locally recorded id) |
| 6 | Tests on the in-memory provider (double submit, concurrent claim, provider refusal releases claim, connection failure settles) using an `HttpClient` stub | none |

Repo conventions to imitate (one exemplar each, all read): endpoint = `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (`IEndpoint<IResult, TRequest, deps>`, `AddRoute`, `[Authorize(... AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, `.WithTags`, request/response as partial files per endpoint folder, e.g. new folder `SubscriptionEndpoints/`); specification = `src/ApplicationCore/Specifications/CustomerOrdersSpecification.cs`; entity config = `src/Infrastructure/Data/Config/BasketConfiguration.cs` (picked up by `ApplyConfigurationsFromAssembly` in `src/Infrastructure/Data/CatalogContext.cs`); repository = `IRepository<T>`/`EfRepository<T>` (`T : class, IAggregateRoot`, `src/Infrastructure/Data/EfRepository.cs`), registered open-generic in `Program.cs`; entity base = `src/ApplicationCore/Entities/BaseEntity.cs` (int `Id`) and `.../BuyerAggregate/Buyer.cs` (private ctor + guard clauses); errors: `src/PublicApi/Middleware/ExceptionMiddleware.cs` maps only `DuplicateException` -> 409, everything else -> 500, so expected outcomes (409 in progress, 422 unknown plan, 502 Maxio failure) are returned as `Results.*` by the endpoint.

Caller identity (read in `src/Infrastructure/Identity/IdentityTokenClaimService.cs`): the JWT carries ONLY `ClaimTypes.Name` (the username) and `ClaimTypes.Role`. There is no user-id or email claim. The userId key is therefore the `ClaimTypes.Name` value; email comes from `UserManager<ApplicationUser>` (already registered in `Program.cs`; `ApplicationUser` adds no fields beyond `IdentityUser`).

## 2. CONTRACT SHEET

⚠ Signatures below are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All operations: controller on `client.<Group>` (root `MaxioAdvancedBilling.MaxioAdvancedBillingClient`); tail params `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; auth `options.BasicAuth`; server group `Production`; throw-only; no SDK pagination (map silent). `ApiException<T>` = `MaxioAdvancedBilling.Core.Exceptions.ApiException<T>`; `RawError` = `MaxioAdvancedBilling.Core.ErrorResponse.RawError`.

| Controller · signature | Request record + members | Body model + fields | Response envelope + fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (accepts id or `handle:<handle>` — rule `listProductsForProductFamily` "handle: prefix"); optional: `Page: int = 1`, `PerPage: int = 20` (rule `every-request.21`: max 200), `IncludeArchived: bool?`; left out: `DateField`, `Filter`, `StartDate/EndDate/StartDatetime/EndDatetime`, `Include` | none | `System.Collections.Generic.IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `.Product` (`MaxioAdvancedBilling.Models.Product`, required): `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `RequireCreditCard (require_credit_card): bool?`, `TrialInterval (trial_interval): int?`, `InitialChargeInCents (initial_charge_in_cents): long?`, `ArchivedAt (archived_at): DateTimeOffset?`, `Id (id): int?` (never persisted or hard-coded) | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` [fallback] | none from the SDK; `Page`/`PerPage` are request members, so the page loop is manual (see PAGED READS) | `map/operations/ProductFamilies.md`; `Models/Product.cs`, `Models/ProductResponse.cs`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs` |
| `client.Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` (query `reference`) | none | `MaxioAdvancedBilling.Models.CustomerResponse` -> `.Customer` (`MaxioAdvancedBilling.Models.Customer`, required): `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | B: `ApiException<RawError>` (`StatusCode`, `ReadAsString()`); an absent customer is a non-2xx here — branch on `StatusCode == 404` (UNVERIFIED: the map names no typed 404 for this operation) | none | `map/operations/Customers.md`; `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `client.Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (optional on the record, but the call is empty without it) | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required` with `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (carry it: it is the dedupe key, rule `createCustomer.1`); left out: address fields, `Organization`, `Locale`, `VatNumber`, `EntityIdentifier*`, `Surcharging`, `BrandingThemeId` | `MaxioAdvancedBilling.Models.CustomerResponse` -> `.Customer.Id (id): int?` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422] · `TryGetRawError` [fallback] | none | `map/operations/Customers.md`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `client.Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`; fields set: `ProductHandle (product_handle): string?` (rule `createSubscription.8`: product handle/id needed), `CustomerId (customer_id): int?` (rule `createSubscription.21`: a customer identifier needed), `Reference (reference): string?`; no member is `required` — the endpoint prose ties acceptance to product + customer identifier. Left out (plan has no trial/setup fee, no payment method): `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes`, `PaymentCollectionMethod` (see Blocker B1), `NextBillingAt` (rule `createSubscription.41`: a future value suppresses charges and the first payment), `InitialBillingAt`, `DeferSignup`, `Components`, `Coupon*`, `CustomPrice` | `MaxioAdvancedBilling.Models.SubscriptionResponse` -> `.Subscription?` (`MaxioAdvancedBilling.Models.Subscription`): `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (the next billing date), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Product (product): MaxioAdvancedBilling.Models.Product?` (null when the site is catalog-built from components; rule `createSubscription.10`), `Reference (reference): string?` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Subscription.cs` |
| `client.Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` | `Reference: string?` (query `reference`; nothing marked required — it is the only input, so it must be set) | none | `MaxioAdvancedBilling.Models.SubscriptionResponse` (fields as above) | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md` |
| `client.Subscriptions.ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Include: IReadOnlyList<MaxioAdvancedBilling.Models.Enums.SubscriptionInclude>?` (left out) | none | `MaxioAdvancedBilling.Models.SubscriptionResponse` -> `.Subscription` (fields as above) | B: `ApiException<RawError>` | none | `map/operations/Subscriptions.md` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| the plan handle a caller posts must be one of the plans this application offers (the non-archived products of the configured family) | `CreateSubscription` (`ProductHandle`) ← `ListProductsForProductFamily` | before `CreateSubscription`: the subscribe service re-reads the offered plans (same read as `GET /api/subscription-plans`) and rejects a handle not in that result with 422; no lookup-by-handle is used, because proving the handle exists is not proving it is offered |
| the Maxio customer id passed to `CreateSubscription` must be the one this application stored for the calling user, never one the caller supplies | `CreateSubscription` (`CustomerId`) ← `CreateCustomer` / `ReadCustomerByReference` (result stored in the customer-link row) | before `CreateSubscription`: the id is read from the caller's customer-link row; the request body has no customer field |
| a subscription id read for `GET /api/my-subscriptions` must be one this application recorded for the calling user | `ReadSubscription` (`SubscriptionId`) ← `CreateSubscription` (result stored in the claim row) | before `ReadSubscription`: ids come only from the caller's rows in the claim store |

### Enum values needed

| Enum (`MaxioAdvancedBilling.Models.Enums`) | Members used (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` (pending), `Trialing`, `Assessing`, `Active` (active), `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`, `FailedToCreate` (failed_to_create) — open enum: pass `state`'s wire value through via `TryGetKnownValue`/`Match`, never switch exhaustively | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (day), `Month` (month) | `Models/Enums/IntervalUnit.cs` |

### Client construction / auth / server facts

| Fact | Value | Source |
| --- | --- | --- |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; options `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`; DI `services.AddMaxioAdvancedBillingClient(options => ...)` | `sdk-map.md` Getting a client |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (username is the API key, password is `x`) | `sdk-map.md` Servers & auth |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (template `https://{site}.chargify.com`; default `"subdomain"`) | `sdk-map.md` Servers & auth |
| Base URL override | when `Maxio:BaseUrl` is set: `options.Server.Production.Us.BaseUrl = <value>` (a literal URL without placeholders is used as-is); set before the client is built | `sdk-map.md`; skill `dotnet-configuration-resilience` |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default, the only one used; `Eu` = `{site}.ebilling.maxio.com`) | `sdk-map.md` |
| Family path value | `"handle:" + <Maxio:ProductFamilyHandle>` for `ListProductsForProductFamilyRequest.ProductFamilyId` | business-rules `operations/product-families.md` (`listProductsForProductFamily`) |
| Namespaces | `MaxioAdvancedBilling` (client), `.Servers`, `.Models`, `.Models.Enums`, `.Errors`, `.Requests.<Controller>`, `.Core.Exceptions`, `.Core.ErrorResponse`, `.Core.Configuration`, `.Core` (`RequestOptions`) — each needs its own `using` | `sdk-map.md` |
| Project reference | `dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` (local to this machine; say so on hand-over). Repo apps are `net8.0` (`Directory.Packages.props`), the SDK offers `net10.0;netstandard2.0`, so the app consumes the `netstandard2.0` build; building the SDK needs a .NET 10 SDK (installed: 10.0.401). Whether central package management and `global.json` (`8.0.x`) allow it is `UNVERIFIED` until the first build | `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, `Directory.Packages.props`, `global.json` |

### Business rules that change the plan

| Rule id | Effect on the plan |
| --- | --- |
| `createCustomer.1` | Maxio refuses a duplicate customer `reference` -> reference = deterministic value derived from the username, looked up with `ReadCustomerByReference` first, reused instead of creating a second |
| `createCustomer.2/.3` | none: country/state are not sent |
| `createSubscription.8`, `.21` | send `ProductHandle` and `CustomerId` |
| `createSubscription.19` | paid product and no payment method -> may be refused; see Blocker B1 |
| `createSubscription.41/.42` | do not send `NextBillingAt`; with it absent, initial charges are assessed at creation |
| `createSubscription.2` | `signup_success`/`payment_success` webhooks are sent per signup; this plan registers no webhook endpoint (out of scope) |
| `every-request.21` | `per_page` max 200 on the plan list |
| `every-request.23` | at most 4 concurrent Maxio calls per site: the subscribe handler issues them sequentially |
| `every-request.33..37` | `uniqueness_token` is a body-level duplicate guard that spends on receipt and does not replay; see PRODUCTION READINESS row 5 |
| `every-request.15` | response timestamps carry the site's UTC offset; return `DateTimeOffset` unchanged |

## 3. Trap notes

| Step | Hazard | Skill |
| --- | --- | --- |
| Client DI (1) | the options object, its `Server.Production.Us` site/base-URL members and the credentials are captured when the client is first resolved; `Environment` and `Server` behave differently after construction; an unconfigured credential fails only on first call | MUST load maxio:dotnet-client-initialization, MUST load maxio:dotnet-authentication |
| Every call (3-5) | per-attempt timeouts do not bound a call, and a retry count that is fine for reads changes what a POST can do to the provider | MUST load maxio:dotnet-configuration-resilience |
| Plan read (3) | `ListProductsForProductFamily` returns a plain list, not a pager; stopping conditions and what a cut-short result must look like are yours | MUST load maxio:dotnet-configuration-resilience |
| Enum/state mapping (3,4,5) | SDK enums are open string types, not C# enums; `Product`/`Subscription` fields are all nullable | MUST load maxio:dotnet-models |
| Request records (3-5) | one request record per call, each with its own namespace under `Requests.<Controller>`; an operation's return type is its envelope, one level deeper than the payload | MUST load maxio:dotnet-calling-endpoints |
| Error boundary (3-5) | Case A and Case B exception shapes differ per operation; a malformed body is a third type; connection failure and timeout are different again from `ApiException` | MUST load maxio:dotnet-error-handling |
| Customer-not-found (4c) | `ReadCustomerByReference` signals absence through its error path, not an empty result | MUST load maxio:dotnet-error-handling |
| Tests (6) | the SDK is stubbed at the `HttpClient` seam, not by faking operations | MUST load maxio:dotnet-testing |

## 4. REQUIRED READING

Load all of these before implementation starts:

- maxio:dotnet-client-initialization · step 1 (DI registration, HttpClient lifetime, options)
- maxio:dotnet-authentication · step 1 (Basic credential, startup check)
- maxio:dotnet-calling-endpoints · steps 3-5 (request records, envelopes)
- maxio:dotnet-models · steps 3-5 (open enums, nullability, wire names)
- maxio:dotnet-error-handling · steps 3-5 (catch ladder)
- maxio:dotnet-configuration-resilience · steps 1, 3-5 (timeouts, retries, server selection, logging, unknown outcomes)
- maxio:dotnet-testing · step 6

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials are bound from `IConfiguration` (`Maxio:ApiKey`, user-secrets in dev via the existing `UserSecretsId` of `src/PublicApi/PublicApi.csproj`, env var `Maxio__ApiKey`-style provider in deployment — config key, not a raw SDK variable). The SDK's own `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` variables are NOT the source. An options class with `[Required]` on `ApiKey`, `Subdomain`, `ProductFamilyHandle` (`BaseUrl` optional; when present must be an absolute `http(s)` URI) uses `.ValidateDataAnnotations().ValidateOnStart()`, so the host refuses to boot on a missing or blank value; the password half is the literal `x`, nothing to check. Error message names the key, never the value. `UNVERIFIED`: that `Program.cs`'s early `Dependencies.ConfigureServices` ordering lets `ValidateOnStart` run before the first request (the host runs it at start) |
| 2 | Secret sourcing & rotation | `ApiKey` only from user-secrets/deployment config; never in `appsettings*.json` or any repo file. The DI registration builds the options once, when the client is first resolved, and the singleton keeps them: a rotated key takes effect on process restart. Rotation without restart is not required (YOUR CALL — not in the map: restart-to-rotate accepted) |
| 3 | Total timeout budget | `options.Timeout` = 10 s per attempt (set explicitly; default is 100 s). Whole-call bound: one `Bounded` helper in the Maxio service class links `HttpContext.RequestAborted` and `CancelAfter(30 s)` (value from config with 30 s default, YOUR CALL — not in the map), and ONE such token is passed to every Maxio call inside a request (subscribe issues up to 4 sequential calls: plan list, customer lookup, customer create, subscription create). `HttpClient.Timeout` is infinite under `AddMaxioAdvancedBillingClient`. Worst-case sums are bounded by the token, not by attempts x timeout |
| 4 | Write-retry ownership | POST is not in the SDK's idempotent methods, so `CreateCustomer` and `CreateSubscription` are not resent on 500, connection reset or timeout, but ARE resent on 408/425/429/503 (the SDK takes those as "not processed"). Decision: both writes carry `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }`; the reads (`ListProductsForProductFamily`, `ReadCustomerByReference`, `FindSubscription`, `ReadSubscription`) keep client retries. The caller is not asked to retry a 5xx |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: no real key on `CreateCustomerOperationRequest` (only `Body`) or `CreateCustomerRequest`; the dedupe key is the customer `Reference` member (rule `createCustomer.1`, Maxio refuses a duplicate reference — `UNVERIFIED` live), reconciled with `ReadCustomerByReference`. `CreateSubscription`: no real key on the record or body; `CreateSubscription.Reference` carries a deterministic value (the claim's key) so `FindSubscription` can reconcile; whether Maxio refuses a duplicate subscription reference is not stated, so the local claim is the guard. The injected `Idempotency-Key` header is not a key and is not cited. Maxio's body-level `uniqueness_token` (rules `every-request.33-.37`) has no member on either record; `CreateSubscriptionRequest`/`CreateCustomerRequest` do expose an `AdditionalProperties` extension-data bag, so it could be sent top-level — `UNVERIFIED` whether the SDK writes extension data at the top level; if used it is a belt beside the claim, never instead, and a 409 means "first request arrived, outcome unknown" -> reconcile |
| 6 | Observability | `Information`: subscribe start/finish with caller username, plan handle, Maxio ids. `Warning`: 4xx/422 from Maxio (status + `ErrorListResponse1`/`CustomerErrorResponse1` messages, no request body), claim collisions, reconcile triggered. `Error`: 5xx, deserialization failures, connection/timeout. The map names no correlation id in Maxio error bodies; log the application's own request correlation id (`BaseRequest.CorrelationId()` is used by the existing endpoints, `src/PublicApi/BaseRequest.cs`, `UNVERIFIED` that it reaches the subscribe endpoint) with the HTTP status and operation name |
| 7 | Sensitive data | Yes: `CreateCustomer` and `CreateSubscription` bodies carry personal data (name, email). `LogRequestBody` stays off, `options.Logging.LoggerFactory` is assigned explicitly (DI fills it; confirm it is non-null so the `MAXIO_ADVANCED_BILLING_LOG` variable is disarmed), `LogRequestHeaders` off; own diagnostics never echo a body |
| 8 | Environment selection | Groups touched: `Production` only (customers, subscriptions, products; `Ebb` is not touched). Environment `Us`. The SDK declares no sandbox environment: sandbox traffic is kept away from live by `Maxio:Subdomain` naming the sandbox site, and, when needed, `Maxio:BaseUrl` (set verbatim as `Server.Production.Us.BaseUrl`). Each deployment sets `Maxio:Subdomain` (and optionally `Maxio:BaseUrl`) in its own secret store; this task is sandbox only |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS (two rows). Claim is a primary-key insert into the app's own DB (`CatalogContext`), taken before each Maxio write |
| 10 | Partial results | See PAGED READS: the plan list returns a response object with `IsComplete` (false when the page cap hit); `GET /api/my-subscriptions` reads only locally recorded ids, no paging |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES: settled in the failing write's own `catch` |

**DUPLICATE CLAIMS**

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Create Maxio customer (`CreateCustomer`) for a user | New entity (e.g. `MaxioCustomerLink`, `IAggregateRoot`) in `CatalogContext` via `IRepository<T>`; natural primary key = username (the JWT `ClaimTypes.Name`), columns: `MaxioCustomerId` (nullable until known), `Status` (`Claimed`/`Linked`/`Unknown`), timestamps. Row inserted BEFORE the Maxio call; the Maxio customer `Reference` is derived from the same key. Released (row deleted) when Maxio refuses the create with 422 | Primary-key violation on the second insert for the same username (primary keys are enforced by the in-memory provider and by SQL Server; no unique index relied upon) | `catch (Microsoft.EntityFrameworkCore.DbUpdateException)` (and the in-memory duplicate-key exception — exact type `UNVERIFIED`, pin it with a test) around the claim `AddAsync`; on catch the loser loads the existing row: `Linked` -> use its id; `Claimed`/`Unknown` -> reconcile with `ReadCustomerByReference`, or return 409 if still in progress | `SubscriptionService.TryClaimAsync` (claim in `EnsureCustomerAsync`) -> `SubscriptionService.CreateCustomerAsync` (`Customers.CreateCustomer`); catch: `TryClaimAsync` catches `DbUpdateException`/`ArgumentException` (the in-memory provider raises `ArgumentException`, pinned by `ConcurrentDoubleSubmit_...` test) |
| Create Maxio subscription (`CreateSubscription`) for (user, plan) | New entity (e.g. `SubscriptionEnrollment`, `IAggregateRoot`) in `CatalogContext`; composite primary key = (username, plan handle); columns: `MaxioSubscriptionId` (nullable), `Reference` (the value sent as `CreateSubscription.Reference`), `Status` (`Claimed`/`Active`/`Unknown`), timestamps. Inserted after the customer step and BEFORE the Maxio call. Released on Maxio 422 refusal | Composite primary-key violation on the second insert (a double click on the same plan collides; a different plan does not — YOUR CALL — not in the map: one subscription per user per plan, no re-subscribe after cancel in this scope) | `catch (Microsoft.EntityFrameworkCore.DbUpdateException)` around the claim `AddAsync`; the loser reads the row and returns its recorded result (200 with the stored subscription) when `Active`, otherwise 409 "in progress" and never calls Maxio | `SubscriptionService.TryClaimAsync` (in `EnsureSubscriptionAsync`) -> `SubscriptionService.CreateSubscriptionAsync` (`Subscriptions.CreateSubscription`) |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plans) | `PerPage = 200` per call and a page cap constant (e.g. 10 pages, YOUR CALL — not in the map); stops on an empty page or a page shorter than `PerPage` (rule: past-the-end page returns empty) | the service returns a result type with `IsComplete: bool`; the endpoint response DTO exposes it as a field (`isComplete`), and the subscribe path refuses to validate a handle against an incomplete list | `SubscriptionService.GetPlansCoreAsync` sets `PlanListResult.IsComplete`; surfaced as `isComplete` by `ListSubscriptionPlansEndpoint`; `SubscribeAsync` refuses a handle when incomplete |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | customer `Reference` (derived from the username) | `SubscriptionService.CreateCustomerAsync` `catch (Exception ex) when (IsUnknownOutcome(ex))` -> `FindCustomerIdAsync`, else `LinkStatus.Unknown`, settled by the next `EnsureCustomerAsync` | (customer path shares the subscription-write test pattern; covered live) |
| `CreateSubscription` | `Subscriptions.FindSubscription` (404 -> `TryGetNoContent`: not created) | subscription `Reference` stored in the claim row | `SubscriptionService.CreateSubscriptionAsync` `catch (Exception ex) when (IsUnknownOutcome(ex))` -> `FindSubscriptionAsync`, else `EnrollmentStatus.Unknown`, settled by `EnsureSubscriptionAsync` / `GetMySubscriptionsAsync` | `SubscriptionServiceTests.ConnectionFailureOnCreateSubscription_IsSettledByReReadingByReference` and `..._RecordsUnknown...` |

The `catch` for `SdkConnectionException` / `SdkTimeoutException` (and `ResponseDeserializationException` on a 2xx) re-reads in place; if the re-read also fails the row is marked `Unknown` and the next subscribe/list for that user settles it by the same re-read before doing anything else. Not found after a clean re-read -> release the claim and report failure.

## 6. Assumptions & Blockers

**Blockers**

- **B1 (potential refusal, `UNVERIFIED`): payment method.** The task says plans require no payment method, but business rule `createSubscription.19` (loud) says Maxio refuses subscribing to a paid product, or one whose options require payment information, without a payment method; `eshop-pro` costs $299/mo and `basic-plan` $29/mo. The plan sends no payment profile and no `PaymentCollectionMethod`. Mitigation in the plan: the plan list surfaces `Product.RequireCreditCard`; subscribe returns 422 locally when it is true. Whether Maxio accepts these specific seeded plans without a payment method can only be confirmed against the sandbox; if it refuses (422 via `TryGetErrorListResponse1`), this scope cannot subscribe those plans without a payment-profile capability that is out of scope.
- No SDK capability gap found for the three endpoints. Maxio offers no product-by-handle lookup in the scope used and none is needed (the family list is the offered set). The map offers no filter on `ReadCustomerByReference` beyond `reference`.

**Assumptions**

- Caller identity key is the JWT `ClaimTypes.Name` (username): the token has no user-id or email claim (read in `IdentityTokenClaimService.cs`). The Maxio customer email is read from `UserManager<ApplicationUser>.FindByNameAsync(...).Email`.
- `CreateCustomer` requires `FirstName` and `LastName`, which the app's `ApplicationUser` does not store. YOUR CALL — not in the map: how they are populated (e.g. username as first name and a fixed placeholder or the email local part as last name) — decide at implementation and tell the user.
- "Default plan" (`eshop-pro`): no product-level default flag is exposed on `Product`; no default is hard-coded. YOUR CALL — not in the map: whether the plans endpoint orders or flags a default (e.g. an optional config key); with no config, plans are returned in Maxio's order.
- `Maxio:ProductFamilyHandle`, plan handles and ids are never hard-coded; plans resolve from the family list; Maxio numeric ids are returned/recorded only as data.
- The SQL Server path needs an EF migration for the two new tables (the in-memory provider ignores migrations); `src/Infrastructure/Data/Migrations` holds the existing ones. YOUR CALL — not in the map: add a hand-written or tool-generated migration (the latter needs `dotnet ef`/LocalDB, not available for the in-memory run).
- Exact exception type the in-memory provider raises on a duplicate primary key is not verified; pin it in the claim-collision test.
- No webhook endpoint, cancel, change-plan or payment-profile management is in scope.

## 7. Source labels

Used in the cells above: map page (`map/operations/*.md`), map-named SDK source files, business-rules ids (`createCustomer.1`, `createSubscription.8/.19/.21/.41`, `every-request.15/.21/.23/.33-.37`), repo files read (named in §1), `UNVERIFIED` (live traffic needed) and `YOUR CALL — not in the map`.


## 8. Decisions settled at implementation (replaces every `YOUR CALL` above)

- **B1 resolved against the sandbox:** Maxio refused the $299 plan with "No payment method was on file". `CreateSubscription.PaymentCollectionMethod` (a member of the SDK model, so no gap) is now sent: `SubscriptionService.CreateSubscriptionAsync`, value from optional `Maxio:PaymentCollectionMethod` (default `remittance`, validated at startup in `MaxioServiceCollectionExtensions`; use `invoice` on statement-based sites).
- Customer first/last name: username / literal "eShopOnWeb Customer" (`CreateCustomerAsync`); email from `UserManager`.
- Default plan: no default flagged; plans returned in Maxio order (`GetPlansCoreAsync`).
- One subscription per user per plan (composite PK, `SubscriptionEnrollmentConfiguration`); no re-subscribe after cancel.
- Request budget 30 s (`Maxio:RequestBudgetSeconds`), attempt timeout 10 s (`Maxio:AttemptTimeoutSeconds`), `SubscriptionService.Budget`; plan page cap 10 x 200 (`MaxPages`).
- Restart-to-rotate for the API key (options captured by the singleton in `AddMaxioSubscriptions`).
- Migration: tool-generated `AddMaxioSubscriptions` (`src/Infrastructure/Data/Migrations`), AlterColumn noise from snapshot drift removed by hand so it only creates the two tables.
- Stale claim: a `Claimed` row older than 2 minutes is reconciled by reference, released if nothing exists at Maxio (`StaleClaimAge`).
- `ReadCustomerByReference` 404 and `FindSubscription` 404 were handled as "absent" (`FindCustomerIdAsync`, `FindSubscriptionAsync`); confirmed live for the subscription path by the sandbox run.
