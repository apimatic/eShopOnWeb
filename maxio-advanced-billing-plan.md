# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK: APIMatic .NET SDK, root namespace `MaxioAdvancedBilling`. SDK paths below are relative to the plugin's SDK root `sdk/dotnet/`. `Api/`, `Models/`, `Requests/`, `Errors/`, `Core/`, `Servers/` mean `src/MaxioAdvancedBilling/...`.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | `global.json`: `rollForward: latestMajor` (only .NET SDK 10.0.400 is installed; the SDK project needs it for `net10.0` / C# 14). Baseline build and test of the untouched solution. | none |
| 2 | `ProjectReference` to `<SDK root>/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Suggested layering: abstraction, DTOs and claim entity in `ApplicationCore`; Maxio adapter, claim store and EF config in `Infrastructure` (reference goes on `Infrastructure.csproj`). Restore and build right away (see trap T1). | none |
| 3 | `Maxio:` options, fail-fast validation, DI registration of the client. Load user-secrets on `src/PublicApi` from the env vars. | client construction |
| 4 | `GET /api/subscription-plans`: list the configured family's non-archived products. | `ListProductsForProductFamily` |
| 5 | Claim store: `SubscriptionClaim` entity in `CatalogContext` (PK = user key), EF migration for SQL Server (`CatalogContextSeed` calls `Migrate()`; global `dotnet-ef` 8.0.2 is present). | none |
| 6 | `POST /api/subscriptions` body `{ "planHandle": "..." }`: validate the handle against step 4's list, claim, ensure customer, check existing subscriptions, create, release. Includes reconciliation of unknown outcomes. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 7 | `GET /api/my-subscriptions`: look up the customer by reference; none means an empty list (never create on a read). | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 8 | Error translation (billing exceptions to safe HTTP responses), dummy `Maxio` config for the existing test hosts, tests with a stubbed `HttpMessageHandler`, live verification against the sandbox, verification guide. | all |

Repo conventions (pattern, exemplar):

| Convention | Exemplar |
| --- | --- |
| Minimal API endpoint class (`IEndpoint<...>`), per-request services as lambda parameters, explicit JWT scheme on `[Authorize]` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Request/response classes deriving `BaseRequest` / `BaseResponse`, one file each, `Endpoint.TypeName.cs` naming | `src/PublicApi/CatalogItemEndpoints/` |
| Exception to HTTP status translation (`DuplicateException` gives 409) | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Caller identity: JWT carries only `ClaimTypes.Name` (username) and roles, no user id | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| EF store and entity configuration | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Data/Config/BasketConfiguration.cs` |
| Test hosts that must receive dummy `Maxio` values | `tests/PublicApiIntegrationTests/appsettings.test.json`, `tests/FunctionalTests/PublicApi/ApiTestFixture.cs` |

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All signatures end in `(..., MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` (written `opts` below). All use `options.BasicAuth` and server group `Production`.

