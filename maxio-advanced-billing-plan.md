# Maxio Advanced Billing plan — eShopOnWeb subscription capability

All SDK contracts below are grounded in the SDK source this plugin ships at plugin-relative `sdk/dotnet/` (`sdk-map.md`, `map/operations/*.md`, and the source files those pages name). Source paths are relative to that SDK root. Plugin-relative source label `sdk:` is used below.

## 1. Scope & sequence

Additive, parallel capability in `src/PublicApi` (JWT-authenticated, caller identity from the token); the existing Catalog → Basket → Order flow is untouched.

| # | Step | Operations used | Endpoint |
| --- | --- | --- | --- |
| 1 | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`; fail fast; register one long-lived SDK client (DI) with Basic auth, server node, explicit logger factory, per-attempt timeout, and a single whole-call token boundary; add an application-owned claim store as a `DbSet` on `CatalogContext`. | none | startup |
| 2 | Browse plans: list products in the configured product family using the `handle:` form of `ProductFamilyId`; map to a DTO with handle/name/price/interval/price-point id and a `Truncated` flag. | `client.ProductFamilies.ListProductsForProductFamily` | `GET /api/subscription-plans` |
| 3 | Subscribe: parse `ClaimTypes.Name` from `HttpContext.User` as the stable user reference; take a claim; ensure a Maxio customer (lookup by reference, create with the same reference if absent); check the requested plan handle against the plans returned in step 2; create the subscription with `CustomerId`, `ProductHandle` and a deterministic `Reference`; record ids/state in the claim. | `client.Customers.ReadCustomerByReference`, `client.Customers.CreateCustomer`, `client.Subscriptions.CreateSubscription`, `client.Subscriptions.FindSubscription` | `POST /api/subscriptions` |
| 4 | My subscriptions: read the stored Maxio customer id and list that customer's subscriptions; map `Subscription` → DTO (plan, price, state, next billing date). | `client.Customers.ListCustomerSubscriptions` | `GET /api/my-subscriptions` |
| 5 | Error boundary, reconciliation tests, self-verification guide; settle the code-location cells. | all of the above | cross-cutting |

A capability the map lacks is a Blocker (§6), never an invented data path. In particular, no "list subscription plans by family handle" operation other than `ListProductsForProductFamily` is needed: its `ProductFamilyId` doc explicitly accepts a handle prefixed with `handle:`.

---

## 2. CONTRACT SHEET

⚠ **Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.** `requestOptions` and `cancellationToken` follow it as the 2nd/3rd parameters.

⚠ **Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits** (e.g. a request record from `Requests/<Controller>/` is `MaxioAdvancedBilling.Requests.<Controller>.…`, not `MaxioAdvancedBilling.Requests.…`; an error from `Errors/` is `MaxioAdvancedBilling.Errors.…`; `RawError` is `MaxioAdvancedBilling.Core.ErrorResponse.RawError`).

### Per-operation rows

| Controller · operation | Method signature | Request record + members | Body model + fields (wire names) | Response envelope + inner fields read | Error case A/B + accessors + payload type | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `ListProductsForProductFamily` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (doc: "Either the product family's id or its handle prefixed with `handle:`" → pass `"handle:" + Maxio:ProductFamilyHandle`); `Page: int` (default 1, `[Minimum(1)]`); `PerPage: int` (default 20, `[Maximum(200)]`); doc-named fields deliberately left out: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `IncludeArchived`, `Include` (we want every non-archived product in the family, unfiltered). | none (GET) | `IReadOnlyList<ProductResponse>` — each `ProductResponse.Product (product)`, inner: `Id (id)`, `Handle (handle)`, `Name (name)`, `PriceInCents (price_in_cents)`, `Interval (interval)`, `IntervalUnit (interval_unit)`, `ExpirationIntervalUnit (expiration_interval_unit)`, `DefaultProductPricePointId (default_product_price_point_id)`, `Taxable (taxable)`, `RequireCreditCard (require_credit_card)`. | **Case A** `ApiException<ListProductsForProductFamilyError>`; `TryGetString(out string? value)` [404], `TryGetRawError(out RawError? error)` [fallback]; payload `string` / `RawError`. | Page-number paging via `Page`/`PerPage`; **no SDK `Pageable` helper** and no total in the return. Loop until a page returns fewer than `PerPage`; cap at 5 pages (1000 products). | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/ProductResponse.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Errors/ListProductsForProductFamilyError.cs` |
| `client.Customers` · `ReadCustomerByReference` | `Task<CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ReadCustomerByReferenceRequest`: `Reference: string, required` (wire `reference`, query param); reference = the `ClaimTypes.Name` value from the JWT. | none (GET) | `CustomerResponse.Customer (customer)`, inner: `Id (id)`, `Reference (reference)`, `Email (email)`, `FirstName (first_name)`, `LastName (last_name)`. | **Case B** `ApiException<RawError>` — `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. A 404 is the "no customer yet" signal; read it off `ex.Error.StatusCode`. | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs` |
| `client.Customers` · `CreateCustomer` | `Task<CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?, optional` — set it. | `CreateCustomerRequest.Customer (customer): CreateCustomer, required`; nested `CreateCustomer`: `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?, optional` (set to the stable user reference), `AdditionalProperties` extension bag. Doc-named fields left out: all address/phone/locale/VAT/tax/salesforce/branding/`ParentId` fields — the request only needs a name, email and the reference. | `CustomerResponse.Customer (customer)`, inner: `Id (id)`, `Reference (reference)`. | **Case A** `ApiException<CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel? value)` [422], `TryGetRawError(out RawError? error)` [fallback]; payload `CustomerErrorResponseModel` with `Errors (errors): ErrorsCustomerErrorResponse?` (`MaxioAdvancedBilling.Models.AnyOf`). | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs`; `src/MaxioAdvancedBilling/Errors/CreateCustomerError.cs` |
| `client.Subscriptions` · `CreateSubscription` | `Task<SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?, optional` — set it. | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required`; nested `CreateSubscription` fields set: `CustomerId (customer_id): int?` (doc: "Required, unless a `customer_reference` or a set of `customer_attributes` is given"), `ProductHandle (product_handle): string?` (doc: "Required, unless a `product_id` is given instead"), `Reference (reference): string?` (our deterministic reference for reconciliation), `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` — set to `CollectionMethod.Invoice` because live sandbox traffic rejected the default automatic method with "No payment method was on file"; the enum and its doc are in `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs` / `Models/CreateSubscription.cs`. Doc-named fields deliberately left out: `ProductId`, `ProductPricePointId/Handle`, `CustomPrice`, `CustomerAttributes`, `CustomerReference`, `PaymentProfileId/Attributes`, `CreditCardAttributes`, `BankAccountAttributes`, `Components`, `NextBillingAt`, `InitialBillingAt`, `CalendarBilling`, `Coupon*`, `Metafields`, `Group`, `OfferId`, `Ref`, `Currency`, `Agreement*` — the seeded plans need no trial/setup fee; the default price point applies, while the collection method is explicitly `invoice` as recorded above. | `SubscriptionResponse.Subscription (subscription): Subscription?` — **one level down**; inner read: `Id (id)`, `State (state)`, `ProductPriceInCents (product_price_in_cents)`, `CurrentBillingAmountInCents (current_billing_amount_in_cents)`, `NextAssessmentAt (next_assessment_at)`, `Product (product)`, `Reference (reference)`, `ProductPricePointId (product_price_point_id)`, `ProductPricePointType (product_price_point_type)`. Confirmation shows plan (`Product.Handle`/`Product.Name`), price, state and next billing date (`NextAssessmentAt`). | **Case A** `ApiException<CreateSubscriptionError>`; `TryGetErrorListResponseModel(out ErrorListResponseModel? value)` [422], `TryGetRawError(out RawError? error)` [fallback]; payload `ErrorListResponseModel` with `Errors (errors): IReadOnlyList<string>, required`. | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Errors/CreateSubscriptionError.cs`; `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs` |
| `client.Subscriptions` · `FindSubscription` | `Task<SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `FindSubscriptionRequest`: `Reference: string?, optional` (wire `reference`, query param) — set to the deterministic subscription reference. | none (GET) | `SubscriptionResponse.Subscription (subscription): Subscription?`, inner: `Id (id)`, `State (state)`, `ProductPriceInCents`, `NextAssessmentAt`, `Product`, `Reference`. | **Case A** `ApiException<FindSubscriptionError>`; `TryGetNoContent(out RawError? value)` [404], `TryGetRawError(out RawError? error)` [fallback]; payload `RawError`. | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs` |
| `client.Customers` · `ListCustomerSubscriptions` | `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ListCustomerSubscriptionsRequest`: `CustomerId: int, required` (doc: "The Chargify id of the customer") — take the stored `MaxioCustomerId`; never a caller-supplied id. | none (GET) | `IReadOnlyList<SubscriptionResponse>` — each `Subscription (subscription): Subscription?`, inner: `Id (id)`, `State (state)`, `ProductPriceInCents (product_price_in_cents)`, `NextAssessmentAt (next_assessment_at)`, `Product (product)`, `Reference (reference)`, `ProductPricePointId (product_price_point_id)`. | **Case B** `ApiException<RawError>` — `StatusCode`, `ReadAsBytes()`, `ReadAsString()`, `ReadAsJson<T>()`. | none (request has no `page`/`per_page`) | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs` |

