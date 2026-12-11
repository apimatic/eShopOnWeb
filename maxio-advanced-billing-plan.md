# Maxio Advanced Billing plan: eShopOnWeb subscriptions (Subscribe hero flow)

SDK root (plugin-relative): `sdk/dotnet/`. All `src/...` / `map/...` paths below are relative to it.
Project: `src/PublicApi` (net8.0, MinimalApi.Endpoint, JWT bearer). SDK is local source reference, not NuGet.

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Bind `Maxio:` section (ApiKey, Subdomain, ProductFamilyHandle, optional BaseUrl); fail startup if ApiKey/Subdomain/ProductFamilyHandle blank; register one singleton client (Basic auth, `Environment=Us`, Production group site/base URL). | none |
| 2 | `GET /api/subscription-plans`: list the plans (Maxio *products*) of family `handle:{Maxio:ProductFamilyHandle}`, page through all pages, drop archived, return handle/name/price/interval for display. | `client.ProductFamilies.ListProductsForProductFamily` |
| 3 | `POST /api/subscriptions` body `{ planHandle }`. (a) Re-read the plan list (step 2) and reject a handle not in it, BEFORE any customer/subscription call. (b) Resolve caller from JWT. (c) Converge customer by reference. (d) Converge subscription for (customer, plan). (e) Return plan/price/state/next-billing-date from the subscription read back. | `ListProductsForProductFamily`, `client.Customers.ReadCustomerByReference`, `client.Customers.CreateCustomer`, `client.Customers.ListCustomerSubscriptions`, `client.Subscriptions.CreateSubscription` |
| 4 | `GET /api/my-subscriptions`: find customer by reference (absent = empty list, never create), list the customer's subscriptions, map to the same DTO. | `ReadCustomerByReference`, `ListCustomerSubscriptions` |

Not used: component `api-call` (metered) is out of the Subscribe flow; no component allocation is sent. No payment method, trial, setup fee or coupon is sent.

Repo conventions (read-only survey; imitate, do not copy):
- Endpoint class pattern (`IEndpoint<IResult, TRequest, TDeps>`, `AddRoute` with `app.MapGet/MapPost("api/...")`, `.Produces<TResponse>()`, `.WithTags(...)`, request/response in sibling files named `XEndpoint.XRequest.cs` / `XEndpoint.XResponse.cs`, request derives `BaseRequest`, response derives `BaseResponse` with `CorrelationId`): `C:\...\repo\src\PublicApi\CatalogItemEndpoints\CreateCatalogItemEndpoint.cs` (POST + `[Authorize(... AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`) and `CatalogItemGetByIdEndpoint.cs` (GET, plain `Results.Ok/NotFound`).
- Endpoint registration is automatic (`builder.Services.AddEndpoints(); app.MapEndpoints();` in `src/PublicApi/Program.cs`); config is bound in `Program.cs` via `builder.Configuration` (+ `AddEnvironmentVariables()`).
- Error boundary: `src/PublicApi/Middleware/ExceptionMiddleware.cs` turns every unhandled exception into 500 (`DuplicateException` into 409), so Maxio failures must be translated inside the endpoint/service to the intended status.
- JWT identity: token built in `src/Infrastructure/Identity/IdentityTokenClaimService.cs` carries ONLY `ClaimTypes.Name` (user name) and `ClaimTypes.Role`. There is no user-id or email claim. `UserManager<ApplicationUser>` is registered in `Program.cs` (`AddIdentity<ApplicationUser, IdentityRole>`).
- Tests exemplar: `tests/PublicApiIntegrationTests` (`ApiTokenHelper.cs`, `ProgramTest.cs`).

## 2. CONTRACT SHEET

> WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer using the record's own property names, never flat arguments.
> WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All operations: auth `options.BasicAuth`; server group `Production`; throw-only; trailing params `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; no pagination bullet in the map (default: single response, no `Pageable`).
Controllers are `MaxioAdvancedBilling.Api.*`; accessed as `client.ProductFamilies`, `client.Customers`, `client.Subscriptions`.

| Controller property · method | Request record (+ members) | Body model (wire) | Response envelope + fields read | Error case · accessors · payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` returns `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>>` | `ProductFamilyId: string, required` ("id, or handle prefixed `handle:`"); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` (leave unset); optional filters/dates omitted | none | `ProductResponse.Product` (`product`, required) is `MaxioAdvancedBilling.Models.Product`: `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `Id (id): int?`, `InitialChargeInCents`, `TrialPriceInCents`, `TrialInterval`, `RequireCreditCard`/`RequestCreditCard: bool?` | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404 = family not found]; `TryGetRawError` [fallback]. Namespaces: `MaxioAdvancedBilling.Core.Exceptions.ApiException<T>`, `MaxioAdvancedBilling.Core.ErrorResponse.RawError` | `Page`/`PerPage` query params, caller walks pages; a page past the end returns empty (business-rules `listProductsForProductFamily`); returns plain list, so no cap/truncation signal from the SDK | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` returns `Task<MaxioAdvancedBilling.Models.CustomerResponse>` | `Reference: string, required` (query `reference`) | none | `CustomerResponse.Customer` (`customer`, required) is `MaxioAdvancedBilling.Models.Customer`: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | **B** `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`: `StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`. Not-found shows as `StatusCode == NotFound` (the status is a 404 per the spec; payload shape UNVERIFIED) | none | `map/operations/Customers.md`; `Models/CustomerResponse.cs`; `Models/Customer.cs`. Not-found status itself: UNVERIFIED (map's Case B row states no status) |
| `client.Customers.CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` returns `Task<MaxioAdvancedBilling.Models.CustomerResponse>` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (optional on the record, always set) | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required`. `CreateCustomer`: `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?` (SET: the lookup key); `Organization (organization): string?` (left out: server defaults it to first+last name, rule `createCustomer.14`); other address/VAT/tax fields left out | `CustomerResponse.Customer.Id (id): int?` (read back; needed as int for later calls), `.Reference`, `.Email` | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422]; `TryGetRawError` [fallback] | none | `map/operations/Customers.md`; `Models/CreateCustomerRequest.cs`; `Models/CreateCustomer.cs`. Business rule `createCustomer.1` (look the reference up first, reuse) |
| `client.Customers.ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, ...)` returns `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>>` | `CustomerId: int, required` | none | each `SubscriptionResponse.Subscription` (`subscription`, **nullable**) is `MaxioAdvancedBilling.Models.Subscription`: `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `Product (product): MaxioAdvancedBilling.Models.Product?` (nullable: null on catalog-experience subscriptions, rule `listSubscriptions`/`createSubscription`), `ProductPriceInCents (product_price_in_cents): long?`, `CurrentBillingAmountInCents (current_billing_amount_in_cents): long?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (the next billing date), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Reference (reference): string?`, `Customer (customer): Customer?`, `ProductPricePointId`, `CreatedAt` | **B** `ApiException<RawError>` | none per map (silence = default; whether Maxio caps this list server-side: UNVERIFIED) | `map/operations/Customers.md`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs` |
| `client.Subscriptions.CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` returns `Task<MaxioAdvancedBilling.Models.SubscriptionResponse>` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set) | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`. `CreateSubscription` marks NOTHING required, but the endpoint prose (rules `createSubscription` "neither product_handle, product_id nor offer_id" and "none of customer_id, customer_reference or customer_attributes") ties acceptance to: `ProductHandle (product_handle): string?` (SET, the plan handle) and `CustomerId (customer_id): int?` (SET, from step 3c). Also SET `Reference (reference): string?` = `eshop:{userKey}:{planHandle}` (informational + secondary lookup). Left out deliberately: `ProductPricePointHandle/Id` (default price point of the plan), `CustomerReference`, `CustomerAttributes` (customer is converged separately), `PaymentProfileId`, `CreditCardAttributes`, `PaymentProfileAttributes`, `BankAccountAttributes`, `PaymentCollectionMethod`, `Components`, `CouponCode`, `DeferSignup`, `NextBillingAt`, `InitialBillingAt`, `CalendarBilling` | `SubscriptionResponse.Subscription`: same fields as the ListCustomerSubscriptions row | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422]; `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`; `Models/CreateSubscription.cs`; business-rules `operations/subscriptions.md` `createSubscription` |

Optional secondary lookup (not required by the plan): `client.Subscriptions.FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` (`Reference: string?` as query `reference`) returns `SubscriptionResponse`; Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`, `TryGetNoContent(out RawError?)` [404], `TryGetRawError`. Whether a subscription `reference` is unique at Maxio: UNVERIFIED, so the plan keys on the customer's subscription list, not on this call. Source: `map/operations/Subscriptions.md`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `planHandle` accepted by POST `/api/subscriptions` (and passed as `CreateSubscription.ProductHandle`) must be the `Product.Handle` of a non-archived product the plans-list returns for the configured family | `client.Subscriptions.CreateSubscription` <- `client.ProductFamilies.ListProductsForProductFamily` (family `handle:{Maxio:ProductFamilyHandle}`) | In the subscribe service, before `ReadCustomerByReference`/`CreateCustomer`/`CreateSubscription` is called; it re-runs the same all-pages plan read the GET endpoint uses and rejects (4xx) a handle not in it. A handle from `GET /api/subscription-plans` is therefore the only thing that can succeed. |
| `CreateSubscription.CustomerId` must be the `Customer.Id` that find-or-create returned for this caller's reference | `CreateSubscription` <- `ReadCustomerByReference` / `CreateCustomer` | In the subscribe service, the id comes only from those responses for the JWT-derived reference; never from request input. |
| `ListCustomerSubscriptions.CustomerId` for `/api/my-subscriptions` must be the id found by the JWT-derived reference | `ListCustomerSubscriptions` <- `ReadCustomerByReference` | In the my-subscriptions service, from the lookup response only. |