| Operation (controller) | Signature | Request record and members | Body model and fields | Response and fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(ListProductsForProductFamilyRequest request, opts)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (the id, or `"handle:" + handle`); `Page: int` (default 1); `PerPage: int` (default 20, max 200). `IncludeArchived`: leave unset. Not used: `DateField`, `Filter`, dates, `Include`. | none | Each item: `.Product` (`product`, required) of `MaxioAdvancedBilling.Models.Product`: `Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` | page-based, no SDK helper; loop `Page` while a page returns `PerPage` items | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs`. That the server accepts the URL-escaped `handle:` prefix: `UNVERIFIED` (if the live call returns 404 for a correct handle, resolve the numeric id with the last row and pass it as a string) |
| `client.Customers.ReadCustomerByReference` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, opts)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `.Customer` (`customer`, required) of `MaxioAdvancedBilling.Models.Customer`: `Id (id): int?`, `Reference (reference): string?` | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; "no such customer" is `ex.Error.StatusCode == HttpStatusCode.NotFound` | none | `map/operations/Customers.md`, `Models/Customer.cs`. That a miss is 404: `UNVERIFIED` (treat only 404 as absent; any other status is a failure) |
| `client.Customers.CreateCustomer` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, opts)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (always set it) | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required`. `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (set it; must be unique per the method remarks). All other fields left unset. | `.Customer.Id` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422] (`Errors (errors)`: union `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError` / `TryGetListOfString` / `TryGetUnknown`), `TryGetRawError(out RawError?)` | none | `map/operations/Customers.md`, `Models/CreateCustomer.cs`, `Errors/CreateCustomerError.cs`, `Api/Customers.cs` remarks. Do not parse the 422 text to detect "reference taken": on any 422, re-read by reference; found means use it, not found means a real refusal |
| `client.Customers.ListCustomerSubscriptions` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, opts)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | Each item: `.Subscription` (`subscription`, NULLABLE, skip nulls) of `MaxioAdvancedBilling.Models.Subscription`: fields in the table below | B: `ApiException<RawError>` | none (no page members on the record) | `map/operations/Customers.md`, `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `client.Subscriptions.CreateSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, opts)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set it) | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`. `CreateSubscription` (nothing required; send these): `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` = `CollectionMethod.Remittance` (see §6 A5). Left out deliberately: `ProductId`, price point fields, `CustomerReference`, `CustomerAttributes`, every payment profile / card / bank field, `NextBillingAt`, `Components`, coupons. | `.Subscription` (nullable; a null on success is an unknown outcome) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] (`Errors (errors): IReadOnlyList<string>, required`), `TryGetRawError(out RawError?)` | none | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Errors/CreateSubscriptionError.cs`, `Api/Subscriptions.cs` remarks. Whether the sandbox accepts signup with no payment profile and `remittance`: `UNVERIFIED` (if a 422 rejects the collection method, omit the field and re-verify) |
| `client.Subscriptions.FindSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, opts)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set it) | none | `.Subscription` (nullable) | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], `TryGetRawError(out RawError?)` | none | `map/operations/Subscriptions.md`, `Errors/FindSubscriptionError.cs`. Uniqueness of a subscription `reference` is stated nowhere in the SDK: `UNVERIFIED` (do not rely on the provider to reject a repeat) |
| Fallback only: `client.ProductFamilies.ListProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductFamilyResponse>> ListProductFamilies(ListProductFamiliesRequest request, opts)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest`: nothing required; pass an empty initializer | none | `.ProductFamily` (`product_family`, nullable): `Id (id): int?`, `Handle (handle): string?` | B: `ApiException<RawError>` | none | `map/operations/ProductFamilies.md`, `Models/ProductFamily.cs` |

`Subscription` fields read (all nullable; `Models/Subscription.cs`):

