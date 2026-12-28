# Maxio Advanced Billing plan: eShopOnWeb recurring subscriptions (.NET)

SDK source (plugin-relative): `sdk/dotnet/` (map: `sdk/dotnet/sdk-map.md`, pages `sdk/dotnet/map/operations/*.md`). All "source" cells are relative to it. Business rules: `business-rules/` in the plugin root.

## 1. Scope & sequence

Maxio is the system of record; no new table or store. Identity comes from the JWT; the Maxio customer `reference` is that identity. Every write runs through one `Converge`-style helper (see REPEATS).

| # | Step | Operations |
| --- | --- | --- |
| 0 | Startup: bind `Maxio:` section (ApiKey, Subdomain, ProductFamilyHandle, BaseUrl optional); refuse to start if ApiKey or ProductFamilyHandle is blank, or if both Subdomain and BaseUrl are blank. Register one singleton client, one `Converge`, one service class that fronts the SDK. | none |
| 1 | `GET /api/subscription-plans`: list the family's products. | `Products` family list: `client.ProductFamilies.ListProductsForProductFamily` |
| 2 | `POST /api/subscriptions {planHandle}`: validate handle against step 1 list, converge the customer, converge the subscription. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription` |
| 3 | `GET /api/my-subscriptions`: customer by reference (none means empty list), then its subscriptions, then shape plan/price/state/next billing date. | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 4 | `POST /api/subscriptions/{subscriptionId}/switch {planHandle}`: ownership check, validate handle against step 1 list, migrate by product handle. | `ReadCustomerByReference`, `ListCustomerSubscriptions`, `ListProductsForProductFamily`, `ReadSubscription`, `MigrateSubscriptionProduct` |
| 5 | `POST /api/subscriptions/{subscriptionId}/cancel`: ownership check, immediate cancel, settle against state. | `ReadCustomerByReference`, `ListCustomerSubscriptions`, `ReadSubscription`, `CancelSubscription` |

Repo conventions surveyed (read-only), pattern -> exemplar file to imitate:

| Convention | Exemplar |
| --- | --- |
| Minimal-API endpoint class: `IEndpoint<IResult, TRequest, deps...>`, `AddRoute` with `app.MapPost("api/...")`, `.Produces<T>().WithTags("...Endpoints")`, `HandleAsync`, folder per feature, namespace `Microsoft.eShopWeb.PublicApi.<Folder>` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| JWT-protected route: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda (that file adds `Roles =`; subscriptions need no role) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Simple GET list endpoint, DTO + response wrapper | `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs` |
| Request/response types: one file per type named `<Endpoint>.<Type>.cs`, requests derive `BaseRequest`, responses derive `BaseResponse` (correlation id) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemResponse.cs`, `src/PublicApi/BaseResponse.cs` |
| Error mapping: `ExceptionMiddleware` maps only `DuplicateException` to 409, everything else to 500 | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| DI and config: services registered in `Program.cs`; `builder.Configuration` plus `Configure<T>`; `GetRequiredSection` style for required config | `src/PublicApi/Program.cs` |
| JWT contents: only `ClaimTypes.Name` (the user name) plus role claims; no email, no name-identifier claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| User store: `ApplicationUser : IdentityUser` (Email available through `UserManager<ApplicationUser>`); seed users use email as user name | `src/Infrastructure/Identity/ApplicationUser.cs`, `src/Infrastructure/Identity/AppIdentityDbContextSeed.cs` |
| Integration test seam and token helper | `tests/PublicApiIntegrationTests/ApiTokenHelper.cs`, `tests/PublicApiIntegrationTests/CatalogItemEndpoints/CreateCatalogItemEndpointTest.cs` |

New code goes in `src/PublicApi/SubscriptionEndpoints/` (endpoints) plus a Maxio service and settings class beside it; reference the SDK csproj from `src/PublicApi/PublicApi.csproj` (machine-local `ProjectReference` to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; never copy the source).

## 2. CONTRACT SHEET

> Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
>
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common to all rows: auth `options.BasicAuth`; trailing params `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; throwing form `Op(...)` and no-throw `OpAsResult(...)`; no SDK paging helper (default); server group `Production`. Controller property names: `client.ProductFamilies`, `client.Customers`, `client.Subscriptions`, `client.SubscriptionProducts`, `client.SubscriptionStatus`.

| Controller | Signature | Request record + members | Body model + fields | Response envelope + fields read | Error case, accessors, payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (id or handle prefixed `handle:`); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?`; others optional (date filters, `Filter`, `Include`) | none | `ProductResponse.Product` (required) of `MaxioAdvancedBilling.Models.Product`: `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `Id (id): int?`, `RequestCreditCard (request_credit_card): bool?`, `RequireCreditCard (require_credit_card): bool?` | Case A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404]; `TryGetRawError` | page-based by `Page`/`PerPage`, no Pagination bullet: loop yourself, stop on a page shorter than `PerPage`, cap pages | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs`, `Models/ProductResponse.cs` |
| `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` (query `reference`) | none | `CustomerResponse.Customer` (required) of `MaxioAdvancedBilling.Models.Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; absent customer arrives as `RawError.StatusCode` 404 (the page lists no typed 404 accessor; exact status for a miss: UNVERIFIED, treat any 404 as miss) | none | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `client.Customers` | `Task<CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (nothing marked required on the record, but the body is the whole call, so always set it) | `CreateCustomerRequest.Customer (customer): CreateCustomer, required`; `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (set it: this is the key). Left out: address, phone, organization, tax and entity-identifier fields, `parent_id`, `salesforce_id`, `branding_theme_id`, `locale` | `CustomerResponse.Customer.Id (id): int?` | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422]; `TryGetRawError` | none | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`, `Models/CreateCustomer.cs` |
| `client.Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int, required` | none | each item `SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?` with `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CanceledAt (canceled_at): DateTimeOffset?`, `Product (product): Product?`, `Customer (customer): Customer?`, `Reference (reference): string?`, `ProductPricePointId (product_price_point_id): int?` | Case B: `ApiException<RawError>` | none declared (whether the provider caps the list: UNVERIFIED) | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `Models/SubscriptionResponse.cs`, `Models/Subscription.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Include: IReadOnlyList<SubscriptionInclude>?` (leave out) | none | same `Subscription` fields as above | Case B: `ApiException<RawError>` (404 for an unknown id: UNVERIFIED) | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ReadSubscriptionRequest.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set) | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required`; `CreateSubscription` (all optional): `ProductHandle (product_handle): string?` (required unless `product_id` is given: send this), `CustomerId (customer_id): int?` (or `CustomerReference (customer_reference): string?`; one of customer id, reference or attributes is required by rule `createSubscription.21`: send `CustomerReference`), `Reference (reference): string?` (the subscription key). Left out: price point, coupons, payment profile or card attributes, components, `next_billing_at`, `initial_billing_at`, `defer_signup` (defaults false), `payment_collection_method` | `SubscriptionResponse.Subscription` fields as above | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422]; `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`, `Models/CreateSubscription.cs` |
| `client.SubscriptionProducts` | `Task<SubscriptionResponse> MigrateSubscriptionProduct(MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest request, ...)` | `SubscriptionId: int, required`; `Body: MaxioAdvancedBilling.Models.SubscriptionProductMigrationRequest?` | `SubscriptionProductMigrationRequest.Migration (migration): SubscriptionProductMigration, required`; `SubscriptionProductMigration`: `ProductHandle (product_handle): string?` (send; rule `migrateSubscriptionProduct.4` needs product id or handle), `ProductId (product_id): int?`, `PreservePeriod (preserve_period): bool? = false`, `IncludeTrial`, `IncludeInitialCharge`, `IncludeCoupons`, price point handle or id (left out: default price point of the new product is used, rule `updateSubscription.10`) | `SubscriptionResponse.Subscription` as above | Case A: `ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>`; `TryGetErrorListResponseModel` [422]; `TryGetRawError` | none | `map/operations/SubscriptionProducts.md`; `Requests/SubscriptionProducts/MigrateSubscriptionProductRequest.cs`; `Models/SubscriptionProductMigrationRequest.cs`, `Models/SubscriptionProductMigration.cs` |
| `client.SubscriptionStatus` | `Task<SubscriptionResponse> CancelSubscription(MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Body: MaxioAdvancedBilling.Models.CancellationRequest?` (leave null: cancels at once, rule `cancelSubscription.3`; the schedule options need a site feature, rule `cancelSubscription.4`) | none | `SubscriptionResponse.Subscription.State` | Case A: `ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError>`; `TryGetNoContent(out RawError?)` [404]; `TryGetCancelSubscriptionErrorResponse(out MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse?)` [422]; `TryGetRawError` | none | `map/operations/SubscriptionStatus.md`; `Requests/SubscriptionStatus/CancelSubscriptionRequest.cs` |

Route verbs and `<remarks>` for these live in `src/MaxioAdvancedBilling/Api/{ProductFamilies,Customers,Subscriptions,SubscriptionProducts,SubscriptionStatus}.cs` (the business-rules routes: `POST /customers.json`, `GET /customers/lookup.json`, `GET /customers/{customer_id}/subscriptions.json`, `POST /subscriptions.json`, `POST /subscriptions/{id}/migrations.json`, `DELETE /subscriptions/{id}.json`).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A plan handle accepted by `POST /api/subscriptions` must be the `Product.Handle` of a non-archived product the family lists | `CreateSubscription` (`ProductHandle`) <- `ListProductsForProductFamily` | Maxio service, before `CreateSubscription`; rejected with 400 when absent; if the family walk was cut short by the page cap the call fails 503 rather than judging the handle illegal |
| A new plan handle accepted by switch must be the handle of a non-archived product the family lists | `MigrateSubscriptionProduct` (`ProductHandle`) <- `ListProductsForProductFamily` | Maxio service, before `MigrateSubscriptionProduct`; same truncation rule |
| A `subscriptionId` accepted by switch or cancel must be one of the caller's own subscriptions | `MigrateSubscriptionProduct` / `CancelSubscription` (`SubscriptionId`) <- `ListCustomerSubscriptions` for the customer `ReadCustomerByReference` returns for the caller's `ClaimTypes.Name` | Maxio service, before either write; not owned or no customer means 404 (never 403, so ids do not leak) |
| The customer a subscription is created for must be the caller's: `CustomerReference` equals the caller's identity | `CreateSubscription` (`CustomerReference`) <- `ReadCustomerByReference` / `CreateCustomer` (`Reference`) | Maxio service: reference always built from the token, never from request input |

Enum table needed: `MaxioAdvancedBilling.Models.Enums.SubscriptionState` (open string enum, namespace per its file `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`): `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`; static members, compare with `==`, unknown values go through `Match`'s `otherwise`. "Live" for the idempotency find and for "active" in answers: decision in §7.

### Client construction, auth, server facts

| Fact | Value | Source |
| --- | --- | --- |
| Client / options | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI: `services.AddMaxioAdvancedBillingClient(options => ...)` | `sdk-map.md` Getting a client |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. Username is the API key, password is `x` | `sdk-map.md` Servers & auth |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu`. Sandbox is not a separate environment member: the target site is chosen by subdomain (`Us` template `https://{site}.chargify.com`, `{site}` defaults to the placeholder `subdomain`) | `sdk-map.md` Servers & auth |
| Server groups | `Production` (what every operation in scope uses) and `Ebb` (events API, not touched) | `sdk-map.md` Servers & auth |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>` | `sdk-map.md`; `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| Custom base URL | POSSIBLE, not a Blocker. `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>` replaces the template; a literal URL with no `{site}` placeholder is used as is (only `{site}` is substituted, then a trailing `/` is trimmed). So when `Maxio:BaseUrl` is set, set `Production.Us.BaseUrl` to it and ignore Subdomain; when not set, leave the template and set `Production.Us.Site`. Set both on `Us` because the client reads only the selected environment's options and captures `Environment` at construction; configure before constructing | `ProductionOptions.cs`; `src/MaxioAdvancedBilling/Core/Models/UrlTemplate.cs`; `dotnet-configuration-resilience` Server section |
| Caveat on "verbatim" | the SDK trims one trailing `/` and replaces `{site}` if the override contains that text; a URL containing a literal `{site}` would be rewritten. Acceptable | `UrlTemplate.cs` |

## 3. Trap notes

| Step | Hazard (cost) | Load |
| --- | --- | --- |
| 0 | Options object is built once when the singleton client resolves; what an unset credential does at first call (`AuthSchemeException` in production instead of at boot) and which property carries which part | MUST load maxio:dotnet-authentication |
| 0 | Client lifetime, `HttpClient` ownership, `HttpClient.Timeout` racing `options.Timeout`, how the DI extension fills logging | MUST load maxio:dotnet-client-initialization |
| 0, all | `Timeout` bounds one attempt only; which verbs and statuses retry (POST resent on some statuses, DELETE and PUT resent by default); what actually bounds a whole call; base-URL override semantics | MUST load maxio:dotnet-configuration-resilience |
| 1 | Product list is a plain list with `page`/`per_page` and no paging helper; a loop with no bound, or a bound that truncates silently, gives wrong plan sets | MUST load maxio:dotnet-configuration-resilience |
| 2, 4, 5 | Throwing form versus `AsResult`; three of the five error shapes are Case B and one carries a typed 404 accessor; the not-found case is not signalled the same way on each | MUST load maxio:dotnet-calling-endpoints |
| 2 | Request bodies are wrapper models (`customer`, `subscription`, `migration`) with `required` members; `State` and other enums are open string classes, not C# enums | MUST load maxio:dotnet-models |
| 2, 4, 5 | A body that fails to deserialize is not an `ApiException<TError>`; Case A versus B accessor use; a catch ladder that is too narrow lets exceptions escape as 500 | MUST load maxio:dotnet-error-handling |
| 2, 4, 5 | Repeats, races and dropped connections on writes; the `Converge` helper's find/write/find order and what outlives a request | MUST load maxio:dotnet-configuration-resilience |
| all | Logging and redaction of customer name and email in request bodies and references in URLs and paths | MUST load maxio:dotnet-configuration-resilience |
| tests | Stubbing the client's `HttpClient`, asserting the outgoing request, constructing SDK exceptions | MUST load maxio:dotnet-testing |

## 4. REQUIRED READING

Load before implementation starts:

- maxio:dotnet-authentication · step 0 (credential binding, fail-fast)
- maxio:dotnet-client-initialization · step 0 (DI registration, HttpClient)
- maxio:dotnet-calling-endpoints · steps 1-5 (request records, result forms)
- maxio:dotnet-models · steps 2, 4 (wrapper bodies, open enums)
- maxio:dotnet-error-handling · steps 1-5 (exception ladder; always)
- maxio:dotnet-configuration-resilience · steps 0-5 (server options, retries, timeouts, Converge, paging, logging)
- maxio:dotnet-testing · tests for every endpoint

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials bound from `IConfiguration` section `Maxio:` (keys `ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), assigned in code to `options.BasicAuth` (a value set in code wins over any SDK environment source). The host refuses to start (options validation run at startup, throwing) when `ApiKey` or `ProductFamilyHandle` is null, empty or whitespace, or when both `Subdomain` and `BaseUrl` are blank. Every part checked separately: username is the key and the password is the constant `x`, so only the key needs checking. Source: `sdk-map.md` Servers & auth; validation mechanism decided in §7 |
| 2 | Secret sourcing & rotation | ApiKey from configuration (user secrets or environment through the standard `Maxio__ApiKey` binding the host already adds, never committed, no value in `appsettings.json`). Options are built once when the singleton client first resolves, so rotation needs a process restart. No rotation without restart required |
| 3 | Total timeout budget | `options.Timeout` 10 s per attempt, `Retry.MaxRetries` 2, `HttpClient.Timeout` infinite (if the client is built by hand; the DI extension does that already). Per-attempt worst case on a POST resent only on 408/425/429/503 is 3 x 10 s plus 1 s + 2 s backoff, about 33 s per call; on GET/PUT/DELETE any retryable failure counts too. The subscribe handler makes up to 5 calls, so ONE `CancellationTokenSource` per request carries the budget (60 s), enforced in the Maxio service class (`Bounded` helper) and passed to every SDK call in that handler; writes run on the budget alone (not `HttpContext.RequestAborted`), reads link `RequestAborted`. Source: `dotnet-configuration-resilience`; numbers decided in §7 |
| 4 | Write-retry ownership | POST (`CreateCustomer`, `CreateSubscription`, `MigrateSubscriptionProduct`): SDK resends only on 408/425/429/503 (status says not processed); a 500, a dropped connection or a timeout is NOT resent, and is settled by `Converge` re-find. DELETE (`CancelSubscription`) is in the SDK's default idempotent list and may be resent; a resend after success returns 422 "already canceled" which `Converge` settles by re-reading state. Per-call `MaxRetries = 0` on the three POSTs so at most one send per attempt, with `Converge` owning recovery. Source: `dotnet-configuration-resilience` Retries |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: real key = `Customer.Reference` (record member `Reference (reference)`); provider refuses a duplicate reference (rule `createCustomer.1`, loud). `CreateSubscription`: real key = `CustomerReference` + `Reference (reference)` + `ProductHandle` (intent = user + plan); the provider is NOT shown to enforce uniqueness of a subscription `reference` (UNVERIFIED), so the find is by the customer's subscriptions matching handle and live state, not by trusting the provider to refuse. `MigrateSubscriptionProduct` and `CancelSubscription`: no key member exists on the request record; reconciliation by `ReadSubscription` (product handle equals target; state canceled). The injected `Idempotency-Key` header is not used as a key. `uniqueness_token` (rules `every-request.33-37`) is a top-level body field, not a member of the request records; not used (it is only reachable through `AdditionalProperties` and its 409 does not tell the outcome) |
| 6 | Observability | Information: request and response lines come from the SDK logger via the DI `ILoggerFactory`. Own logs: subscribe/switch/cancel outcome at Information with user reference, subscription id, plan handle and "converged on existing" flag; provider refusals at Warning with HTTP status, the `ErrorListResponseModel`/`CustomerErrorResponseModel` messages and the response correlation header if the error carries one (which header, UNVERIFIED: read it via an `OnResponse` hook); unexpected exceptions at Error. The endpoint response carries the existing `BaseResponse` correlation id so callers can quote it |
| 7 | Sensitive data | Yes: request body of `CreateCustomer` carries the user's email and a name. `Logging.LogRequestBody = false`, `LogRequestHeaders = false`, `LoggerFactory` assigned explicitly (so `MAXIO_ADVANCED_BILLING_LOG=trace` cannot force body logging), no raw form deny-list needed (JSON bodies only). The customer reference is in a query string (`reference`, not on the safe key list so it is masked) and in your own log lines: the user name is an email, so log it at Information only where the policy of the host allows, else log the Maxio customer id. No card or bank data is ever sent |
| 8 | Environment selection | Groups touched: `Production` only (not `Ebb`). Sandbox is selected by subdomain (or `Maxio:BaseUrl` override), `ServerEnvironment.Us`; the SDK declares no sandbox environment member, so test traffic is kept away from live by configuring the sandbox subdomain/base URL per deployment and never defaulting the placeholder `subdomain`. Development and test deployments set the sandbox values; a production deployment sets its own site. `Eu` not used (not requested) |
| 9 | Repeats & races | See REPEATS: all four writes converge on the provider's record |
| 10 | Partial results | See PAGED READS |
| 11 | Unknown outcomes | See REPEATS: transport failure or timeout on a write is settled by re-find, never reported as failure when the record exists |

Application decisions the sheet records but the map does not settle (all to be settled at implementation and overwritten here):

| Decision | Status |
| --- | --- |
| Caller identity for the Maxio customer `reference` = `ClaimTypes.Name` of the JWT (the only identity claim the token carries) | decided in §7 |
| Customer `email` from `UserManager<ApplicationUser>.FindByNameAsync(userName).Email`; first and last name are not stored anywhere (IdentityUser has none), so derive them from the email local part, last name a fixed non-empty fallback allowed to be the user name | decided in §7 |
| Subscription `Reference` value sent on create: a deterministic string from user reference plus plan handle | decided in §7 |
| "Live/active" for the find-before-create and for the answer: `Active`, `Trialing`, `PastDue`, `SoftFailure`, `Pending`, `Assessing`, `AwaitingSignup` count as held; `Canceled`, `Expired`, `Unpaid`, `TrialEnded`, `FailedToCreate`, `OnHold`, `Suspended`, `Paused` do not. A held subscription to the same plan converges to success; a held subscription to a different plan is a separate, legal subscription (the user may hold several) unless the task says otherwise | decided in §7 |
| Switch uses `PreservePeriod` left at its default `false` (period resets, full new price charged, rule `migrateSubscriptionProduct.10`), default price point of the target | decided in §7 |
| Error mapping to HTTP: 400 unknown/illegal handle, 404 unknown or not-owned subscription, 409 never for repeats, 422 from provider passed as 422 with the provider messages, 503 for family walk truncated or provider unavailable. `ExceptionMiddleware` only maps `DuplicateException`, so return `Results.*` from the handlers or extend the middleware | decided in §7 |
| Response DTO for plan/price/state/next billing date: plan handle and name from `Product`, price from `Product.PriceInCents`, interval from `Interval`/`IntervalUnit`, state from `State`, next billing date from `NextAssessmentAt` | decided in §7 |
| Request when POST body omits `planHandle`: reject with 400 (no handle may be hard-coded, so "default plan" cannot be chosen in code) | DECIDED (see below) |

### REPEATS

| Write | The key | How the provider shows it is done | Where in the code |
| --- | --- | --- | --- |
| `CreateCustomer` | customer `reference` = caller's `ClaimTypes.Name` | find: `ReadCustomerByReference(Reference = key)`; a record whose `Customer.Reference` equals the key is the success; a 404 (Case B `RawError`) means none; a 422 from create (reference taken, rule `createCustomer.1`) or a connection failure is followed by the same find, and the error stands only if that find is empty | `MaxioSubscriptionService.SubscribeAsync` (`Converge.Once` key `customer:<user>`) |
| `CreateSubscription` | user reference + plan handle (subscription `Reference`) | find: `ListCustomerSubscriptions(CustomerId)` then match in code on `Subscription.Product.Handle` equal to the plan handle (and `Reference` equal to the key where present) and a held state; a match is the success for every caller; after a 422, connection failure or timeout, find again; the customer is first converged by its own `Once` | `MaxioSubscriptionService.SubscribeAsync` (`Converge.Once` key `subscription:<user>:<plan>`) |
| `MigrateSubscriptionProduct` | subscription id + target plan handle | find: `ReadSubscription(SubscriptionId)`; `Subscription.Product.Handle` equals the target handle is the success (this also covers "already on that plan" and a dropped call that landed); after 422 or connection failure, find again | `MaxioSubscriptionService.SwitchAsync` (`Converge.Once` key `switch:<id>`) |
| `CancelSubscription` | subscription id | find: `ReadSubscription(SubscriptionId)`; `State == Canceled` is the success (covers a double click, rule `cancelSubscription.8` 422 "already canceled", and a dropped call); after 404/422/connection failure, find again; note an already-canceled state read BEFORE the write also answers success | `MaxioSubscriptionService.CancelAsync` (`Converge.Once` key `cancel:<id>`) |

Cross-instance caveat: the in-process turns cover one process; two instances racing `CreateSubscription` can both pass the find and both write, because the provider is not shown to keep the subscription `reference` unique (UNVERIFIED); say so in the final report.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plans list, and the legal-handle set) | `MaxPages` (e.g. 50 at `PerPage` 200), then stop | `GET /api/subscription-plans` response carries a boolean `IsTruncated`; the validation paths treat truncation as failure 503 instead of "handle illegal" | `MaxioSubscriptionService.ReadProductsAsync` sets `SubscriptionPlansResult.IsTruncated`; `RequireLegalPlanAsync` |
| `ListCustomerSubscriptions` | none declared by the map (a provider-side cap is UNVERIFIED and cannot be detected from the response) | not a paged read in the SDK; no truncation signal exists, so none is claimed; stated in the final report | N/A |

## 6. Assumptions & Blockers

Blockers: none. The custom base URL and subdomain ARE applicable through the client options (`options.Server.Production.Us.BaseUrl` / `.Site`, see the construction table); no SDK gap.

Assumptions:

1. The JWT carries only the user name (and roles); that user name is the identity and the Maxio customer `reference`. The email for the Maxio customer is read from the identity store, because the token has none.
2. First and last name for `CreateCustomer` are required by the provider but not stored in the app; derived (see decisions table). Please confirm or provide a source.
3. The seeded plans need no payment method and no trial, as the task says. The business rules say a paid product with no payment method is refused (`createSubscription.19`, `migrateSubscriptionProduct.13`: no card on file for a balance). This is UNVERIFIED against the sandbox: if the sandbox refuses `eshop-pro` at $299 with no card, the provider's 422 is passed to the caller and the task's premise must be revisited.
4. "eshop-pro (default)" is read as the family's default product; with nothing hard-coded, the caller must supply `planHandle`; omitted handle is a 400.
5. Metered component `api-call` is not attached or allocated at subscribe (components left out of the request).
6. A shopper may hold subscriptions to different plans concurrently; one live subscription per plan per user.
7. Switch resets the billing period (default `preserve_period` false).
8. Site API-concurrency limit of 4 per subdomain (rule `every-request.23`): the Maxio service does not fan out in parallel.
9. The SDK is referenced by a machine-local `ProjectReference` to the plugin install; a teammate or CI without the plugin cannot build it.
10. Rules applied: `every-request.1, .23, .33-.37`, `createCustomer.1`, `createSubscription.19, .21`, `migrateSubscriptionProduct.4-.6, .10, .13`, `cancelSubscription.3, .4, .8`.

## 7. Decisions made in code (settled `YOUR CALL` entries)

| Decision | Outcome | Member |
| --- | --- | --- |
| Validation mechanism | Fail-fast at registration: host throws naming missing `Maxio:` keys (ApiKey, ProductFamilyHandle, Subdomain or BaseUrl, valid PaymentCollectionMethod) | `MaxioServiceCollectionExtensions.AddMaxioSubscriptions`, `MaxioSettings.Validate` |
| Timeout numbers | 10 s per attempt, 2 retries (reads), `MaxRetries = 0` on POSTs, 60 s per-request budget (`Maxio:CallBudget`); writes ignore `RequestAborted` | `MaxioSubscriptionService.Run`, `NoRetry` |
| Identity | `ClaimTypes.Name` is the customer reference; email from `UserManager`; first name = email local part, last name `Shopper` | `SubscribeEndpoint`, `SubscribeAsync` |
| Subscription reference | `<user>\|<plan>` | `SubscribeAsync` |
| Held states | Active, Trialing, PastDue, SoftFailure, Pending, Assessing, AwaitingSignup | `HeldStates` |
| Switch | `PreservePeriod` default, default price point | `SwitchAsync` |
| HTTP mapping | 400 illegal/missing handle, 404 unknown or not-owned, 422 provider refusal with its messages, 429 to 503, 401/403 to 502, timeouts 504; via `ExceptionMiddleware` | `Run`, `ExceptionMiddleware` |
| Payment collection (assumption 3 resolved) | Sandbox refused $299 with automatic collection and no card (422, as predicted). Subscriptions are created with `payment_collection_method = remittance` (invoice billing, no card), configurable through `Maxio:PaymentCollectionMethod` | `MaxioSettings.PaymentCollectionMethod`, `SubscribeAsync` |
| Missing planHandle | 400 | endpoints |