### Enum / value tables needed

`MaxioAdvancedBilling.Models.Enums.SubscriptionState` (open string enum; static members; read via `==` against the members or `TryGetKnownValue`/`Match`; declared in `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`):

| Member | Wire |
| --- | --- |
| `Pending` | pending |
| `FailedToCreate` | failed_to_create |
| `Trialing` | trialing |
| `Assessing` | assessing |
| `Active` | active |
| `SoftFailure` | soft_failure |
| `PastDue` | past_due |
| `Suspended` | suspended |
| `Canceled` | canceled |
| `Expired` | expired |
| `Paused` | paused |
| `Unpaid` | unpaid |
| `TrialEnded` | trial_ended |
| `OnHold` | on_hold |
| `AwaitingSignup` | awaiting_signup |

`MaxioAdvancedBilling.Models.Enums.IntervalUnit` (open string enum): `Day` = day, `Month` = month. Source `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`.

### Client construction / auth / server facts

| Fact | Value | Source |
| --- | --- | --- |
| Client / options | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)` (only constructor); DI: `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)` registers a singleton, sets `HttpClient.Timeout` infinite, handler lifetime infinite | `sdk-map.md` Getting a client; `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Basic auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`. Username is the Chargify API key, password is the literal `x`. Alternative `BasicAuthProvider` is asked on every request (not needed; rotation needs a restart). If `BasicAuth` is left null the SDK reads `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME`/`_PASSWORD` at construction; we set it in code from `Maxio:ApiKey`, and code wins. A missing credential throws `AuthSchemeException` before sending. | `sdk-map.md` Servers & auth; `README.md` Credentials from environment variables |
| Environments | `MaxioAdvancedBilling.Servers.ServerEnvironment`: `Us` (default, `https://{site}.chargify.com`) and `Eu` (`https://{site}.ebilling.maxio.com`). There is NO sandbox member; "sandbox" is the Maxio site (`cp-exp-8`) plus its API key. Use `Us`. | `sdk-map.md` Servers & auth; `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs` |
| Server groups | 2: `Production` (all four operations in scope use it) and `Ebb` (`https://events.chargify.com/{site}`; NOT touched, no metered-event calls in scope). | `sdk-map.md` Servers & auth |
| Subdomain-derived base URL | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (default literal `"subdomain"`); the template `https://{site}.chargify.com` substitutes it. | `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| BaseUrl verbatim override | The only override point the map documents is `options.Server.Production.Us.BaseUrl` (`string`, template). When `Maxio:BaseUrl` is set, assign it to `options.Server.Production.Us.BaseUrl` (the group/environment the client targets) instead of setting `Site`; with no `{site}` placeholder in it, nothing is substituted. There is no single "base address" option on `MaxioAdvancedBillingClientOptions`. When unset, leave `BaseUrl` at its default and set `Site`. Whether the SDK normalises a trailing slash or a path prefix in this value: UNVERIFIED (see section 3 trap and section 6). | `sdk-map.md` Servers & auth (override point column); `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs`; `src/MaxioAdvancedBilling/ServerOptions.cs` |
| Namespaces to `using` | `MaxioAdvancedBilling`, `.Api` (not needed unless typed), `.Models`, `.Models.Enums`, `.Errors`, `.Requests.Customers`, `.Requests.Subscriptions`, `.Requests.ProductFamilies`, `.Core.Exceptions`, `.Core.ErrorResponse`, `.Core.Authentication.Basic`, `.Servers` (each separate) | `sdk-map.md` Namespaces by content type |
| Project reference | `dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Machine-local path. SDK targets `net10.0` and `netstandard2.0` (C# 14, uses the `field` keyword); the repo is `net8.0` (`Directory.Packages.props`), so a net8 consumer binds the `netstandard2.0` asset, and compiling the SDK project needs a .NET 10 SDK (installed here: 10.0.x; `global.json` is `8.0.x` with `rollForward: latestMajor`). | `sdk-map.md` identity; getting-started Install |

Caller identity and customer key (application facts, read from code): the JWT carries only `ClaimTypes.Name`. Resolve the stable `ApplicationUser` via `UserManager<ApplicationUser>.FindByNameAsync(name)`; reference = `ApplicationUser.Id`, email = `ApplicationUser.Email`. DECIDED: reference `eshop-user:{Id}`; names derived from the email local part.

## 3. Trap notes

1. Step 1, building options: base URL has two paths (verbatim override vs site-derived) and the override lives on a per-environment group member, not on the options root; getting either wrong sends traffic to the wrong host (or the default `subdomain` placeholder host). MUST load maxio:dotnet-configuration-resilience.
2. Step 1, credentials: Basic auth username/password roles and what happens on blank values (`AuthSchemeException` at first call, not at startup). MUST load maxio:dotnet-authentication.
3. Step 1, DI: client lifetime, HttpClient ownership and when options are captured. MUST load maxio:dotnet-client-initialization.
4. Steps 2-4, first call: one request record per call, `Body` wrappers, response envelopes one level down (`ProductResponse.Product`, `CustomerResponse.Customer`, nullable `SubscriptionResponse.Subscription`). MUST load maxio:dotnet-calling-endpoints.
5. Steps 2-4, model mapping: open enums (`SubscriptionState`, `IntervalUnit`) are not C# enums, `required` members, nullable `Product` on a subscription, `AdditionalProperties`. MUST load maxio:dotnet-models.
6. Customer lookup and subscription create: not-found on `ReadCustomerByReference` arrives as an exception (Case B), the create calls are Case A; a drifted body is a third exception type that bypasses a typed-only catch. MUST load maxio:dotnet-error-handling.
7. Steps 3a/2, paging and retries: `Page`/`PerPage` defaults, per-attempt timeout versus whole-call time, and which verbs the SDK resends on its own. MUST load maxio:dotnet-configuration-resilience.
8. Step 3c/3d, find-or-create under double click: callers of one key race in-process and a dropped connection can follow a write that happened; the order of find/write/find and the `Converge` helper. MUST load maxio:dotnet-configuration-resilience.
9. Tests: stubbing the HTTP seam and asserting the outgoing request (including the base URL). MUST load maxio:dotnet-testing.

## REQUIRED READING

Load all before implementation starts:
- maxio:dotnet-getting-started · map layer for every step
- maxio:dotnet-client-initialization · step 1 (DI, HttpClient)
- maxio:dotnet-authentication · step 1 (Basic auth, fail-fast)
- maxio:dotnet-calling-endpoints · steps 2-4 (request records, envelopes)
- maxio:dotnet-models · steps 2-4 (enums, nullables)
- maxio:dotnet-error-handling · steps 2-4 (catch ladder) — always
- maxio:dotnet-configuration-resilience · steps 1, 2, 3 (base URL, timeouts/retries, paging, `Converge`)
- maxio:dotnet-testing · verification

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 4. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials come from `IConfiguration` (`Maxio:ApiKey`; `Maxio:Subdomain` and `Maxio:ProductFamilyHandle` also required) bound in code, not from the SDK's env variables. The host validates at startup (options validation with start-up validation, or an explicit check before `builder.Build()`) that ApiKey, Subdomain and ProductFamilyHandle are non-blank and refuses to start otherwise. `Maxio:BaseUrl` is optional; when present it must be an absolute URI. The password is the constant `x`, no part to check. |
| 2 | Secret sourcing & rotation | `Maxio:ApiKey` from user-secrets/environment (`Maxio__ApiKey`) through `IConfiguration`, never committed to `appsettings.json`. The DI registration builds the options once at first resolve and the singleton keeps them, so a rotated key needs a process restart. Rotation without restart is not required. |
| 3 | Total timeout budget | SDK `Timeout` (100 s default) is per attempt; with `Retry.MaxRetries=3` a GET can take about 4 x timeout plus waits. Decision: set `options.Timeout = 15 s`, keep GET retries, and bound each endpoint call end to end by the request's `CancellationToken` linked to a 45 s `CancellationTokenSource` in the service; the subscribe path (several calls) is bounded by that one 45 s token. Enforced in the service layer, not by `HttpClient.Timeout` (infinite under the SDK's DI helper). |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` are POST and not in `Retry.IdempotentMethods` (GET, HEAD, PUT, DELETE, OPTIONS), so the SDK does not resend them; resend ownership is ours via the Converge helper (re-find, then possibly re-write). GETs (plans list, customer lookup, subscription list) may be resent by the SDK. |
| 5 | Idempotency & ambiguous writes | The injected `Idempotency-Key` header is not a key and is not cited. Customer: key = `Customer.Reference` (a member of `CreateCustomer`), found by `ReadCustomerByReference`. Subscription: no key member on the request record deduplicates it (`Reference` is not documented as unique, UNVERIFIED), so reconciliation = `ListCustomerSubscriptions(customer id)` and match `Product.Handle == planHandle` on a live state. See REPEATS. |
| 6 | Observability | Log at Information: plan list count, customer found/created (customer id, reference), subscription found/created (subscription id, state); Warning: Maxio 4xx mapped to client errors, Converge re-find after an ambiguous write; Error: 5xx/transport/timeouts/`ResponseDeserializationException`. Include the endpoint's `CorrelationId` and, from error bodies, the status and the `ReadAsString()` / `ErrorListResponse1` message text (truncated). The provider correlation id is not a documented body field in the map: UNVERIFIED, log whatever the error body carries. Never log the API key. |
| 7 | Sensitive data | Customer `first_name`, `last_name`, `email` are personal data. `Logging.LogRequestBody` stays off, `options.Logging.LoggerFactory` is assigned explicitly (the DI helper supplies the container's factory; confirm), so `MAXIO_ADVANCED_BILLING_LOG=trace` cannot turn body logging on silently; own log lines carry the Maxio customer id and eShop user id, not the email/name. No card data is in scope. |
| 8 | Environment selection | Groups: `Production` (used by all four operations) and `Ebb` (unused). Environments: `Us` (used; sandbox site `cp-exp-8` is addressed through `https://{site}.chargify.com`) and `Eu` (unused). The SDK declares no sandbox environment; test traffic is kept off the live system by the deployment setting `Maxio:Subdomain` to the sandbox site and `Maxio:ApiKey` to that site's key (never a production key). `Maxio:BaseUrl`, when set, replaces `Server.Production.Us.BaseUrl` verbatim and wins over the subdomain; leave unset in normal sandbox deployments. |
| 9 | Repeats & races | REPEATS below, rows for customer create and subscription create. |
| 10 | Partial results | PAGED READS below: plan list. |
| 11 | Unknown outcomes | REPEATS below: a dropped `CreateCustomer`/`CreateSubscription` is settled by the find, not reported as failure. |