| C# (wire) | Type | Use |
| --- | --- | --- |
| `Id (id)` | `int?` | subscription id returned to caller |
| `State (state)` | `MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | live/dead test and response (`ToString()` gives the wire value) |
| `Product (product)` | `MaxioAdvancedBilling.Models.Product?` | `.Handle`, `.Name`, `.Interval`, `.IntervalUnit` |
| `ProductPriceInCents (product_price_in_cents)` | `long?` | price (fall back to `Product.PriceInCents`) |
| `Currency (currency)` | `string?` | price currency |
| `NextAssessmentAt (next_assessment_at)` | `DateTimeOffset?` | next billing date (fall back to `CurrentPeriodEndsAt`) |
| `CurrentPeriodEndsAt (current_period_ends_at)` | `DateTimeOffset?` | fallback |
| `CreatedAt (created_at)` | `DateTimeOffset?` | ordering in my-subscriptions |
| `CancelAtEndOfPeriod (cancel_at_end_of_period)` | `bool?` | optional in response |
| `Reference (reference)` | `string?` | matches the attempt reference during reconciliation |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller's `planHandle` must be a non-archived product returned for the configured family (never a handle merely found by `ReadProductByHandle`) | `CreateSubscription` ← `ListProductsForProductFamily` | subscribe service method, before the claim and before any write; the same adapter method that serves `GET /api/subscription-plans` |
| `CustomerId` sent on create must be the one resolved for the caller's own reference (never caller-supplied) | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | ensure-customer step of the subscribe service method |
| Subscriptions shown or matched belong only to that customer | `ListCustomerSubscriptions` ← `ReadCustomerByReference` | my-subscriptions and subscribe service methods; no endpoint accepts a customer or subscription id |
| The reference used to reconcile is the one this app generated and stored on the claim before the create | `FindSubscription` ← `CreateSubscription` | claim store writes it before `CreateSubscription` |

### Enum values needed

| Type | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup` (snake_case wire) | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day`, `Month` | `Models/Enums/IntervalUnit.cs` |

"Dead" states that allow a new signup: `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`. Every other value, including unknown and null, counts as an existing subscription (`YOUR CALL — not in the map`; this is the recommendation).

### Client construction, auth, server facts

| Fact | Value | Source |
| --- | --- | --- |
| DI | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>? configure)` (namespace `MaxioAdvancedBilling`): registers a singleton client over the named `HttpClient` `ServiceCollectionExtensions.HttpClientName`, returns `IHttpClientBuilder`; the delegate gets no service provider and runs at first resolve; sets `LoggerFactory` from the container when unset | `ServiceCollectionExtensions.cs` |
| Constructor (alternative) | `new MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` | `sdk-map.md` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `Servers/ServerEnvironment.cs` |
| Site | `options.Server.Production.Us.Site` / `.Eu.Site` = `Maxio:Subdomain` (SDK default is the literal `subdomain`) | `Servers/ProductionOptions.cs` |
| Base URL override | `options.Server.Production.Us.BaseUrl` / `.Eu.BaseUrl` = `Maxio:BaseUrl` when non-blank. The SDK only substitutes `{site}` and trims a trailing `/`. Set the one matching the selected environment (or both). `Ebb` group is not used | `Servers/ProductionOptions.cs`, `Core/Models/UrlTemplate.cs` |
| Timeout / retry | `options.Timeout` (default 100 s); `options.Retry`: `MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries` default 3); per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = ..., Timeout = ... }` | `sdk-map.md` |
| Exceptions (`MaxioAdvancedBilling.Core.Exceptions`) | `SdkException` (base; `Method`, `RequestUri`) → `ApiException` (`StatusCode`, `Headers`) → `ApiException<TError>` (`.Error`), `ResponseDeserializationException`; `SdkConnectionException` → `SdkTimeoutException`; `AuthSchemeException` | `Core/Exceptions/` |

## 3. Trap notes

| ID | Step | Hazard | Pointer |
| --- | --- | --- | --- |
| T1 | 2 | The SDK brings `Microsoft.Extensions.*` 10.x and `System.Text.Json` 10.x into a `net8.0` solution that centrally pins 8.0.x (`Directory.Packages.props`); depending on where the reference sits, restore can fail on a package downgrade (NU1605) in `PublicApi` or `Web`. A failed restore here is a version-pin problem, not an SDK bug. The reference path is also local to this machine (the Dockerfile and CI will not see it). | MUST load `maxio-advanced-billing:dotnet-getting-started` |
| T2 | 3 | Who owns the `HttpClient`, when the options delegate runs, and what a singleton client captures. | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| T3 | 3 | A missing or half-configured credential surfaces late, and an unset option can silently be filled from the SDK's own environment variables. | MUST load `maxio-advanced-billing:dotnet-authentication` |
| T4 | 3, 6 | What `Timeout` actually bounds, which verbs and statuses get resent (writes included), and how a base-URL override interacts with server selection. | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| T5 | 4, 6 | Request-record construction, cancellation token choice on writes, and response envelopes that wrap the payload one level down. | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| T6 | 4, 6 | Open enums are not C# enums; unions on error bodies; nullability on response fields. SDK model names (`CreateSubscriptionRequest`, `Subscription`, `Customer`, `Product`) collide with the natural names for this app's own DTOs, including the repo's `{Name}Request` convention. | MUST load `maxio-advanced-billing:dotnet-models` |
| T7 | 6, 8 | Which exception types escape a naive catch ladder; a failed write does not mean nothing happened. The existing `ExceptionMiddleware` returns `exception.Message` to callers. A provider 401/403 must not look like the caller's JWT failing. | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| T8 | 8 | Where to stub the SDK so retry, timeout and dropped-connection paths are actually exercised. | MUST load `maxio-advanced-billing:dotnet-testing` |
| T9 | 3 | App hazard: `AddIdentity` makes cookie auth the effective default, so a bare `[Authorize]` does not authenticate the bearer token. Follow the exemplar endpoint. | none (repo fact) |
| T10 | 3 | `dotnet user-secrets set` echoes the value it saved; redirect its output so the key does not land in a terminal log. | none (tooling) |
| T11 | 5 | The in-memory EF provider does not enforce unique indexes, and a failed insert stays tracked in the `DbContext` that attempted it. | none (EF) |

## 4. REQUIRED READING (load all before implementing)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-getting-started` | step 2 (reference, namespaces) |
| `maxio-advanced-billing:dotnet-client-initialization` | step 3 |
| `maxio-advanced-billing:dotnet-authentication` | step 3 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 3, 4, 6 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4, 6, 7 |
| `maxio-advanced-billing:dotnet-models` | steps 4, 6, 7 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 6, 7, 8 |
| `maxio-advanced-billing:dotnet-testing` | step 8 |

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio:` (`IConfiguration`) to one options class; validate on host start (not at registration, so EF design-time still works): `ApiKey` non-blank; `ProductFamilyHandle` non-blank; `Subdomain` non-blank unless `BaseUrl` is set; `BaseUrl`, when set, an absolute http(s) URI; optional `Environment` blank, `us` or `eu`. Password is the constant `x`. Existing test hosts get obviously fake values. |
| 2 | Secret sourcing and rotation | Dev: user-secrets on `src/PublicApi` (loaded only in `Development`), filled from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`, `MAXIO_ENVIRONMENT`. Deployment: `Maxio__ApiKey` etc. from the host's secret store. Options are built once at first client resolve; rotation takes effect on restart (accepted). No value in any repo file. |
| 3 | Total timeout budget | `options.Timeout` 10 s per attempt. All pre-write reads of one request share a 25 s linked `CancellationTokenSource` (`GET` endpoints: at most 25 s). Each write: `Timeout` 15 s, no retry, not cancelled by client disconnect. Reconciliation re-read: its own 10 s token. Worst case `POST` about 65 s (25 + 15 customer + 15 subscription + 10). |
| 4 | Retries | Reads: `MaxRetries` 2. `CreateCustomer` and `CreateSubscription`: `RequestOptions.MaxRetries = 0` on the call. |
| 5 | Idempotency and ambiguous writes | Neither write's request record has an idempotency key member; the SDK's `Idempotency-Key` header is not one. `CreateCustomer`: unique `reference`, reconcile with `ReadCustomerByReference`. `CreateSubscription`: DB claim plus an app-generated per-attempt `reference` (`sub-{guid:N}`), reconcile with `FindSubscription`, then `ListCustomerSubscriptions`. Ambiguous means: connection/timeout failure, cancellation, 5xx or 408, deserialization failure on 2xx, or a null `Subscription`. 422 and other 4xx are definitive refusals: release the claim. |
| 6 | Observability | Information: subscribe started/succeeded with app user id, plan handle, customer id, subscription id, request correlation id (`CorrelationId()`), and attempt reference. Warning: provider refusals (status, 422 `errors` list), reconciliation runs, claim conflicts. Error: unknown outcomes, 401/403 from Maxio, deserialization failures. The error models declare no correlation id; log the app's own. |
| 7 | Sensitive data | No card or bank data. Email and names go in the `CreateCustomer` body; the customer reference (username, an email) goes in the lookup query string. Keep `LogRequestBody` off, keep the container `LoggerFactory` (DI extension assigns it), never log `ex.RequestUri` with its query or the customer reference; log the app user id. |
| 8 | Environment selection | Only the `Production` server group. `Us` unless `Maxio:Environment` says `eu`. `Maxio:BaseUrl` when set is used verbatim; otherwise the URL derives from `Maxio:Subdomain`. The SDK declares no sandbox environment: test traffic stays off live data because dev and test use the sandbox site's subdomain and key; automated tests stub the handler and never call out. |
| 9 | Duplicate prevention | See DUPLICATE CLAIMS. |
| 10 | Partial results | Plans response carries `truncated: bool` (see PAGED READS). |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. An unsettled create returns `202 Accepted` with status `pending_confirmation`, and the claim stays as `Unknown` for the next `POST` to settle. |
| 12 | Missing local records | No read starts from a locally stored record: the reference derived from the token is the mapping. `my-subscriptions` asks Maxio by reference; 404 gives an empty list. A missing claim row is the normal state. |

