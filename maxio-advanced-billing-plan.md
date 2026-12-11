# Maxio Advanced Billing plan: eShopOnWeb "Subscribe"

SDK root (plugin-relative): `sdk/dotnet/` (all `src/...` and `map/...` paths below are relative to it). Business rules: `business-rules/` (ids in parentheses).

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Bind `Maxio:` settings (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl); register the singleton `MaxioAdvancedBillingClient`; host fails to start on a blank/missing ApiKey, Subdomain or ProductFamilyHandle. | none |
| 2 | `GET /api/subscription-plans`: list products of the configured family (`handle:<ProductFamilyHandle>`), page until a short/empty page, drop archived, return handle/name/price/interval. | `client.ProductFamilies.ListProductsForProductFamily` |
| 3 | `POST /api/subscriptions` (JWT, identity from token): (a) validate `planHandle` is in the step-2 set; (b) CLAIM: insert `SubscriptionClaim` row keyed by userId in the app store (CatalogContext); (c) ensure Maxio customer (reference = userId): `ReadCustomerByReference`, on 404 `CreateCustomer`; (d) `CreateSubscription` with product handle, customer_id, reference = userId; (e) record customer id, subscription id, state, price, next billing date on the claim row; (f) return confirmation (plan/price/state/next billing date). | `ProductFamilies.ListProductsForProductFamily`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Subscriptions.CreateSubscription` |
| 4 | `GET /api/my-subscriptions`: look up caller's claim row; if it holds a Maxio customer id, read live state from Maxio and return it. | `Customers.ListCustomerSubscriptions` (or `Subscriptions.ReadSubscription` by stored id) |
| 5 | Persistence: `SubscriptionClaim` entity + EF config (key = userId) in `CatalogContext`; EF migration for the SQL Server path (in-memory path needs none). | none |

No capability the task needs is missing from the SDK. See §6 for assumptions.

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common tail on every operation: `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. Auth: `options.BasicAuth` on all rows. Server group `Production`. Return is the bare body (no status/headers).