### REPEATS

| Write | The key | How the provider shows it is done | Where in the code |
| --- | --- | --- | --- |
| `Customers.CreateCustomer` | eShop user: `Customer.Reference` = reference derived from `ApplicationUser.Id` (format decided: `eshop-user:{ApplicationUser.Id}`) | `Customers.ReadCustomerByReference(Reference)` returns the customer (match requires `Customer.Reference == key`); a not-found (Case B, `StatusCode` NotFound) means absent; a 422 from create (`TryGetCustomerErrorResponse1`) or transport failure/timeout means find again, return what is found, error stands only if that find is empty. Callers of one user wait in-process (per-key gate) before the find. | `MaxioSubscriptionService.SubscribeAsync` -> `Converge.Once("customer:"+ref)` |
| `Subscriptions.CreateSubscription` | (eShop user, `planHandle`): customer id + `Product.Handle`; also sent as `Reference` = `eshop:{userKey}:{planHandle}` | `Customers.ListCustomerSubscriptions(customerId)`; a match is the element whose `Subscription.Product.Handle == planHandle` and whose state is a live one (not `Canceled`, `Expired`, `FailedToCreate`; live set decided: every state except Canceled/Expired/FailedToCreate), never the first row of the list. After a 422, a transport failure or a timeout, list again and answer with the match; the error stands only if none. Callers of one (user, plan) wait in-process (per-key gate) before the find. Success for every caller = the same subscription DTO read from that record. | `MaxioSubscriptionService.SubscribeAsync` -> `Converge.Once("subscription:"+ref+plan)` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` (plans) | `PerPage` max 200; the service walks `Page` 1.. until an empty or short page, with a safety ceiling on pages (decided: 25 pages of 200) | the GET `/api/subscription-plans` response carries a boolean field `Truncated` set true when the ceiling stopped the walk; the subscribe path treats a truncated read as an error instead of accepting/rejecting a handle on partial data | `MaxioSubscriptionService.ReadPlansAsync` sets `PlanList.Truncated` |
| `Customers.ListCustomerSubscriptions` | none stated by the map (single response); a server-side cap is UNVERIFIED | no signal exists; accepted as unpaged per the map | N/A |

## 5. Business rules applied (ids from `business-rules/operations/*.md`)

- `createCustomer.1`: look the reference up with `readCustomerByReference` before creating, reuse the customer (step 3c).
- `listCustomers.1`: do not use `q` search to find a customer by reference; use `ReadCustomerByReference`.
- `listProductsForProductFamily.1`: family handle must be passed prefixed `handle:`; unknown family is 404.
- `createSubscription` (customer): one of `customer_id` / `customer_reference` / `customer_attributes` must be sent; (product): `product_handle`/`product_id`/`offer_id` must be sent unless the site uses the new Catalog experience; (payment): a payment method is required only when the product is paid with payment info required - the task states payment method not required, so none is sent (see Assumptions).
- Subscription listings can return a null `product` for catalog-experience subscriptions: handle null `Product` per subscription (skip or show without plan data).
- `createCustomer.14`: `organization` defaults to first+last name when omitted.
- Every request (`every-request.2`): Basic auth with the API key as username and `x` as password.

## 6. Assumptions & Blockers

Assumptions:
1. "Plans" are Maxio products; the plans list is `ListProductsForProductFamily` for `handle:{Maxio:ProductFamilyHandle}` and price/interval for display come from each `Product` (`PriceInCents`, `Interval`, `IntervalUnit`, the product's default price point). `ProductPricePoints.ListProductPricePoints` is not called; if a plan carries multiple price points only the default is offered. Minor.
2. `eshop-pro` is the "default subscribe target": the POST body takes an optional `planHandle`; when omitted the service uses the plan with handle `eshop-pro` only if the plans list offers it. DECIDED: config key `Maxio:DefaultPlanHandle` (appsettings.json: `eshop-pro`), used only when the body omits `planHandle`; still validated against the plans list (`MaxioSettings.DefaultPlanHandle`, `SubscribeAsync`).
3. CORRECTION from live run: with the default (automatic) collection Maxio answered 422 "No payment method was on file" for the $299 plan. The documented `CreateSubscription.PaymentCollectionMethod` is therefore sent, configured by `Maxio:PaymentCollectionMethod` (default `remittance`, invoice-based, no card); verified against the sandbox. Originally: no payment fields were planned. Maxio may still refuse signup for a site-architecture reason (rule: `payment_collection_method` must be valid for the site's architecture). UNVERIFIED defensive directive: if `CreateSubscription` returns 422, surface the `ErrorListResponse1` messages as a 4xx/502 and do not retry with other payloads speculatively; report to the user.
4. Customer identity: the token has only the user name; the Maxio customer reference is derived from `ApplicationUser.Id` (looked up via `UserManager`), email from `ApplicationUser.Email`. First/last name are derived from the email local part (`SplitName`); reference `eshop-user:{Id}` (`CustomerReference`). DECIDED.
5. A subscription to the same plan that is in a terminal state (canceled/expired/failed_to_create) does not block a new subscribe. DECIDED in `IsLiveFor`.
6. `/api/my-subscriptions` returns all of the customer's subscriptions whose plan can be read; it does not filter by family unless `Subscription.Product.ProductFamily?.Handle` is populated on the list response (UNVERIFIED), in which case filtering to the configured family is applied.
7. Not-found from `ReadCustomerByReference` is assumed to be HTTP 404 with a raw body; the map only says Case B. Implement as "`ApiException<RawError>` with `StatusCode == NotFound` = absent; any other status propagates". UNVERIFIED against live traffic.
8. `Maxio:BaseUrl` verbatim handling: assigned to `options.Server.Production.Us.BaseUrl`. Trailing slash/path-prefix normalisation by the SDK is UNVERIFIED; the sandbox assertion in tests should confirm the outgoing request URL.
9. The metered component `api-call` is intentionally not allocated at signup.

Blockers: none that stop planning. Build note: compiling the SDK project requires a .NET 10 SDK (present on this machine); a CI runner without the plugin cannot build the `ProjectReference`.