⚠ A request model may mark nothing required, and then `required?` selects nothing for you — `CreateSubscription`'s nested model marks no field `required`; carry the fields its own per-member docs tie to acceptance (`customer_id`, `product_handle`) and the reconciliation field (`reference`), and say which doc-named fields you left out (listed in the row above).

### Enum value tables actually needed

| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` (`OpenStringEnum<SubscriptionState>`, `state`) | wire value |
| --- | --- |
| `Pending` | `pending` |
| `FailedToCreate` | `failed_to_create` |
| `Trialing` | `trialing` |
| `Assessing` | `assessing` |
| `Active` | `active` |
| `SoftFailure` | `soft_failure` |
| `PastDue` | `past_due` |
| `Suspended` | `suspended` |
| `Canceled` | `canceled` |
| `Expired` | `expired` |
| `Paused` | `paused` |
| `Unpaid` | `unpaid` |
| `TrialEnded` | `trial_ended` |
| `OnHold` | `on_hold` |
| `AwaitingSignup` | `awaiting_signup` |

Not a C# enum: no `.ToString()` to the wire value. Render the DTO state from the enum's `Match(..., otherwise(string))` or its `Value` (both visible in `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`); keep the `otherwise` arm for a provider value added later.

| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` (`interval_unit`) | wire value |
| --- | --- |
| `Day` | `day` |
| `Month` | `month` |