Claim design (`YOUR CALL — not in the map`; recommended): `SubscriptionClaim { UserKey (PK) = customer reference, ProductHandle, AttemptReference, State (InFlight | Unknown), ClaimedAtUtc, Version (concurrency token) }`. Insert before any provider write; delete on success or definitive refusal (the result lives at Maxio under the reference; an already-subscribed retry is answered by the provider read with `200`). On a rejected insert: `InFlight` younger than 2 minutes gives `409`; `Unknown` or older runs reconciliation by `AttemptReference` / customer reference, and takes the row over by updating it with a new `Version` (the loser gets `DbUpdateConcurrencyException` and `409`). An `Unknown` row with nothing found at Maxio is only taken over after 2 minutes. Keying on the user (not user plus plan) also serialises customer creation.

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `SubscriptionClaim` table in `CatalogContext` | primary key on `UserKey` | `catch` around the claim insert in the claim store (`DbUpdateException` on SQL Server, `ArgumentException` from the in-memory provider; confirm by test), surfaced as 409 or reconciliation | TBD |
| `CreateSubscription` | `SubscriptionClaim` table in `CatalogContext` | primary key on `UserKey` | same claim-store `catch`, hit before any provider call | TBD |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`, at most 10 pages | `truncated: true` on the plan-catalog result and the `GET /api/subscription-plans` response; a `planHandle` not found in a truncated list is refused with a distinct message | TBD |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference `eshop:{username lowercased}` | TBD | TBD |
| `CreateSubscription` | `FindSubscription`, then `ListCustomerSubscriptions` (match plan handle, live state) | the claim's `AttemptReference` | TBD | TBD |

### Endpoint outcomes (`YOUR CALL — not in the map`; recommended)

| Outcome | HTTP |
| --- | --- |
| Created | 201 with subscription id, plan handle and name, price (cents), currency, interval, state, next billing date |
| Already subscribed to that plan | 200, same shape, `alreadySubscribed: true` |
| Blank `planHandle` / not in catalog | 400 / 404 |
| Claim held by an in-flight request | 409 |
| Maxio 422 refusal | 422 with the provider's `errors` strings |
| Unsettled outcome | 202 `pending_confirmation` |
| Maxio unreachable or timeout on a read | 503 |
| Maxio 401/403, other 4xx/5xx, deserialization failure, family 404 | 502 with a generic message |

## 6. Assumptions & Blockers

No blockers.

| # | Assumption / decision |
| --- | --- |
| A1 | `planHandle` is required in the `POST` body. The task calls Pro the default target, but no mandated config key carries a default plan and handles must not be hard-coded. |
| A2 | One live subscription per user per plan; a user may hold two different plans (plan change/upgrade is out of scope). |
| A3 | Customer reference is `eshop:{username lowercased}`, not the Identity user id: in-memory Identity regenerates ids on every restart, which would create a new Maxio customer each run. Consequence: renaming a user orphans the Maxio customer. |
| A4 | `ApplicationUser` has no name fields: `FirstName` = local part of the email, `LastName` = `Shopper`, `Email` = user email (fall back to username). |
| A5 | No payment method is captured, so signup sends `payment_collection_method = remittance` (invoice billing). `UNVERIFIED` against the sandbox; verify live in step 8. |
| A6 | An additive optional key `Maxio:Environment` (from `MAXIO_ENVIRONMENT`, `us`/`eu`, default `Us`) selects the SDK environment. The four mandated keys keep their exact names. |
| A7 | The sandbox site keeps data across app restarts and possibly across earlier runs, so a demo user may already have a subscription; `alreadySubscribed: true` is then correct behaviour, and the verification guide must say so. |
| A8 | Local machine: ASP.NET Core 8.0.31 runtime is present (contrary to the task note), so only the SDK roll-forward in `global.json` should be needed; run with `UseOnlyInMemoryDatabase=true` on the assigned ports. |
| A9 | The SDK `ProjectReference` points into the plugin install directory, so Docker/CI builds need the plugin at that path. State this in the hand-over. |