| Controller property | Method signature | Request record + members | Body model + fields | Response envelope + fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (the id OR `"handle:" + handle`); `Page: int` (default 1, min 1); `PerPage: int` (default 20, max 200); `IncludeArchived: bool?` (leave null = archived excluded); others (DateField, Filter, dates, Include) left out | none | `ProductResponse.Product` (required) -> `MaxioAdvancedBilling.Models.Product`: `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `TrialPriceInCents (trial_price_in_cents): long?`, `InitialChargeInCents (initial_charge_in_cents): long?`, `RequireCreditCard (require_credit_card): bool?`, `Id (id): int?` (do NOT store/expose; numeric ids not stable) | **Case A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` [fallback] | page-based, `Page`/`PerPage`; empty page = end (rule listProductsForProductFamily page-past-last); cap 200/page | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs`; handle prefix rule `createProduct.7` |
| `client.Customers` | `Task<CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` (query `reference`) | none | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` (required) -> `Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | **Case B** `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`: `StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`, `ReadAsBytes()`. A missing reference arrives as a non-2xx here: treat `StatusCode == 404` as "not found" (404 as the not-found code is UNVERIFIED, see §7) | none | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`, `Models/Customer.cs`; label for 404: UNVERIFIED |
| `client.Customers` | `Task<CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (nothing marked required on the record, but the call is useless without it) | `CreateCustomerRequest`: `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required` -> `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; carried optional: `Reference (reference): string?` (set = userId; a duplicate reference is refused, rule createCustomer.1); left out: address/tax/locale/org/surcharging/branding fields (note `organization` defaults to first+last name, createCustomer.14) | `CustomerResponse.Customer.Id (id): int?`, `.Reference` | **Case A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422], `TryGetRawError(out RawError?)` [fallback] | none | `map/operations/Customers.md`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs`; rules `createCustomer.1`, `.14` |
| `client.Subscriptions` | `Task<SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest`: `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`. `CreateSubscription` marks nothing required; docs tie acceptance to: `ProductHandle (product_handle): string?` (the plan), `CustomerId (customer_id): int?` (existing customer; one of customer_id/customer_reference/customer_attributes is needed, createSubscription.21), `Reference (reference): string?` (set = userId, used for reconciliation). Left out on purpose: `ProductPricePointHandle`, coupons, `PaymentCollectionMethod`, `InitialBillingAt`, `PaymentProfileId`/`PaymentProfileAttributes`, `CustomerAttributes`/`CustomerReference`, custom prices (task: no trial/setup fee, payment method not required). A paid product normally needs a payment method (rule createSubscription.19); the task says the plans do not require one: if Maxio refuses, it is a Blocker discovered at runtime (see §6). | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription: Subscription?` (nullable envelope member!) -> `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `ProductPriceInCents (product_price_in_cents): long?`, `Reference (reference): string?`, `Product (product): Product?` (Handle, Name, Interval, IntervalUnit), `Customer (customer): Customer?` | **Case A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422], `TryGetRawError(out RawError?)` [fallback] | none | `map/operations/Subscriptions.md`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs`, `Models/Subscription.cs`, `Models/SubscriptionResponse.cs`; rules `createSubscription.19`, `.21` |
| `client.Customers` | `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int, required` | none | each `SubscriptionResponse.Subscription?`: same fields as above | **Case B** `ApiException<RawError>` | none declared on the page | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Include` left out | none | as above | **Case B** `ApiException<RawError>` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ReadSubscriptionRequest.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` | `Reference` (query `reference`; the page lists no required member, so set it) | none | as above | **Case A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404], `TryGetRawError(out RawError?)` [fallback] | none | `map/operations/Subscriptions.md`; used only for the UNKNOWN OUTCOMES row |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `planHandle` accepted by subscribe must be a handle returned by the plan list for the configured family (non-archived), compared exactly against `Product.Handle`. A `ReadProductByHandle` lookup is NOT sufficient (it proves existence anywhere on the site, not membership in the family). | `CreateSubscription` (product_handle) <- `ListProductsForProductFamily` (`handle:<Maxio:ProductFamilyHandle>`) | In the subscribe service, before the claim write and before `CreateSubscription`: it calls the same plan-listing method `GET /api/subscription-plans` uses and rejects (400) a handle not in the result. The result is re-read per request (no cache) or cached with a short TTL; the allowed set must never come from client input. |
| The Maxio customer used on the subscription is the one stored/looked up by this app's reference (= userId from the token), never a customer id supplied by the caller. | `CreateSubscription` (customer_id) <- `ReadCustomerByReference` / `CreateCustomer` | In the subscribe service: customer id comes from the two customer calls only; the request body carries only `planHandle`. |

Enum tables needed:

| Enum (`MaxioAdvancedBilling.Models.Enums`) | Values used | Source |
| --- | --- | --- |
| `SubscriptionState` (open string enum; read with `.Value`, `TryGetKnownValue`, `Match`) | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`. The API returns the wire string `.Value`; pass unknown values through unchanged. | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` ("day"), `Month` ("month"); expose `.Value` | `Models/Enums/IntervalUnit.cs` |

Client construction / auth / server facts:

| Fact | Value | Source |
| --- | --- | --- |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI: `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)` (`MaxioAdvancedBilling` namespace; extension in `ServiceCollectionExtensions.cs`), singleton | `sdk-map.md`; `ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Site / host | `Maxio:Subdomain` -> `options.Server.Production.Us.Site` (and `.Eu.Site`); default `Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` | `Servers/ProductionOptions.cs` |
| BaseUrl override | `Maxio:BaseUrl`, when set, is assigned verbatim to `options.Server.Production.Us.BaseUrl` and `.Eu.BaseUrl` (`string`, template default `https://{site}.chargify.com`; a literal URL with no `{site}` is used as is). When unset, leave the SDK default. Only the `Production` group is touched; `Ebb` (events.chargify.com) is not used by this scope. | `Servers/ProductionOptions.cs` |
| Product-family path | `ProductFamilyId = "handle:" + Maxio:ProductFamilyHandle` | request-record doc; rule `createProduct.7` |
| Timeout / retry | `options.Timeout` default 100 s **per attempt**; `RetryOptions` default 3 retries, backoff 1 s x2, retried verbs GET/HEAD/PUT/DELETE/OPTIONS, statuses 408/425/429/500/502/503/504 | `sdk-map.md` |