| `MaxioAdvancedBilling.Models.Enums.ExpirationIntervalUnit` (`expiration_interval_unit`) | wire value |
| --- | --- |
| `Day` | `day` |
| `Month` | `month` |
| `Never` | `never` |

Source: `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`, `IntervalUnit.cs`, `ExpirationIntervalUnit.cs`.

### Client construction / auth / server-node facts

| Fact | Grounded value | Source |
| --- | --- | --- |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`; every API group is a property (`client.Customers`, `client.ProductFamilies`, `client.Subscriptions`). DI: `services.AddMaxioAdvancedBillingClient(options => …)` (singleton; configure callback runs once at first resolve); set a `PooledConnectionLifetime` on the primary handler. | `sdk-map.md` *Getting a client*; `src/MaxioAdvancedBilling/MaxioAdvancedBillingClient.cs` |
| Options / `using` | `MaxioAdvancedBillingClientOptions` in `MaxioAdvancedBilling`; also import `MaxioAdvancedBilling.Servers`, `MaxioAdvancedBilling.Core.Authentication.Basic`, `MaxioAdvancedBilling.Core.Configuration`, `MaxioAdvancedBilling.Core`, `MaxioAdvancedBilling.Core.Exceptions`, `MaxioAdvancedBilling.Core.ErrorResponse`, `MaxioAdvancedBilling.Core.Models`, `MaxioAdvancedBilling.Models`, `MaxioAdvancedBilling.Models.Enums`, `MaxioAdvancedBilling.Errors`, and the request-record child namespaces. | `sdk-map.md` *Namespaces by content type* |
| Auth | HTTP Basic, `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` — the map states the username is a Maxio Chargify API key and the password is `x`. All six in-scope ops carry **Auth**: `options.BasicAuth`. A null option falls back to `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME` / `…_PASSWORD` at construction; we set it from configuration, so no fallback. | `sdk-map.md` *Servers & auth*; `src/MaxioAdvancedBilling/Core/Authentication/Basic/BasicAuthCredentials.cs` |
| Environments | `ServerEnvironment.Us` (default), `ServerEnvironment.Eu`, namespace `MaxioAdvancedBilling.Servers`. | `sdk-map.md` *Servers & auth*; `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs` |
| Server groups | Two: `Production` (Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`) and `Ebb` (`https://events.chargify.com/{site}` both). All six in-scope ops carry no `Server group` bullet → default `Production`. `Ebb` is untouched. | `sdk-map.md` *Servers & auth*; `map/operations/*.md` |
| Server overrides | `options.Server.Production.Us.Site` (template `{site}`, default `"subdomain"`) for subdomain-derived base URL; `options.Server.Production.Us.BaseUrl` for a verbatim override. `Environment` is captured at construction; `Server.*` is re-resolved per request — configure both before constructing. | `sdk-map.md` *Servers & auth*; `dotnet-configuration-resilience` *ServerOptions configuration* |
| Timeout / retries | `options.Timeout` is **per attempt** (default 100 s); `RetryOptions` defaults `MaxRetries = 3`, `Delay = 1 s`, `BackoffFactor = 2`, `MaxJitter = 500 ms`, idempotent methods `GET, HEAD, PUT, DELETE, OPTIONS`. A client you construct must set `HttpClient.Timeout = Timeout.InfiniteTimeSpan`. | `sdk-map.md` *Getting a client*; `dotnet-configuration-resilience` *Retries* / *Bounding a call* |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A plan handle accepted by `CreateSubscription` must be one returned by `ListProductsForProductFamily` for `Maxio:ProductFamilyHandle` — not merely a handle that exists at the provider. | `{CreateSubscription}` ← `{ListProductsForProductFamily}` | The subscribe service fetches the plan list and rejects any `planHandle` not present in it **before** calling `CreateSubscription`; store the matched `Product.Handle`/`Id` for the write. |
| A `CustomerId` accepted by `CreateSubscription` or `ListCustomerSubscriptions` must be the `Customer.Id` returned by `ReadCustomerByReference`/`CreateCustomer` for this JWT user and kept in the app-owned claim. | `{CreateSubscription}, {ListCustomerSubscriptions}` ← `{ReadCustomerByReference}, {CreateCustomer}` | The service passes only the `MaxioCustomerId` saved in the claim row; no id is read from the request body or client. |

