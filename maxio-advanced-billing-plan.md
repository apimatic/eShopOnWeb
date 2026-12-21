# Maxio Advanced Billing integration plan — eShopOnWeb `src/PublicApi`

## 1. Scope & sequence

Additive, parallel subscription capability on `src/PublicApi`; existing Catalog → Basket → Order flow untouched.

| Step | What is built | SDK operations used |
| --- | --- | --- |
| 1 | Reference the plugin-shipped SDK project; register one singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:BaseUrl` (optional verbatim override), `Maxio:ProductFamilyHandle`; fail fast on missing/blank. Follow `Program.cs` + `Dependencies.cs` conventions. | — |
| 2 | `GET /api/subscription-plans`: fetch the catalog of plans in the configured product family, page through it, project to the endpoint DTO. | `MaxioAdvancedBilling.Api.ProductFamilies.ListProductsForProductFamily` |
| 3 | `POST /api/subscriptions`: validate the caller's plan handle against the step-2 list; guarantee a Maxio customer for the JWT identity; create the subscription with an app-owned reference; return plan/price/state/next-billing-date. | `ListProductsForProductFamily`, `MaxioAdvancedBilling.Api.Customers.ReadCustomerByReference`, `MaxioAdvancedBilling.Api.Customers.CreateCustomer`, `MaxioAdvancedBilling.Api.Subscriptions.CreateSubscription` |
| 4 | `GET /api/my-subscriptions`: list the subscriptions belonging to the JWT identity's Maxio customer. | `ReadCustomerByReference`, `MaxioAdvancedBilling.Api.Customers.ListCustomerSubscriptions` |
| 5 | Duplicate prevention, ambiguous-write reconciliation, error boundary, observability, tests. | `ReadCustomerByReference`, `MaxioAdvancedBilling.Api.Subscriptions.FindSubscription` |
| 6 | Verify build + flows with `UseOnlyInMemoryDatabase=true`, trusted HTTPS dev cert, PublicApi JWT bearer from `api/authenticate`, assigned port block only. | — |

A capability the map lacks is a Blocker (§6), never an invented data path.

---

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim. Each operation that takes input takes **ONE** request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for **that** type — never from where a neighbouring type sits.

### Per-operation rows

| Controller property · method signature | Request record + members (`Name: type, required?`) | Body model + fields (`Name (wire_name): type, required?`) | Response envelope + inner fields read | Error case + accessors + payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `MaxioAdvancedBilling.Api.ProductFamilies` · `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (doc: "Either the product family's id or its handle prefixed with `handle:`"); `Page: int = 1` (`[Minimum(1)]`); `PerPage: int = 20` (`[Maximum(200)]`); `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?, optional`; `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?, optional`; `StartDate/EndDate/StartDatetime/EndDatetime: DateTimeOffset?, optional`; `IncludeArchived: bool?, optional`; `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?, optional`. Doc-named fields left out: `DateField`, `Filter`, all date fields, `IncludeArchived`, `Include` — none tie to call acceptance for this listing. Query wire: `page`←`Page`, `per_page`←`PerPage`. | none (GET). | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `ProductResponse { Product ("product"): MaxioAdvancedBilling.Models.Product, optional (no `required` in source) }`. Fields read from `Product`: `id ("id"): int?`, `name ("name"): string?`, `handle ("handle"): string?`, `price_in_cents ("price_in_cents"): long?`, `interval ("interval"): int?`, `interval_unit ("interval_unit"): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `product_price_point_id ("product_price_point_id"): int?`, `product_price_point_handle ("product_price_point_handle"): string?`, `product_price_point_name ("product_price_point_name"): string?`. | Case A — `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString([NotNullWhen(true)] out string? value)` [404]; `TryGetRawError([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` [fallback]. | page/per_page; no SDK paging helper — application loops `Page` (see PAGED READS). | `map/operations/ProductFamilies.md#ListProductsForProductFamily`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/ProductResponse.cs`; `src/MaxioAdvancedBilling/Models/Product.cs` |
| `MaxioAdvancedBilling.Api.Customers` · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required`. Query wire: `reference`←`Reference`. | none (GET). | `MaxioAdvancedBilling.Models.CustomerResponse { Customer ("customer"): MaxioAdvancedBilling.Models.Customer, required }`; fields read from `Customer`: `id ("id"): int?`, `reference ("reference"): string?`, `email ("email"): string?`. | Case B — `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; accessors always `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Route `/customers/lookup.json`; `<remarks>`: "Returns a customer by their unique reference ID. It will return a single match." | none. | `map/operations/Customers.md#ReadCustomerByReference`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `MaxioAdvancedBilling.Api.Customers` · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?, optional`. **No key-shaped member** (only `Body`); the `Idempotency-Key` header is `Guid.NewGuid()` per call (`Api/Customers.cs`) — not a key. | `MaxioAdvancedBilling.Models.CreateCustomerRequest { Customer ("customer"): MaxioAdvancedBilling.Models.CreateCustomer, required }`; `CreateCustomer`: `first_name ("first_name"): string, required`, `last_name ("last_name"): string, required`, `email ("email"): string, required`, `reference ("reference"): string?, optional` (the app-owned userId reference). Doc-named fields left out: `cc_emails`, `organization`, address/phone, `locale`, VAT/entity-identifier, `tax_exempt`, `surcharging`, `parent_id`, `salesforce_id`, `branding_theme_id` — none tied to call acceptance here. | `MaxioAdvancedBilling.Models.CustomerResponse { Customer ("customer"): MaxioAdvancedBilling.Models.Customer, required }`; read `Customer.Id ("id"): int?`. | Case A — `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel([NotNullWhen(true)] out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` [422]; `TryGetRawError([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` [fallback]; payload `CustomerErrorResponseModel { Errors ("errors"): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?, optional }`. | none. | `map/operations/Customers.md#CreateCustomer`; `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs`; `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs` |
| `MaxioAdvancedBilling.Api.Subscriptions` · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?, optional`. **No key-shaped member**; the `Idempotency-Key` header is `Guid.NewGuid()` per call (`Api/Subscriptions.cs`) — not a key. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest { Subscription ("subscription"): MaxioAdvancedBilling.Models.CreateSubscription, required }`; `CreateSubscription` fields set: `product_handle ("product_handle"): string?, optional at SDK level` (doc: "Required, unless a `product_id` is given instead"), `customer_id ("customer_id"): int?, optional at SDK level` (doc: "Required, unless a `customer_reference` or a set of `customer_attributes` is given"), `reference ("reference"): string?, optional` (app-owned subscription reference). Doc-named fields left out: `product_id`, `product_price_point_handle/id`, `custom_price`, `coupon_code(s)`, `payment_collection_method`, `customer_reference`, `customer_attributes`, all payment-profile attributes, `next_billing_at`, `initial_billing_at`, `defer_signup`, `components`, `metafields`, `currency`, `expires_at`. | `MaxioAdvancedBilling.Models.SubscriptionResponse { Subscription ("subscription"): MaxioAdvancedBilling.Models.Subscription?, optional }`; fields read from `Subscription`: `id ("id"): int?`, `reference ("reference"): string?`, `state ("state"): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `product_price_in_cents ("product_price_in_cents"): long?`, `current_period_ends_at ("current_period_ends_at"): DateTimeOffset?` (doc: "when the next regularly scheduled attempted charge will occur" — the next-billing-date surfaced to the user; the response model declares **no** `next_billing_at` field), `product ("product"): MaxioAdvancedBilling.Models.Product?` → `handle ("handle"): string?`, `name ("name"): string?`. | Case A — `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel([NotNullWhen(true)] out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` [422]; `TryGetRawError([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` [fallback]; payload `ErrorListResponseModel { Errors ("errors"): IReadOnlyList<string>, required }`. 3DS caveat in `<remarks>`: a 422 may carry an `action_link`. | none. | `map/operations/Subscriptions.md#CreateSubscription`; `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs`; `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |
| `MaxioAdvancedBilling.Api.Customers` · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required`. Template param `customer_id`←`CustomerId`. | none (GET). | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; inner fields read per CreateSubscription row. `<remarks>`: "Lists all subscriptions that belong to a customer." `<remarks>` caveat: with the new Catalog experience, `product`, `product_price_point_id` and `product_price_point_type` may be `null`. | Case B — `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` (four accessors as above). | none (no page/per_page member). | `map/operations/Customers.md#ListCustomerSubscriptions`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `MaxioAdvancedBilling.Api.Subscriptions` · `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?, optional`. Query wire: `reference`←`Reference`. | none (GET). | `MaxioAdvancedBilling.Models.SubscriptionResponse`; inner fields read per CreateSubscription row. Route `/subscriptions/lookup.json`; `<remarks>`: "Finds a subscription by its reference." | Case A — `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` [404]; `TryGetRawError([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` [fallback]. | none. | `map/operations/Subscriptions.md#FindSubscription`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A plan handle accepted by `POST /api/subscriptions` must be one returned by `GET /api/subscription-plans`. | `{Subscriptions.CreateSubscription}` ← `{ProductFamilies.ListProductsForProductFamily}` | In the subscribe endpoint/handler, before `CreateSubscription` is called, by checking the caller's handle against the `Handle` values of the `IReadOnlyList<ProductResponse>` fetched by `ListProductsForProductFamily` (a `ReadProductByHandle` lookup is not a substitute — it proves existence, not membership in the offered list). |
| The `CustomerId` sent on `CreateSubscription` must be the `Customer.Id` stored from an earlier `ReadCustomerByReference` hit or `CreateCustomer` result for the JWT identity. | `{Subscriptions.CreateSubscription}` ← `{Customers.ReadCustomerByReference}` / `{Customers.CreateCustomer}` | In the subscribe handler: read the stored `Customer.Id` written from the earlier call's `CustomerResponse`; never take `CustomerId` from client input. |

### Enum value tables actually needed

| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` (wire) | C# member |
| --- | --- |
| `pending` | `Pending` |
| `failed_to_create` | `FailedToCreate` |
| `trialing` | `Trialing` |
| `assessing` | `Assessing` |
| `active` | `Active` |
| `soft_failure` | `SoftFailure` |
| `past_due` | `PastDue` |
| `suspended` | `Suspended` |
| `canceled` | `Canceled` |
| `expired` | `Expired` |
| `paused` | `Paused` |
| `unpaid` | `Unpaid` |
| `trial_ended` | `TrialEnded` |
| `on_hold` | `OnHold` |
| `awaiting_signup` | `AwaitingSignup` |

Source: `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`. Open enum: an undeclared value lands in `Match`'s `otherwise(Value)` — surface `Value`, do not assume the 15 above are exhaustive.

| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` (wire) | C# member |
| --- | --- |
| `day` | `Day` |
| `month` | `Month` |

Source: `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`.

| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` (wire) | C# member |
| --- | --- |
| `automatic` | `Automatic` |
| `remittance` | `Remittance` |
| `prepaid` | `Prepaid` |
| `invoice` | `Invoice` |

Source: `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`. The enum doc ties `invoice`/`automatic` to Statements Architecture and `remittance`/`automatic`/`prepaid` to Relationship Invoicing. Live sandbox traffic settled the choice to `CollectionMethod.Invoice` (§6); the implementation sets `PaymentCollectionMethod` in `CreateSubscriptionAsync`.

### Client / auth / server facts

| Fact | Value (grounded) | Source |
| --- | --- | --- |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; only constructor `MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`; every API group is a property. DI: `services.AddMaxioAdvancedBillingClient(options => …)`. Register as one singleton capturing options at first resolve. | `src/MaxioAdvancedBilling/MaxioAdvancedBillingClient.cs`; `sdk-map.md#Getting a client` |
| Options | `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`: `Environment`, `Retry`, `Logging`, `TimeProvider`, `Server`, `Timeout`, `StreamReadTimeout`, `Hooks`, `BasicAuth`, `BasicAuthProvider`. | `src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs` |
| Auth | HTTP Basic. `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`; the map documents `username` = Maxio Chargify API key, `password` = `x` (literal constant from the map, not a secret). A credential left null is read from the SDK's own environment variable at construction; a value set in code wins. All six operations carry `options.BasicAuth`. | `sdk-map.md#Servers & auth` |
| Namespaces | `MaxioAdvancedBilling` (client/options), `.Api` (controllers), `.Models`, `.Models.Enums`, `.Errors`, `.Requests.<Controller>`, `.Core.Authentication.Basic`, `.Core.Exceptions`, `.Core.ErrorResponse`, `.Core.Models`, `.Core.Configuration`, `.Servers`. | `sdk-map.md#Namespaces by content type` |
| Environments | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) and `.Eu` — hosting regions, not sandbox/live selectors. | `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs`; `sdk-map.md#Servers & auth` |
| Server groups | `Production` — Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`; override `options.Server.Production.Us.BaseUrl` / `.Eu.BaseUrl`, `{site}` override `options.Server.Production.Us.Site` / `.Eu.Site` (`{site}` defaults to `"subdomain"`). `Ebb` — `https://events.chargify.com/{site}` (both regions); out of scope. All six operations resolve through `Production` (no Server-group bullet on any block). `Maxio:BaseUrl`, when set, is applied verbatim to the selected `Production` region's `BaseUrl` instead of deriving from `Maxio:Subdomain`. | `sdk-map.md#Servers & auth` |
| Retry defaults | `MaxioAdvancedBilling.Core.Configuration.RetryOptions`: `StatusCodesToRetry` 408/425/429/500/502/503/504; `IdempotentMethods` GET/HEAD/PUT/DELETE/OPTIONS; `MaxRetries` 3; `Delay` 1 s; `BackoffFactor` 2; `MaxJitter` 500 ms. `options.Timeout` is the per-attempt timeout. | `src/MaxioAdvancedBilling/Core/Configuration/RetryOptions.cs`; `sdk-map.md#Getting a client` |
| Result siblings | Every operation also has `{Operation}AsResult` returning `ApiResult<TResponse, TError>` with `StatusCode`/`Headers` on success and error. | `sdk-map.md#Error-handling model` |

---

## 3. Trap notes

- The first `client.{ApiGroup}.{Operation}(...)` call: an operation's input is one request record, not flat arguments, and envelope fields sit one level down. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`**
- Building `CreateCustomer`/`CreateSubscription`/`ListProductsForProductFamily` records and mapping `Product`/`Subscription`/open enums/`AdditionalProperties` onto endpoint DTOs: wire names, required members and union accessors are not the C# names. **MUST load `maxio-advanced-billing:dotnet-models`**
- Setting `BasicAuth.Username`/`Password` and deciding which credential option wins over the SDK's environment variable: the credential each scheme takes is not the env-var name. **MUST load `maxio-advanced-billing:dotnet-authentication`**
- Constructing the client and registering it as a singleton in `Program.cs`, including `HttpClient` ownership and DI lifetime. **MUST load `maxio-advanced-billing:dotnet-client-initialization`**
- Every `try/catch` around these calls: Case A typed errors, Case B `RawError`, and non-deserialization failures are different catch arms. **MUST load `maxio-advanced-billing:dotnet-error-handling`**
- Tuning retries/timeouts/per-attempt semantics, base-URL override, walking `page`/`per_page`, and request-body logging posture (`MAXIO_ADVANCED_BILLING_LOG` can arm body logging without a code change). **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Stubbing the `HttpClient` seam for build/test verification of the error, retry and ambiguous-write paths. **MUST load `maxio-advanced-billing:dotnet-testing`**

---

## 4. REQUIRED READING

Load every skill below **before implementation starts** (all plugin-qualified, all from this plugin's `dotnet-*` set):

- `maxio-advanced-billing:dotnet-client-initialization` — client construction, DI, webhook inbound (step 1).
- `maxio-advanced-billing:dotnet-authentication` — credentials on `MaxioAdvancedBillingClientOptions` (step 1).
- `maxio-advanced-billing:dotnet-calling-endpoints` — first calls, request records, cancellations (steps 2–4).
- `maxio-advanced-billing:dotnet-models` — request/response shapes and open enums (steps 2–4).
- `maxio-advanced-billing:dotnet-error-handling` — every error boundary; always required even when trap notes are few (step 5).
- `maxio-advanced-billing:dotnet-configuration-resilience` — retries, timeouts, base URL, pagination, logging/hooks (steps 1–5).
- `maxio-advanced-billing:dotnet-testing` — stub seam and ambiguous-write tests (step 5).

Hazard row, verbatim: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

---

## 5. PRODUCTION READINESS

| # | Concern | The decision the plan must record |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bind `Maxio:ApiKey` and `Maxio:Subdomain` from `IConfiguration` at startup in `Program.cs`; build `BasicAuthCredentials` with `Username = Maxio:ApiKey`, `Password = "x"` (map-documented constant). Refuse to start when `Maxio:ApiKey` or `Maxio:Subdomain` is missing or blank — a blank username is not a missing one, so check both parts — rather than discovering `AuthSchemeException` on the first call. `Maxio:BaseUrl` is optional; when present it must be a non-blank absolute URL. No raw values in any repo file. `dotnet-authentication` governs the mechanism. |
| 2 | **Secret sourcing & rotation** | Env vars `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY` are loaded into .NET user-secrets; only the binding keys `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl` appear in code/config. The DI registration builds the options object once when the singleton client is first resolved and captures it — a rotated secret takes effect only after process restart. Decision: rotation without restart is **not implemented** — the singleton captures the credential at first resolve in `Program.cs`, so rotating a secret takes effect on process restart; no `BasicAuthProvider` is used. |
| 3 | **Total timeout budget** | `options.Timeout` is per-attempt, not the budget. Decision: `Timeout = 10 s`, default `MaxRetries = 3`, `Delay = 1 s`, `BackoffFactor = 2` (map defaults); the caller gets a **30 s** wall-clock budget enforced by an endpoint `CancellationTokenSource`, with `HttpClient.Timeout = Timeout.InfiniteTimeSpan` so the SDK owns the per-attempt bound. Decision: 30 s (`MaxioSubscriptionService.CallBudget`) is the total wall clock, enforced by the linked `CancellationTokenSource` in `MaxioSubscriptionService.Bounded`; `options.Timeout = 10 s` bounds one attempt only. |
| 4 | **Write-retry ownership** | Map `IdempotentMethods` = GET/HEAD/PUT/DELETE/OPTIONS. `CreateCustomer` and `CreateSubscription` are POST → SDK does **not** resend them under default options; `ListProductsForProductFamily`, `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription` are GET → may be retried. Do not add POST to `IdempotentMethods`; ambiguous POSTs are settled by §11, not by retry. |
| 5 | **Idempotency & ambiguous writes** | Neither POST has a key-shaped request-record member; the injected `Idempotency-Key` header is `Guid.NewGuid()` per call and is not a key. Real keys are application-owned: userId-derived `Customer.Reference` for `CreateCustomer`, userId/plan-derived `Subscription.Reference` for `CreateSubscription`; reconciliation via `ReadCustomerByReference(Reference)` and `FindSubscription(Reference)`. Provider keys are not used in place of the app claim. |
| 6 | **Observability** | `Information`: plan count, customer id, subscription id + state on success — never a request body. `Error`: status from `ApiException.StatusCode`/`RawError.StatusCode`, messages from `ErrorListResponseModel.Errors` (422 on both POSTs) and `CustomerErrorResponseModel.Errors`; request-id correlation from the app's `BaseResponse`/`CorrelationId()` flows through to logs. The generated error shapes in scope declare no provider request-id field — which provider correlation id reaches an error body is `UNVERIFIED`; log the app correlation id regardless. |
| 7 | **Sensitive data** | `CreateCustomer` carries `first_name`, `last_name`, `email`, `reference` (PII). Decision: `Logging.LogRequestBody` off; `Logging.LoggerFactory` assigned explicitly in DI; deny-list every sensitive form/body key (`customer.first_name`, `customer.last_name`, `customer.email`, `customer.reference`); no diagnostics echo a request body. An unset `LoggerFactory` would arm `MAXIO_ADVANCED_BILLING_LOG`, whose `trace` level forces body logging with no deploy — verify with `dotnet-configuration-resilience`. |
| 8 | **Environment selection** | Server groups from the map: `Production` (Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`) and `Ebb` (events). All six operations are on `Production`; `Ebb` is untouched. Development/testing targets the seeded sandbox through the configured `Maxio:Subdomain` with `ServerEnvironment.Us` (or `.Eu` per `MAXIO_ENVIRONMENT`); the SDK declares no sandbox environment, so test traffic is kept off the live system by the site subdomain, never by an environment enum. `Maxio:BaseUrl`, when set, replaces the derived URL verbatim. |
| 9 | **Duplicate prevention under concurrency** | Both POSTs can be triggered by a double-click; see DUPLICATE CLAIMS. Store = the app's `CatalogContext` (in-memory `Catalog` database under `UseOnlyInMemoryDatabase=true`), with a primary key on the app claim — the refusal a primary key gives even in an in-memory store. A read-before-write is not a refusal. |
| 10 | **Partial results** | See PAGED READS for `ListProductsForProductFamily`. The response `IReadOnlyList<ProductResponse>` has no total-count field; Decision: `SubscriptionPlanList.Truncated` is set by `MaxioSubscriptionService.GetPlansAsync` and surfaced as `ListSubscriptionPlansResponse.Truncated`, so a consumer of the HTTP response — not a log reader — learns the list was cut short. |
| 11 | **Unknown outcomes** | Both POSTs can lose the connection after Maxio acted; see UNKNOWN OUTCOMES. In each failing `catch`, re-read by the app reference before returning; if the re-read also fails, persist an `Unknown` claim for later reconciliation. Merely reporting failure is not an outcome. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` (one Maxio customer per eShopOnWeb user) | `MaxioAdvancedBilling.Api.Customers.CreateCustomer` — claim row in the app-owned `CatalogContext` (`Microsoft.eShopWeb.Infrastructure.Data.CatalogContext`, in-memory store), primary key = `(userId, claimKind="customer")`, written `Pending` before the SDK call. | Primary-key conflict on `SaveChangesAsync` from the second caller's claim write, before it reaches Maxio. Provider `reference` is stored beside the claim, never in place of it. | `catch (DbUpdateException)` / `InvalidOperationException` / `ArgumentException` in `MaxioSubscriptionService.AcquireClaimAsync`; do not call `CreateCustomer` on that path. | `MaxioSubscriptionService.EnsureCustomerAsync` → `AcquireClaimAsync(NewClaim(CustomerClaimKey(userId), …))`, then `CreateCustomerAsync` / `ReadCustomerByReferenceAsync`; `CompleteAsync` records the result. |
| `CreateSubscription` (double-click on the same plan) | `MaxioAdvancedBilling.Api.Subscriptions.CreateSubscription` — claim row in `CatalogContext`, primary key = `(userId, claimKind="subscription", planHandle)`, written `Pending` before the SDK call. | Primary-key conflict on `SaveChangesAsync` from the second caller's claim write, before it reaches Maxio. | `catch (DbUpdateException)` / `InvalidOperationException` / `ArgumentException` in `MaxioSubscriptionService.AcquireClaimAsync`; do not call `CreateSubscription` on that path. | `MaxioSubscriptionService.EnsureSubscriptionAsync` → `AcquireClaimAsync(NewClaim(SubscriptionClaimKey(userId, plan.Handle), …))`, then `FindSubscriptionByReferenceAsync` / `CreateSubscriptionAsync`; `CompleteAsync` records the result. |

Every row follows claim → SDK call → record result: insert `Pending` claim, call the SDK, then write the result (`Success` with customer/subscription id and reference) or release the claim when the provider refuses. Persisting the userId↔subscription mapping in `CatalogContext`: decision = **yes**, the `MaxioSubscriptionClaim` row is that mapping (`MaxioSubscriptionService.CompleteAsync`).

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `MaxioAdvancedBilling.Api.ProductFamilies.ListProductsForProductFamily` (`GET /api/subscription-plans`) | `PerPage` (max 200) per request and the application's fixed page cap; no SDK paging helper. | The list DTO's `Truncated` flag is set when the loop stops at the cap; the provider response type carries no total-count field. | `MaxioSubscriptionService.GetPlansAsync` sets `truncated` at `MaxPages`, carried by `SubscriptionPlanList.Truncated` → `ListSubscriptionPlansResponse.Truncated`. |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `MaxioAdvancedBilling.Api.Customers.CreateCustomer` | `MaxioAdvancedBilling.Api.Customers.ReadCustomerByReference` | `Reference` = the userId-derived customer reference set on `CreateCustomer` | `MaxioSubscriptionService.EnsureCustomerAsync`'s non-`ProviderRejected` catch → `ReconcileCustomerAsync` (re-reads by reference, else `MarkUnknownAsync`); replay resolves via `ResolveExistingCustomerClaimAsync`. | `MaxioSubscriptionServiceTests.AmbiguousCustomerWrite_IsReconciledByReference` (stub throws `HttpRequestException` after the create, then answers the lookup). |
| `MaxioAdvancedBilling.Api.Subscriptions.CreateSubscription` | `MaxioAdvancedBilling.Api.Subscriptions.FindSubscription` | `Reference` = the userId/plan-derived subscription reference set on `CreateSubscription` | `MaxioSubscriptionService.EnsureSubscriptionAsync`'s non-`ProviderRejected` catch → `ReconcileSubscriptionAsync` (re-reads by reference, else `MarkUnknownAsync`); replay resolves via `ResolveExistingSubscriptionClaimAsync`. | `MaxioSubscriptionServiceTests.AmbiguousSubscriptionWrite_IsReconciledByReference` (stub throws `HttpRequestException` after the create, then answers the reference lookup). |

---

## 6. Assumptions & Blockers

- Assumption: caller identity is the JWT `ClaimTypes.Name` value (grounded: `src/Infrastructure/Identity/IdentityTokenClaimService.cs` puts `ClaimTypes.Name` = userName into the token; `Program.cs` configures JWT bearer). Decision: it **is** the userId used for the app-owned customer reference and claim keys; read in `SubscribeEndpoint` / `MySubscriptionListEndpoint` from `context.User.FindFirst(ClaimTypes.Name)`.
- Assumption: the seeded catalog's product-family handle is supplied by `Maxio:ProductFamilyHandle` and its plan handles come from the listing operation; no catalog value is hard-coded in application configuration. The plans have no trial/setup fee, never expire, are not taxable, and need no payment method (from the task, not from the map).
- Assumption: `UseOnlyInMemoryDatabase=true` in this environment, so claim rows live only for the process lifetime — adequate for the double-click test, not for cross-restart durability. Decision: **no extra store is introduced**; cross-restart idempotency is settled at the provider by `MaxioSubscriptionService.EnsureSubscriptionAsync` calling `FindSubscriptionByReferenceAsync` before every create.
- `RESOLVED BY LIVE TRAFFIC`: the first sandbox `CreateSubscription` returned 422 with "No payment method was on file for the $299.00 balance". Following the plan's directive, the grounded `MaxioAdvancedBilling.Models.Enums.CollectionMethod.Invoice` was set in `MaxioSubscriptionService.CreateSubscriptionAsync`; the next live call returned 201 with state `active`. No other collection method is assumed.
- `UNVERIFIED`: whether the generated error bodies in scope carry a provider request-id to log; the read shapes declare none.
- No Blocker: every capability the hero flow needs (plan listing, customer read/create, subscription create/list/lookup) is present on the map at the cited paths.

---

## 7. Source labels

- Contract rows: `map/operations/ProductFamilies.md`, `map/operations/Customers.md`, `map/operations/Subscriptions.md` and the `src/MaxioAdvancedBilling/**` files named in each row's **Source** cell (plugin-relative SDK root `sdk/dotnet/`).
- Shared facts: `sdk-map.md` (identity, client/options, error model, defaults, namespaces, Servers & auth); `README.md` is not used.
- `UNVERIFIED`: provider request-id in error bodies (the read shapes declare none; the app correlation id is always logged).
- All former `YOUR CALL — not in the map` entries are settled in place: DTO `Truncated`, 30 s timeout budget, rotation-on-restart only, persisting the userId↔subscription mapping in `CatalogContext`, JWT `ClaimTypes.Name` as userId, and in-memory claim durability with provider-side reconciliation.
- Application conventions: `src/PublicApi/Program.cs`, `src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs`, `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs`, `src/Infrastructure/Identity/IdentityTokenClaimService.cs`, `src/Infrastructure/Dependencies.cs`, `src/Infrastructure/Data/CatalogContext.cs`.