### Trap notes

1. Plan list: `ListProductsForProductFamily` is paged and silently returns at most one page; a first page of 20 hides plans. MUST load `maxio:dotnet-configuration-resilience`.
2. Subscribe sequence: three SDK writes/reads, two of them with different error cases (A and B); a Case-B 404 on the customer lookup is the expected path, not a failure. MUST load `maxio:dotnet-error-handling`.
3. `SubscriptionResponse.Subscription` and most inner fields are nullable; reading them blindly yields NREs or fake zeros. MUST load `maxio:dotnet-models`.
4. DI registration and options lifetime: a mis-built options object (credentials, host, BaseUrl) only fails at first call. MUST load `maxio:dotnet-client-initialization` and `maxio:dotnet-authentication`.
5. A POST that times out may or may not have been applied; the SDK's own header does not dedupe it. MUST load `maxio:dotnet-configuration-resilience`.
6. Enum and union reading (`SubscriptionState`, `IntervalUnit` are not C# enums). MUST load `maxio:dotnet-models`.
7. Request-record shape and `requestOptions`/`cancellationToken` arguments for each call. MUST load `maxio:dotnet-calling-endpoints`.
8. Tests need the HttpClient stub seam. MUST load `maxio:dotnet-testing`.

### REQUIRED READING (load all before implementing)

- `maxio:dotnet-error-handling` · every step's try/catch, Case A/B
- `maxio:dotnet-client-initialization` · step 1 DI registration
- `maxio:dotnet-authentication` · step 1 credentials and fail-fast
- `maxio:dotnet-calling-endpoints` · steps 2-4
- `maxio:dotnet-models` · steps 2-4 nullability, enums
- `maxio:dotnet-configuration-resilience` · retries, timeout, BaseUrl, pagination
- `maxio:dotnet-testing` · tests

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 3. Repo conventions (read-only survey; one exemplar each)

| Convention | Exemplar to imitate |
| --- | --- |
| Endpoint: `IEndpoint<IResult, ...>` class with `AddRoute` (MinimalApi.Endpoint), `app.MapGet("api/...")`, `.Produces<T>()`, `.WithTags(...)`; auto-registered by `AddEndpoints()`/`MapEndpoints()` | `src/PublicApi/CatalogTypeEndpoints/CatalogTypeListEndpoint.cs` |
| JWT-protected endpoint: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (it additionally sets `Roles`; the new ones need no role) |
| Request/response classes per endpoint (`BaseRequest`/`BaseResponse`, partial file naming `X.XRequest.cs`) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemRequest.cs` |
| Duplicate -> `DuplicateException` mapped to 409 by `ExceptionMiddleware`; everything else is 500 | `src/PublicApi/Middleware/ExceptionMiddleware.cs`; `src/ApplicationCore/Exceptions/DuplicateException.cs` |
| Entities extend `BaseEntity` and implement `IAggregateRoot`; repositories `IRepository<T>`/`EfRepository<T>`; EF config classes picked up by `ApplyConfigurationsFromAssembly` | `src/Infrastructure/Data/Config/CatalogTypeConfiguration.cs`; `src/Infrastructure/Data/CatalogContext.cs` |
| DB selection: `UseOnlyInMemoryDatabase` in `Dependencies.ConfigureServices`; SQL Server path uses EF migrations | `src/Infrastructure/Dependencies.cs`; `src/Infrastructure/Data/Migrations/` |
| Settings binding / startup | `src/PublicApi/Program.cs` (`Configure<T>`, `GetRequiredSection`); `UserSecretsId` already on `src/PublicApi/PublicApi.csproj` |
| Identity in token | `src/Infrastructure/Identity/IdentityTokenClaimService.cs`: the JWT carries `ClaimTypes.Name` (= user name) and `ClaimTypes.Role` only; there is no NameIdentifier/sub claim |

SDK reference: not on NuGet; `dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` (machine-local path, tell the user). The repo uses central package management (`Directory.Packages.props`); a ProjectReference is unaffected, but check for transitive package versions on build.

## 4. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials come from `IConfiguration` (`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`), not the SDK's own env vars. At startup (options validation with `ValidateOnStart`, or an explicit check in `Program.cs` before `Build`) the host throws if any of the three is null/whitespace. The Password half is the constant `x` (not a secret). `Maxio:BaseUrl` is optional; when present it must parse as an absolute URI else startup fails. |
| 2 | Secret sourcing & rotation | ApiKey via `dotnet user-secrets` (project already has `UserSecretsId`) in dev and the deployment's configuration provider elsewhere; never in `appsettings*.json` or the repo (appsettings carries no ApiKey value). The DI registration builds the options once, when the singleton client is first resolved, and captures them: a rotated key takes effect only after a process restart. Rotation without restart is not required. |
| 3 | Total timeout budget | SDK `Timeout` is per attempt (100 s default) and retries multiply it, so it is not the caller's budget. Decision: each endpoint creates a linked `CancellationTokenSource` with a 30 s overall deadline (request-aborted token linked), passes its token to every SDK call, and sets `options.Timeout` to 10 s per attempt. GETs may retry (default 3); the total subscribe budget (customer read + create + subscription create) is the 30 s cap. |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` are POST: not in `IdempotentMethods` (GET/HEAD/PUT/DELETE/OPTIONS), so the SDK does not resend them. The app never resends them on its own either; a repeat is only ever the same user re-claiming, which the claim row stops. Reads (`ListProductsForProductFamily`, `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription`) keep SDK default retries. |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: no real key on `CreateCustomerOperationRequest`/`CreateCustomerRequest`; natural key = `customer.reference` (= userId), reconciled with `ReadCustomerByReference` before create and after an ambiguous failure. `CreateSubscription`: no key member on the record or models; natural key = `subscription.reference` (= userId), reconciled with `FindSubscription`. The injected `Idempotency-Key` header is not a key and is not cited. (The docs describe a top-level `uniqueness_token` body field; no model member carries it, so it is not used; `AdditionalProperties` might carry it, UNVERIFIED, and is not relied on.) |
| 6 | Observability | Information: claim won, customer found/created (log userId and Maxio customer id), subscription created (Maxio subscription id, state). Warning: claim rejected as duplicate, plan handle rejected. Error: provider failures, with the HTTP status and, for Case A, the error body's message list from `ErrorListResponse1`/`CustomerErrorResponse1`; for Case B the `RawError.StatusCode` and a bounded `ReadAsString()` prefix. No Maxio-issued correlation id is exposed by the SDK return types, so the app's own request/correlation id is logged beside the status. |
| 7 | Sensitive data | Request bodies carry the shopper's name and email (personal data). `Logging.LogRequestBody` stays off, `options.Logging.LoggerFactory` is assigned explicitly (so the `MAXIO_ADVANCED_BILLING_LOG` env var cannot force body logging), and app logs never echo request bodies or the ApiKey. No card data is handled (payment method not required). |
| 8 | Environment selection | Server groups: `Production` (`https://{site}.chargify.com` US / `https://{site}.ebilling.maxio.com` EU) and `Ebb` (`https://events.chargify.com/{site}`). The scope touches `Production` only. SDK declares no sandbox environment; the sandbox is selected by `Maxio:Subdomain` (the seeded sandbox site) and optionally `Maxio:BaseUrl`; each deployment sets those keys (user-secrets for dev). Default `ServerEnvironment.Us`. Test traffic never points at a live site because the subdomain/BaseUrl are config-only. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. |
| 10 | Partial results | See PAGED READS. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. |

**DUPLICATE CLAIMS**

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` + `CreateSubscription` (the Subscribe flow; one claim covers both, taken before either call) | `SubscriptionClaim` table in `CatalogContext` (the app's own EF store; in-memory when `UseOnlyInMemoryDatabase=true`, SQL Server otherwise), primary key = userId (string, from the token's `ClaimTypes.Name`), columns: status (`Pending`/`Active`), planHandle, maxioCustomerId?, maxioSubscriptionId?, createdAt | Primary-key violation on insert of the second row with the same userId (the PK is refused by the EF in-memory store as well as SQL Server). The insert is its own `SaveChangesAsync` before any SDK call. No pre-read "exists?" check stands in for this. | `catch (DbUpdateException)` around the claim insert (and the EF in-memory provider's key conflict surfaces as `InvalidOperationException` on `Add`/`SaveChanges` when the key is tracked in the same context; both are caught) -> throws `DuplicateException` (409 via `ExceptionMiddleware`) or, if the existing claim is `Active`, returns the stored subscription as the idempotent answer. The claim is released (row deleted) when the provider definitively refuses the call (Case A 422 or Case B 4xx other than an ambiguous outcome); it is kept `Pending` on an unknown outcome. | TBD |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| Plans: `ListProductsForProductFamily` | `PerPage` max 200; loop stops on a page shorter than `PerPage`/empty; plus a hard page ceiling (e.g. 50 pages) as a runaway guard | The plan-list method returns a result type carrying `IsComplete: bool` (false only if the ceiling was hit); the subscribe check treats an incomplete list as failure (503), never as "plan not found"; `GET /api/subscription-plans` response includes `isComplete`. | `SubscriptionService.ListPlansAsync` sets `PlanListing.IsComplete`; `SubscribeAsync` returns 503 when false |
| My subscriptions: `ListCustomerSubscriptions` | The page declares no pagination (single response) | N/A: the page lists none; the response is whatever the operation returns, and the app reads at most the single subscription it stored (`ReadSubscription` by stored id is the primary path), so no cap applies | `SubscriptionService.ListMineAsync` (reads the one stored subscription via `ReadAsync`) |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` (connection fails / timeout / `SdkConnectionException`/`SdkTimeoutException` after possibly sent) | `Customers.ReadCustomerByReference` | `customer.reference` = userId | `SubscriptionService.EnsureCustomerAsync` (`catch (Exception ex) when (IsUnknownOutcome(ex))` re-reads via `FindCustomerAsync`) | not yet covered by an automated test (happy path, duplicate and refusal paths are covered in `SubscriptionEndpointsTests`) |
| `CreateSubscription` (same failure classes) | `Subscriptions.FindSubscription` (fallback: `Customers.ListCustomerSubscriptions` with the stored customer id and match on `Reference`) | `subscription.reference` = userId | `SubscriptionService.CreateSubscriptionAsync` (`catch ... IsUnknownOutcome` re-reads via `FindByReferenceAsync`; a still-Pending claim is reconciled by `HandleExistingClaimAsync` / `TryReconcileAsync`) (if the lookup finds a subscription the claim is completed with it, if 404 the claim is released and a 502 is returned, if the re-read itself fails the claim stays `Pending` and the next call reconciles first) | not yet covered by an automated test |

## 5. Business-rule ids applied

`every-request.33/35/36` (uniqueness_token not available as a model member; reconciliation instead), `every-request.28` (timeout = unknown outcome), `every-request.21` (per_page cap), `createCustomer.1` (reference uniqueness), `createCustomer.14` (organization default), `createSubscription.19` (payment method), `createSubscription.21` (customer identity), `createProduct.7` / `listProductsForProductFamily.1` (handle: prefix; 404 for unknown family), `every-request.14` (null booleans are unknown), `every-request.15` (timestamps carry the site's UTC offset; return as `DateTimeOffset`).

## 6. Assumptions & Blockers

**Assumptions**

1. **User identity**: the JWT built by `IdentityTokenClaimService` carries only `ClaimTypes.Name` (the user name) and roles, no NameIdentifier/sub claim. userId = that name claim (unique in ASP.NET Identity), used as the claim PK, the Maxio customer `reference` and the subscription `reference`. Read from `HttpContext.User`, never from the request body. The customer's first/last name/email are not in the token: they are read from `UserManager<ApplicationUser>` (email) with the user name as first-name fallback; DECIDED: `ApplicationUser` has Email (seeded users have one); first name = email local part, last name `(eShopOnWeb)`, falling back to the user name if no email (`EnsureCustomerAsync`).
2. **One subscription per user**: the claim PK is userId alone (as the task specifies), so a second subscribe by the same user, even to another plan, is refused with 409 rather than creating another subscription. Changing plans is out of scope.
3. **Payment method not required** (task statement). Rule `createSubscription.19` says Maxio refuses paid products without a payment method; the plan sends none as instructed. If the sandbox refuses with a 422, that is a runtime Blocker to report back, not something the code should paper over (no invented payment profile).
4. **Price shown** is the product's `PriceInCents` with `Interval`/`IntervalUnit`; the `$299/mo default` wording is read as the plan's default price point price. No price point is requested (`ProductPricePointHandle` left out, so the default point is used). Numeric product/price-point ids are never stored or exposed; only handles.
5. **`GET /api/my-subscriptions`** returns the caller's stored subscription refreshed from Maxio; if Maxio is unreachable it returns 502 rather than stale state silently (state is Maxio's, system of record). A user with no claim gets an empty list; a `Pending` claim is reconciled (via `FindSubscription`) before answering.
6. New `SubscriptionClaim` entity lives in `ApplicationCore/Entities` (implements `IAggregateRoot`) with an EF configuration in `Infrastructure/Data/Config`; an EF migration is added for SQL Server; no new infrastructure.
7. Maxio sandbox seed data (family `eshop-subscribe`, plans `eshop-pro`, `basic-plan`) is assumed to exist; the metered component `api-call` is not used by Subscribe (no component calls in scope).
8. A 404 from `ReadCustomerByReference` is assumed to mean "no customer with that reference" (labelled UNVERIFIED; the page declares Case B, so any other 4xx/5xx is a failure, not "not found").

**Blockers**: none from the SDK surface. Every operation the hero flow needs is present in the map.

## 7. Source labels / UNVERIFIED

| Item | Label |
| --- | --- |
| Operation signatures, request records, models, error cases in §2 | the map page and file named in each row's source cell |
| `ReadCustomerByReference` returns 404 for an unknown reference (and nothing else about its error body) | UNVERIFIED: Case B gives only `RawError.StatusCode`; code must treat 404 as not-found, anything else as failure, and never parse the body shape |
| Whether `CreateSubscription` succeeds on the seeded plans without a payment method | UNVERIFIED: only live traffic settles it; defensive directive: map 422 to a 422/502 app error carrying the `ErrorListResponse1` messages, release the claim |
| `SubscriptionResponse.Subscription` may be null on a 2xx | map shows it nullable; code treats null as a provider failure and settles via the UNKNOWN OUTCOMES path |
| Whether `FindSubscription` matches on `Reference` for a subscription just created | UNVERIFIED: if it returns 404 while the create actually succeeded, the fallback is `ListCustomerSubscriptions` on the stored/found customer id, matching `Reference` |
| Choice of userId claim, 30 s / 10 s budgets, claim-release rules, 409 vs idempotent return, page ceiling | DECIDED: userId = `ClaimTypes.Name` (`SubscriptionEndpointHelpers.UserId`); 10 s per attempt (`Program.cs`) and 30 s total (`SubscriptionService.CallBudget`); claim released only when `SubscriptionException.Definitive`; an Active claim returns the stored subscription (201), a Pending one 409; page ceiling 50 x 100 (`MaxPages`/`PerPage`) |
| Payment collection | DECIDED after live run: Maxio refused the `eshop-pro` signup with 422 "No payment method was on file for the $299.00 balance" when no collection method was sent. `CreateSubscription` now sends `PaymentCollectionMethod = CollectionMethod.Remittance` (documented SDK field), which invoices instead of charging a card; verified live, subscription state `active` (`SubscriptionService.CreateSubscriptionAsync`) |