---

## 3. Trap notes

**Step 1 — client / config / claim store**
- `AddMaxioAdvancedBillingClient` fills `Logging.LoggerFactory` from the container, runs the configure callback only once, and registers a singleton client over a named singleton `HttpClient`; a rotated code-set credential and a mutated `options.Environment` never reach that client. **MUST load `dotnet-client-initialization`**
- HTTP Basic takes a specific half per credentials property, and a property left null is read from a different SDK-owned environment variable; using the wrong half (or relying on that fallback) is a first-call 401, not a startup failure. **MUST load `dotnet-authentication`**
- `options.Timeout` bounds one attempt and the default 100 s is retried, so it is not the budget the HTTP caller sees; `Environment` and `Server.*` are read at different times, and a finite `HttpClient.Timeout` races the attempt timeout. **MUST load `dotnet-configuration-resilience`**

**Steps 2–4 — calls / bodies**
- Every operation takes one request record first, then `requestOptions`/`cancellationToken`; a response wrapper such as `SubscriptionResponse.Subscription` is one level down, and reading the wrapper instead of the inner record compiles cleanly into nulls. **MUST load `dotnet-calling-endpoints`**
- Wire names differ from C# names (`price_in_cents` ↔ `PriceInCents`), `required` members must be set in the initializer, open enums are not C# enums, and unknown provider fields land in `AdditionalProperties` (a numbered variant only on a model that already has that property). **MUST load `dotnet-models`**

**Step 3 — writes**
- A `POST` is resent on 408/425/429/503 even though it is not retried on 500/transport failure/timeout, and a transport failure leaves the outcome unknown — a catch that only reports failure settles nothing. **MUST load `dotnet-configuration-resilience`**

**Step 5 — errors / tests**
- Typed errors, `RawError` and `ApiException<T>` sit in different namespaces, and a catch ladder around only `ApiException<TError>` misses leaves of the `SdkException` family (including the deserialization leaf). **MUST load `dotnet-error-handling`**
- Stubbing at the wrong seam, or not asserting the outgoing request, lets a wrong verb/route/body compile and pass a test; retry timing and backoff depend on the clock. **MUST load `dotnet-testing`**

---

## 4. REQUIRED READING

Load all of these **before implementation starts** (de-duplicated; every `dotnet-*` copy must be the one shipped with this plugin):

- `maxio-advanced-billing:dotnet-client-initialization` · client construction, HttpClient lifetime, DI registration, server node, webhooks (Step 1)
- `maxio-advanced-billing:dotnet-authentication` · Basic credentials, credential provider, env fallback, startup fail-fast (Step 1)
- `maxio-advanced-billing:dotnet-calling-endpoints` · request record, `requestOptions`/`cancellationToken`, response envelope level (Steps 2–4)
- `maxio-advanced-billing:dotnet-models` · required/nullable members, wire names, open enums, `AdditionalProperties` (Steps 2–4)
- `maxio-advanced-billing:dotnet-error-handling` · `ApiException<T>` Case A/B accessors, `SdkException` family, error boundary (Step 5 — always required)
- `maxio-advanced-billing:dotnet-configuration-resilience` · retries, per-attempt vs total timeout, base URL, manual page loop, logging/hooks, write reconciliation (Steps 1, 3, 5)
- `maxio-advanced-billing:dotnet-testing` · HttpClient stub seam, fake clock, constructing SDK exceptions, asserting outgoing request (Step 5)

Always carry this hazard verbatim: "a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`)."

---

## 5. PRODUCTION READINESS

| # | Concern | The decision the plan must record |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` into a settings type in `Program.cs` with `.ValidateDataAnnotations().ValidateOnStart()`; reject null/whitespace before the host serves, naming the missing key and never echoing a value. Basic auth is two parts: `Username` = `Maxio:ApiKey`, `Password` = the map's protocol constant `x`, both set in the DI callback so neither is blank. `Maxio:BaseUrl` is optional and needs no guard. No fallback to SDK env vars or placeholders. Decision: 10 s per attempt and a 30 s total budget, implemented by `Program.cs` (`options.Timeout`) and `SubscriptionService.Bounded` respectively. |
| 2 | **Secret sourcing & rotation** | Secrets live in .NET user-secrets (`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`), never a repo file. `AddMaxioAdvancedBillingClient(options => …)` builds `BasicAuth` once when the singleton is first resolved and captures it; a rotated key takes effect only after a process restart. Rotation without a restart would require `options.BasicAuthProvider` instead — out of scope. |
| 3 | **Total timeout budget** | Caller gets a hard **30 s** per HTTP request, not 100 s×4. Set `options.Timeout = 10 s` (per attempt) and `HttpClient` timeout infinite; one `CancellationTokenSource` linked to `HttpContext.RequestAborted` with `CancelAfter(30 s)` at the integration boundary is shared by all up-to-three SDK calls inside `POST /api/subscriptions`, so their bounds cannot sum to 90 s. Never expose the default 100 s attempt timeout or the ≈407 s four-attempt worst case. |
| 4 | **Write-retry ownership** | Default retries apply to the reads (`GET` is in `IdempotentMethods`): transport failure/timeout/500 are retried, 408/425/429/503 on any method. The SDK must not resend `CreateCustomer` or `CreateSubscription`: pass `new RequestOptions { MaxRetries = 0 }` on both writes, covering the four statuses it would otherwise resend on `POST`. Keep the per-attempt `Timeout` on those calls. |
| 5 | **Idempotency & ambiguous writes** | Neither write exposes a caller-supplied key: `CreateCustomerOperationRequest` and `CreateSubscriptionOperationRequest` carry only `Body` — no idempotency/request-id member. The injected `Idempotency-Key` header is a fresh Guid per call and is **not** a key. Real dedupe is the app-owned claim row written before each SDK call (DUPLICATE CLAIMS); ambiguous outcomes are settled by `ReadCustomerByReference` and `FindSubscription` (UNKNOWN OUTCOMES). |
| 6 | **Observability** | SDK `Information` request/response lines, `Warning` retries (event 1006) and `Error` terminal failures go to the host logger via an explicitly assigned `ILoggerFactory`. The service logs subscribe start/completion at `Information` with our correlation id plus Maxio customer id and subscription id/state; never bodies. The in-scope error payloads (`CustomerErrorResponseModel`, `ErrorListResponseModel`, `RawError`) declare no provider request-id member, so the logged correlation id is ours plus HTTP status from `ApiException.StatusCode` / `RawError.StatusCode`. |
| 7 | **Sensitive data** | `CreateCustomer` carries PII (`first_name`, `last_name`, `email`); `CreateSubscription` carries `reference`/`customer_reference`. Keep `LogRequestBody = false`, assign `Logging.LoggerFactory` explicitly in production (so `MAXIO_ADVANCED_BILLING_LOG trace` is ignored), never log a request body, and add `email`, `first_name`, `last_name`, `reference`, `customer_reference`, `api_key` to `Logging.RedactedKeys`. No card/bank fields are set, so none enter a body. |
| 8 | **Environment selection** | Only the `Production` server group is touched; no in-scope op is on `Ebb`. Use `ServerEnvironment.Us` → `https://{site}.chargify.com`. The SDK declares **no sandbox environment**: sandbox is enforced by setting `options.Server.Production.Us.Site = Maxio:Subdomain` from user-secrets pointing at the seeded sandbox site (`cp-exp-3`), with `Maxio:ApiKey` for that site; dev/CI secrets must never carry a production subdomain. When `Maxio:BaseUrl` is set, assign `options.Server.Production.Us.BaseUrl` verbatim and skip the `Site` derivation. |
| 9 | **Duplicate prevention under concurrency** | Both writes are caller-triggerable twice; both have a DUPLICATE CLAIMS row. Claims live in the codebase's own EF Core store, `CatalogContext` (in-memory as `"Catalog"` under `UseOnlyInMemoryDatabase=true` per `src/Infrastructure/Dependencies.cs`), keyed by a **primary key**, which the in-memory store enforces on the second insert (a unique index may not be). No provider idempotency key replaces the claim. |
| 10 | **Partial results** | `ListProductsForProductFamily` is page-number paged with no `Pageable` and no total field. The plan-list DTO carries `Truncated`, set when the 5-page/1000-product cap is reached; a page with `Count < PerPage` (or empty) is the normal end signal. Never truncate silently. |
| 11 | **Unknown outcomes** | Both writes have UNKNOWN OUTCOMES rows: in the write's own `catch` for `SdkConnectionException`/`SdkTimeoutException`, re-read by the reference actually sent (`ReadCustomerByReference`, `FindSubscription`) before returning, and leave the claim in `Unknown` if the re-read also fails, for a later sweep. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `SubscriptionClaim` row in `CatalogContext`, primary key `Key = "eshop-user:" + ClaimTypes.Name value`, inserted `Pending` before the SDK call | PK conflict on the second insert → `DbUpdateException` (SQL Server) or `ArgumentException` (EF Core in-memory dictionary — verified by test) | `catch (Exception ex) when (IsDuplicateClaimFailure(ex))` around the claim insert → proceed via `ReadCustomerByReference` and load the existing claim, not a second provider call | `SubscriptionService.EnsureCustomerAsync`: `SubscriptionClaims.Add(claim)` + `SaveChangesAsync(ct)` precede `client.Customers.CreateCustomer`; `IsDuplicateClaimFailure` catch reconciles |
| `CreateSubscription` | `SubscriptionClaim` row in `CatalogContext`, primary key `Key = "eshop-sub:" + SubscriptionReference(user, planHandle) + ":" + planHandle`, inserted `Pending` before the SDK call | PK conflict on the second insert → `DbUpdateException` or `ArgumentException` | `catch (Exception ex) when (IsDuplicateClaimFailure(ex))` around the claim insert → re-read with `FindSubscription(reference)` and load the existing claim | `SubscriptionService.EnsureSubscriptionAsync`: `SubscriptionClaims.Add(claim)` + `SaveChangesAsync(ct)` precede `client.Subscriptions.CreateSubscription`; `IsDuplicateClaimFailure` catch reconciles |

Every row follows **claim → SDK call → record the result**: the claim write precedes the SDK call; release/void the claim when the provider refuses the call.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`GET /api/subscription-plans`) | Our page loop at `PerPage = 200`, 5 pages (1000 products) — the SDK fetches no further page for us | The plan-list DTO's `Truncated` field is set `true` on the cap; normal completion is a page with `Count < PerPage` | `SubscriptionService.LoadPlansAsync` (`truncated` / `SubscriptionPlansView.Truncated`), surfaced by `SubscriptionPlansListEndpoint` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | the stable user reference sent as `CreateCustomer.Reference` | `SubscriptionService.EnsureCustomerAsync` catch arms for `SdkTimeoutException` / `SdkConnectionException` / `ResponseDeserializationException`: `TryReadCustomerAsync` then `claim.MarkActive`, else `claim.MarkUnknown` | `SubscriptionServiceTests.Subscribe_SettlesUnknownCustomerWriteByReadingBackTheReference` (stub throws `HttpRequestException` on the POST, then returns the customer from lookup) |
| `CreateSubscription` | `FindSubscription` | the subscription `Reference` sent in `CreateSubscription.Reference` | `SubscriptionService.EnsureSubscriptionAsync` catch arms for `SdkTimeoutException` / `SdkConnectionException` / `ResponseDeserializationException`: `TryFindSubscriptionAsync` then `RecordSubscription`, else `claim.MarkUnknown` | `SubscriptionServiceTests.Subscribe_SettlesUnknownSubscriptionWriteByReadingBackTheReference` |

---

## 6. Assumptions & Blockers

- Assumption: `MAXIO_ENVIRONMENT` is listed among the arriving credential env vars, but the task defines no `Maxio:` binding key for it. The plan uses the map's default `ServerEnvironment.Us` and the optional `Maxio:BaseUrl` for any other host; it invents no configuration key. If a deployment needs `MAXIO_ENVIRONMENT` to select EU, that binding must be specified.
- Assumption: the plan a caller supplies on `POST /api/subscriptions` is the stable plan handle (`eshop-pro` or `basic-plan`), never the numeric id; the seeded handles are the identity contract.
- Assumption: the subscription `Reference` used for reconciliation is derived deterministically from the JWT user identity and plan handle (never `Guid.NewGuid()`).
- Assumption: the seeded metered component `api-call` ($0.01/unit) is catalog context only; the hero flow neither attaches components nor reports usage, so `CreateSubscription.Components` is left unset and no `Components` operations are in scope.
- Assumption: the stable user reference is the JWT `ClaimTypes.Name` value; `src/Infrastructure/Identity/IdentityTokenClaimService.cs` puts the username into that claim and `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` issues the token.
- Assumption: a new `SubscriptionClaim` entity/DbSet may be added to `CatalogContext` as the app-owned store for the claims; the in-memory configuration is already established in `src/Infrastructure/Dependencies.cs`.
- Assumption (live-verified): the sandbox accepts a subscription without captured card details only when `payment_collection_method` is set to `invoice`; the default automatic method is rejected with 422.
- Assumption (live-verified): customer and subscription references must be reconciled against Maxio on every subscribe, not only against the process-local claim, because the in-memory store loses its rows on restart while Maxio remains the system of record.
- Assumption (test-verified): EF Core's in-memory provider reports a duplicate primary key as `ArgumentException`, while SQL Server reports `DbUpdateException`; both are treated as claim conflicts.
- No blocker: every contract fact needed by the six in-scope operations is resolved from the map and the map-named source files above; no operation the flow needs is missing from the SDK.

---

## 7. Source labels

Every contract row's **source** cell above is one of: the map page (`map/operations/…`) or the map-named SDK source file it came from, each relative to plugin-relative SDK root `sdk/dotnet/`. No row is marked for a later lookup. Application decisions (timeout numbers, claim key shapes, page cap, DTO `Truncated`/state mapping, reference derivation, `invoice` collection method) were resolved against the task and live sandbox traffic; none remains open. No contract fact is labelled `UNVERIFIED`: every signature, wire name, enum value and error accessor was read from the map or a map-named file this session.
