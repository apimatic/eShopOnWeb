# Maxio Advanced Billing integration plan — eShopOnWeb subscription billing

Integration of Maxio Advanced Billing (system of record for recurring subscriptions) into
eShopOnWeb as an additive capability on `src/PublicApi`: `GET /api/subscription-plans`,
`POST /api/subscriptions`, `GET /api/my-subscriptions`. Hero flow: logged-in shopper lists
plans from the configured product family, subscribes idempotently, sees plan/price/state/
next-billing-date reflected in their account.

Repo conventions observed (pattern + exemplar to imitate, read at edit time):

- Endpoints: minimal-API endpoint classes, one file per endpoint plus request/response DTO
  files, grouped per capability folder — exemplar `src/PublicApi/CatalogItemEndpoints/CatalogItemGetByIdEndpoint.cs`.
- Persistence: EF Core `DbContext` + repository — exemplars `src/Infrastructure/Data/CatalogContext.cs`,
  `src/Infrastructure/Data/EfRepository.cs`. The app's records live here; the claim store for
  duplicate prevention is a new `DbSet` on this context (decision, §5 row 9).
- Layering: ApplicationCore for domain contracts, Infrastructure for data access/external
  services — the Maxio service layer goes in Infrastructure; DI wiring via
  `src/Infrastructure/Dependencies.cs`.
- SDK reference: plugin-local project reference to
  `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`
  (getting-started *Install*; machine-local path, say so at handover).

All SDK source paths below are plugin-relative to the SDK root `sdk/dotnet/`.

---

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 0 | Config binding: `Maxio:` section — `Maxio:ApiKey` (from `MAXIO_API_KEY`), `Maxio:Subdomain` (from `MAXIO_SITE_SUBDOMAIN`), `Maxio:ProductFamilyHandle` (from `MAXIO_DEFAULT_PRODUCT_FAMILY`), `Maxio:BaseUrl` (optional override). Values via .NET user-secrets; never in repo files. Fail-fast startup check (§5 row 1). | none (config only) |
| 1 | Client + DI: `MaxioAdvancedBillingClient` singleton via `services.AddMaxioAdvancedBillingClient(...)`; `BasicAuth = { Username = ApiKey, Password = "x" }`; `ServerEnvironment.Us`; `Server.Production.Us.Site = Subdomain` or `Server.Production.Us.BaseUrl = Maxio:BaseUrl` when set. | none (construction) |
| 2 | Plan catalog service + `GET /api/subscription-plans`: list products of the configured family, drop archived, map to DTO (name, handle, price, interval, trial price, credit-card-required flag). | `client.ProductFamilies.ListProductsForProductFamily` |
| 3 | Ensure-customer service (idempotent by user): claim row in app store → `ReadCustomerByReference` → on 404 `CreateCustomer` with the deterministic reference → record customer id in the store; on provider 422 duplicate-reference rejection, re-read. | `client.Customers.ReadCustomerByReference`, `client.Customers.CreateCustomer` |
| 4 | Subscribe: `POST /api/subscriptions` — validate requested plan handle against the family listing (§2 invariants), claim row in app store (PK = deterministic subscription reference), `CreateSubscription` with `CustomerId` + `ProductHandle` + `Reference` + future `NextBillingAt` (no payment captured at signup — §6.4); release claim on provider refusal; record result. | `client.Subscriptions.CreateSubscription` |
| 5 | Read-back / my-subscriptions: `GET /api/my-subscriptions` — resolve the caller's customer id from the store, list their subscriptions, map state/price/period. Confirm-after-create via the `CreateSubscription` response itself; unknown-outcome reconciliation via `FindSubscription` (§ UNKNOWN OUTCOMES). | `client.Customers.ListCustomerSubscriptions`, `client.Subscriptions.FindSubscription` |
| 6 | Error boundary + observability: Case A/B catch ladder per operation, hook-based per-attempt logging, no request-body logging (§5 rows 6–7). | all of the above |
| 7 | Tests + self-verify: stub-seam tests for duplicate claims, unknown outcomes, error paths; then build + run + curl verification per the task. | all of the above |

Capabilities the map lacks: none — every hero-flow step maps to an operation above.
Metered component `api-call` is out of scope (no usage-billing requirement in the task);
`CreateSubscription.Components` exists but is not used.

---

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim — each operation that takes input takes ONE
request record as its first parameter (an operation with no inputs takes none), built with
an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies,
taken from the path the map gives for THAT type, never from where a neighbouring type sits.
(Namespaces by content type, sdk-map.md: Models → `MaxioAdvancedBilling.Models`; Enums →
`MaxioAdvancedBilling.Models.Enums`; AnyOf unions → `MaxioAdvancedBilling.Models.AnyOf`;
Errors → `MaxioAdvancedBilling.Errors`; request records →
`MaxioAdvancedBilling.Requests.<Controller>`; `ApiException<T>`/`SdkException` family →
`MaxioAdvancedBilling.Core.Exceptions`; `ApiResult<T1,T2>` → `MaxioAdvancedBilling.Core.Models`;
client/options → `MaxioAdvancedBilling`.)

| Operation | Signature / request record | Body model + fields read | Response envelope + inner fields read | Error case · accessors · payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (doc: "Either the product family's id or its handle prefixed with `handle:`" → pass `handle:{Maxio:ProductFamilyHandle}`), `Page: int (=1)`, `PerPage: int (=20, max 200)`, `Filter: ListProductsFilter?`, `IncludeArchived: bool?`, `Include: ListProductsInclude?`, date params | none (GET `/product_families/{product_family_id}/products.json`) | `IReadOnlyList<ProductResponse>`; envelope `ProductResponse` → **required** `Product` (`product`); inner fields read: `Handle (handle)`, `Name (name)`, `Description (description)`, `PriceInCents (price_in_cents)`, `Interval (interval)`, `IntervalUnit (interval_unit)`, `TrialPriceInCents (trial_price_in_cents)`, `ArchivedAt (archived_at)`, `RequireCreditCard (require_credit_card)`, `Taxable (taxable)`, `DefaultProductPricePointId (default_product_price_point_id)` | Case A `ApiException<ListProductsForProductFamilyError>`; `TryGetString([NotNullWhen(true)] out string?)` [404] · `TryGetRawError` [fallback] | page-based; `page`/`per_page`; empty result set ends the walk (request-record docs) | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/ProductResponse.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Api/ProductFamilies.cs` |
| `client.Customers.ReadCustomerByReference` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `ReadCustomerByReferenceRequest`: `Reference: string, required`; query `reference` ← `Reference` | none (GET lookup; method doc: "Returns a customer by their unique reference ID. It will return a single match.") | `CustomerResponse`; envelope → **required** `Customer` (`customer`); inner fields read: `Id (id): int?`, `Reference (reference)`, `Email (email)`, `FirstName (first_name)`, `LastName (last_name)` | Case B `ApiException<RawError>` — 404 when no customer carries the reference (`StatusCode`, `ReadAsString()`) | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `client.Customers.CreateCustomer` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` | `CreateCustomerRequest` → **required** `Customer` (`customer`) of `CreateCustomer`; fields: `FirstName (first_name): string, required` · `LastName (last_name): string, required` · `Email (email): string, required` · `Reference (reference): string?` — method doc: reference "must be unique… you can only create one customer for a given reference value". Omitted (doc-unlinked optionals): address/phone/tax/locale/branding fields, `CcEmails`, `Organization` | `CustomerResponse` (same envelope as above) | Case A `ApiException<CreateCustomerError>`; `TryGetCustomerErrorResponseModel([NotNullWhen(true)] out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [fallback]. `CustomerErrorResponseModel.Errors` is `ErrorsCustomerErrorResponse?` (AnyOf): `TryGetCustomerError` → `CustomerError { Customer (customer): string? }` · `TryGetListOfString` → `IReadOnlyList<string>` · `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs`; `src/MaxioAdvancedBilling/Models/AnyOf/ErrorsCustomerErrorResponse.cs`; `src/MaxioAdvancedBilling/Models/CustomerError.cs` |
| `client.Subscriptions.CreateSubscription` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` | `CreateSubscriptionRequest` → **required** `Subscription` (`subscription`) of `CreateSubscription`; fields used: `ProductHandle (product_handle): string?` (doc: "Required, unless a `product_id` is given instead" — use handle; "product ID is not currently published") · `CustomerId (customer_id): int?` (doc: "Required, unless a `customer_reference` or a set of `customer_attributes` is given") · `Reference (reference): string?` (doc: "The reference value (provided by your app) for the subscription itself" — the reconciliation key, §5 row 5) · **`NextBillingAt (next_billing_at): DateTimeOffset?` — set to a FUTURE date (first billing scheduled one plan interval out). Member doc: "If you provide a next_billing_at timestamp that is in the future, no trial or initial charges will be applied when you create the subscription. In fact, no payment will be captured at all."** — REQUIRED in practice: live traffic showed the seeded plans carry an initial balance due at signup (422 "No payment method was on file…") despite the task's payment note; see §6.4 (corrected by live traffic). Omitted, doc-named: `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes`, `InitialBillingAt`/`DeferSignup` (import semantics), `CouponCode(s)`, `OfferId`, `Ref`, `Currency`, `CustomPrice`, `Metafields` | `SubscriptionResponse`; envelope → optional `Subscription` (`subscription`); inner fields read: `Id (id)`, `State (state)` (`SubscriptionState`), `Reference (reference)`, `ProductPriceInCents (product_price_in_cents)`, `CurrentBillingAmountInCents (current_billing_amount_in_cents)`, `CurrentPeriodStartedAt (current_period_started_at)`, `CurrentPeriodEndsAt (current_period_ends_at)` (next-billing-date read, §6), `NextAssessmentAt (next_assessment_at)`, `ActivatedAt (activated_at)`, nested `Product (product)` → `Name`, `Handle`, `PriceInCents`, nested `Customer (customer)` → `Id`, `Email` | Case A `ApiException<CreateSubscriptionError>`; `TryGetErrorListResponseModel([NotNullWhen(true)] out ErrorListResponseModel?)` [422] · `TryGetRawError` [fallback]. `ErrorListResponseModel`: **required** `Errors (errors): IReadOnlyList<string>`. Method doc notes a 3DS/SCA path returns 422 with an `action_link` — out of scope (plans need no payment method) | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |
| `client.Subscriptions.FindSubscription` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `FindSubscriptionRequest`: `Reference: string?` (member doc: "Subscription reference"); query `reference` (GET `/subscriptions/lookup.json`; method doc: "Finds a subscription by its reference.") | none | `SubscriptionResponse` (same envelope/fields as above) | Case A `ApiException<FindSubscriptionError>`; `TryGetNoContent([NotNullWhen(true)] out RawError?)` [404 — reference matches nothing] · `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |
| `client.Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · record `ListCustomerSubscriptionsRequest`: `CustomerId: int, required` ("The Chargify id of the customer") | none | `IReadOnlyList<SubscriptionResponse>` — same inner fields as above; app filters/maps for display | Case B `ApiException<RawError>` | none (no page params on the record; map default: one response) | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs` |

### Enum value tables actually needed

`SubscriptionState` — `OpenStringEnum<SubscriptionState>`, namespace
`MaxioAdvancedBilling.Models.Enums` (source: `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`;
open enum — resolve unknown wire values with `TryGetKnownValue` / `Match` `otherwise`):

| C# member | Wire value | | C# member | Wire value |
| --- | --- | --- | --- | --- |
| `Pending` | `pending` | | `Unpaid` | `unpaid` |
| `FailedToCreate` | `failed_to_create` | | `TrialEnded` | `trial_ended` |
| `Trialing` | `trialing` | | `OnHold` | `on_hold` |
| `Assessing` | `assessing` | | `AwaitingSignup` | `awaiting_signup` |
| `Active` | `active` | | | |
| `SoftFailure` | `soft_failure` | | | |
| `PastDue` | `past_due` | | | |
| `Suspended` | `suspended` | | | |
| `Canceled` | `canceled` | | | |
| `Expired` | `expired` | | | |
| `Paused` | `paused` | | | |

`IntervalUnit` (source: `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`): `Day` =
`day`, `Month` = `month`. (Plans are monthly; display maps `month` → "month".)

`CollectionMethod` (source: `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`):
`Automatic` = `automatic`, `Remittance` = `remittance`, `Prepaid` = `prepaid`,
`Invoice` = `invoice`. Not set by this integration (`CreateSubscription.PaymentCollectionMethod`
omitted — server default applies); table kept because the response model exposes it.

### Client construction / auth / server facts

- Only constructor: `MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)`
  (sdk-map.md); DI: `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)`
  (`src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` — member names to be confirmed
  against source at implementation per `dotnet-client-initialization`).
- Auth: HTTP Basic; "The `username` is a Maxio Chargify API key. The `password` is `x`."
  (sdk-map.md *Servers & auth*). So `BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey value>, Password = "x" }`.
  `BasicAuthCredentials` namespace `MaxioAdvancedBilling.Core.Authentication.Basic`.
- SDK credential env-var fallback exists (`MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME` /
  `..._PASSWORD`, README *Credentials from environment variables*) — **not used here**; the
  credential is supplied in code from the `Maxio:` section ("A value set in code always wins").
  A credential set but **blank** is treated as configured and sent as-is (README: "the SDK
  checks presence, never content") — hence the §5 row 1 fail-fast.
- Environments: `ServerEnvironment.Us` (default) / `ServerEnvironment.Eu`
  (`MaxioAdvancedBilling.Servers`). **No sandbox environment member exists** — the sandbox is
  a *site* on the `Production` group. Server groups: `Production`
  (`https://{site}.chargify.com` Us; `{site}` defaults to `"subdomain"`, override
  `options.Server.Production.Us.Site` or `options.Server.Production.Us.BaseUrl`) and `Ebb`
  (events base URL — **unused by this scope**). All in-scope operations run on `Production`.
  Test traffic is kept off live by pointing `Maxio:Subdomain` at the sandbox site, or by
  setting `Maxio:BaseUrl` verbatim as the `Production.Us.BaseUrl` override (§5 row 8).
- Retry defaults (sdk-map.md `RetryOptions`): `MaxRetries` 3, `Delay` 1 s, `BackoffFactor` 2,
  `MaxJitter` 500 ms, `StatusCodesToRetry` 408/425/429/500/502/503/504, `IdempotentMethods`
  `GET, HEAD, PUT, DELETE, OPTIONS` — POSTs (both writes in scope) are **not** retried by the
  SDK. `options.Timeout` is the per-attempt timeout (sdk-map.md).
- `Idempotency-Key` header: every non-GET call sends one, fresh `Guid.NewGuid()` per call
  (getting-started *Idempotency*) — deduplicates nothing; never cited as a key. Neither
  in-scope request record carries a key-shaped member; `CreateSubscription.Reference` is the
  app-supplied subscription reference and `FindSubscription` looks it up (§5 row 5).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `CreateSubscription.ProductHandle` must be a handle one of the configured family's products returned — the app offers only plans from `Maxio:ProductFamilyHandle` | `CreateSubscription` ← `ListProductsForProductFamily` | before `CreateSubscription` is called: the subscribe handler validates the requested plan handle against the plan-catalog service's family listing (the service reads and caches the set; validation member added in the subscribe endpoint handler) |
| `CreateSubscription.CustomerId` must be the id of the customer this application created/found for this user — the earlier call whose result the app stored | `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | before `CreateSubscription` is called: the ensure-customer service stores `Customer.Id` from the lookup/create result in the app store; the subscribe handler passes only that stored id (never a caller-supplied customer id) |
| `FindSubscription.Reference` must be the exact reference the app sent on the corresponding `CreateSubscription` (the earlier call whose result the app stored) | `FindSubscription` ← `CreateSubscription` | in the unknown-outcome `catch`: reconciliation re-reads with the same deterministic reference the write carried (§ UNKNOWN OUTCOMES) |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` (per user) | New EF `DbSet` on the app's own `CatalogContext` (`src/Infrastructure/Data/CatalogContext.cs`), entity carrying the deterministic customer reference as **primary key** (PK refused even by the in-memory provider; a unique index may not be — §6) | EF `SaveChanges` primary-key violation on the second caller's claim insert — the claim is written *before* the SDK call. Relational providers wrap it in `DbUpdateException`; the in-memory provider raises a raw `ArgumentException` from its key dictionary (verified by test) — the catch covers both | `catch (Exception ex) when (ex is DbUpdateException or ArgumentException)` around the claim insert, before `CreateCustomer`; on conflict, return the already-stored customer (re-read via `ReadCustomerByReference`) | `MaxioSubscriptionService.EnsureCustomerAsync` — claim write: `_db.MaxioCustomerClaims.Add(claim)` + `SaveChangesAsync`; conflict catch → `ChangeTracker.Clear()` + re-query + `ReadCustomerOrNullAsync` settle |
| `CreateSubscription` (per user + plan) | Same context, new EF `DbSet`, entity carrying the deterministic subscription reference as **primary key** | EF `SaveChanges` primary-key violation on the second caller's claim insert — claim written *before* the SDK call; `DbUpdateException` (relational) or raw `ArgumentException` (in-memory — verified by test) | `catch (Exception ex) when (ex is DbUpdateException or ArgumentException)` around the claim insert, before `CreateSubscription`; on conflict, return the stored subscription (re-read via `FindSubscription`). On provider refusal of the write (Case A 422 / Case B error), the claim row is deleted so a corrected retry can proceed | `MaxioSubscriptionService.SubscribeAsync` — claim write: `_db.MaxioSubscriptionClaims.Add(claim)` + `SaveChangesAsync`; conflict catch → `ResolveSubscriptionConflictAsync` (re-read via `FindSubscriptionByReferenceAsync`). Provider refusal → `ReleaseClaimAsync` in the `ApiException<CreateSubscriptionError>` / 4xx-`ResponseDeserializationException` / `AuthSchemeException` catches |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plan catalog) | `PerPage` max 200 (request-record docs); one call returns one page — no SDK paging helper (map default) | No total/count field on `IReadOnlyList<ProductResponse>`; per the request-record docs the walk ends on an empty result set — the plan-catalog service loops `Page = 1, 2, …` with `PerPage = 200` until a page returns fewer than `PerPage` items, and the endpoint returns the full aggregated list (callers never see a truncated page). The page cap (`MaxPlanPages = 50`) throws rather than truncating: a partial plan list is a wrong answer, never a silent one | `MaxioSubscriptionService.GetPlansAsync` — the `for (var page = 1; ; page++)` loop (`if (batch.Count < PlanPageSize) break;`, cap throw); the caller-facing member is `ListSubscriptionPlansEndpoint.HandleAsync` (returns the aggregated list) and `MaxioSubscriptionService.SubscribeAsync` (validates the requested handle against it) |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` (connection can fail after the provider may have created the customer) | `ReadCustomerByReference` | the deterministic `Reference` the write carried (`eshop-user-{userKey}` reference, §6.3) | `MaxioSubscriptionService.EnsureCustomerAsync` — catches `ResponseDeserializationException` (2xx), `SdkTimeoutException`, `SdkConnectionException` (and a 2xx body without an id) around `CreateCustomer` → `SettleUnknownCustomerAsync`: re-reads by the same reference (`ReadCustomerOrNullAsync`); found → settle the claim and return the id; lookup itself failed → retain the claim + 503 (a later attempt settles it via the conflict path); authoritative 404 → `ReleaseClaimAsync` + report failure — settled before the endpoint returns | `MaxioSubscriptionServiceTests.Subscribe_CustomerCreateConnectionFailure_SettlesByReRead` — stub HttpClient: fail the POST customers, serve the GET lookup; asserts the flow completes with the recovered customer id, the customer POST was sent exactly once, and the claim recorded it |
| `CreateSubscription` (connection can fail after the provider may have created it) | `FindSubscription` | the deterministic `Reference` the write carried (subscription reference, §6.3) | `MaxioSubscriptionService.SubscribeAsync` — catches `ResponseDeserializationException` (2xx), `SdkTimeoutException`, `SdkConnectionException` (and a 2xx empty body) around `CreateSubscription` → `SettleUnknownSubscriptionAsync`: re-reads by the same reference (`FindSubscriptionByReferenceAsync`); found → settle the claim + return; lookup failed → retain claim + 503; authoritative 404 → release claim + report failure — settled before the endpoint returns | `MaxioSubscriptionServiceTests.Subscribe_ConnectionFailureAfterPossibleCreate_SettlesByReRead` (fails the POST, serves the lookup; asserts the subscription is returned once and the POST sent exactly once), plus `_RetainsClaimAndReportsUnknown` (lookup also fails → claim retained, 503) and `_ReReadNotFound_ReleasesClaimAndReportsFailure` (authoritative 404 → claim released) |

---

## 3. Trap notes

- Step 1 — which Basic credential each scheme takes, the options property it goes on, the env
  variable that fills it when unset, and the startup check that must fail fast on a missing or
  blank secret: **MUST load dotnet-authentication**.
- Step 1 — HttpClient ownership and lifetime, options construction, and DI registration in
  ASP.NET Core: **MUST load dotnet-client-initialization**.
- Step 1 — what `Timeout` actually bounds, what bounds a whole call, which verbs retry under
  which conditions, and base-URL/server selection: **MUST load dotnet-configuration-resilience**.
- Step 2 — the page-loop posture for a page-based list with no SDK paging helper:
  **MUST load dotnet-configuration-resilience**.
- Steps 2–5 — first call to any operation: locating the owning controller, the per-operation
  request record, the `requestOptions`/`cancellationToken` arguments and cancellation:
  **MUST load dotnet-calling-endpoints**.
- Steps 2–5 — wire names vs C# names, `required` flags and nullability, open enums (not C#
  enums), the AnyOf union on the 422 customer-error payload, extension-data bags:
  **MUST load dotnet-models**.
- Steps 2–6 — any `try/catch` around a call: which exception types reach the catch, the
  `SdkException` family, Case A vs B mechanics, reading status and bodies:
  **MUST load dotnet-error-handling**.
- Step 7 — stubbing the SDK seam, faking the clock, asserting the outgoing request:
  **MUST load dotnet-testing**.

---

## 4. REQUIRED READING (load all before implementation starts; plugin-qualified names)

- `maxio-advanced-billing:dotnet-client-initialization` — step 1: client construction, options, DI registration.
- `maxio-advanced-billing:dotnet-authentication` — step 1: BasicAuth credential wiring and fail-fast.
- `maxio-advanced-billing:dotnet-configuration-resilience` — step 1: retries, timeouts, base-URL/server selection; step 2: pagination loop.
- `maxio-advanced-billing:dotnet-calling-endpoints` — steps 2–5: calling each operation.
- `maxio-advanced-billing:dotnet-models` — steps 2–5: request/response shapes, enums, unions.
- `maxio-advanced-billing:dotnet-error-handling` — steps 2–6: every catch ladder.
- `maxio-advanced-billing:dotnet-testing` — step 7: stub seam and tests.

Always: a body that does not match its declared type — a drifted or malformed **2xx** response
(a missing `required` member) or a **non-2xx** body that does not match its operation's
generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an
`ApiException` that keeps the HTTP status and names the target type but is **not** an
`ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape,
so it must also catch `ResponseDeserializationException` (or `ApiException`).

---

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials are bound by the app from `IConfiguration` section `Maxio:` (`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`) into an app options class; the SDK's own env-var fallback (`MAXIO_ADVANCED_BILLING_BASIC_AUTH_*`) is not used — `BasicAuth` is set in code from `Maxio:ApiKey` (username) and the constant `"x"` (password, per sdk-map *Servers & auth*). The host refuses to start (startup validation in the DI registration / a check at composition root) when `Maxio:ApiKey`, `Maxio:Subdomain` or `Maxio:ProductFamilyHandle` is missing, blank or whitespace — because a blank credential "is treated as configured and sent as-is: the SDK checks presence, never content" (README), so only an explicit check prevents a production `AuthSchemeException`/401 on first call. |
| 2 | Secret sourcing & rotation | The API key comes from env var `MAXIO_API_KEY`, loaded by the implementer into .NET user-secrets (dev) / environment or secret store (deploy) and bound as `Maxio:ApiKey`; no value ever enters a repo file (task constraint). The DI registration builds the options object once, when the singleton client is first resolved, so a rotated key does not take effect until process restart — acceptable for this scope; if hot rotation is ever required, switch to `options.BasicAuthProvider` (README *Credentials, tokens and 401s*: a provider is asked on every request, and a 401 with a provider re-asks on the next call). **Settled:** implemented as described — `Dependencies.ConfigureMaxioServices` binds the section once at registration and captures the validated values in the client-options closure; `BasicAuthProvider` not adopted (static per-deployment key). Secret scan at handover: the API-key value occurs 0 times in repository files. |
| 3 | Total timeout budget | `options.Timeout` is the **per-attempt** timeout (sdk-map.md); the SDK's retry loop bounds a whole call. Decision: set `options.Timeout = TimeSpan.FromSeconds(30)` explicitly. Worst case a caller waits: for a retried GET, up to `MaxRetries + 1 = 4` attempts × 30 s plus backoff (1 s, 2 s, 4 s ± 500 ms jitter) ≈ ~127 s; for a POST (not retried — §5 row 4), one 30 s attempt. End-to-end ceiling is additionally bounded by the endpoint's `CancellationToken` (request abort). Exact retry-loop accounting: `dotnet-configuration-resilience` (trap note §3). **Settled:** implemented — `clientOptions.Timeout = TimeSpan.FromSeconds(30)` in `Dependencies.ConfigureMaxioServices`; writes additionally capped at a single attempt (`MaxRetries = 0` per call, row 4); no separate budget CTS — the ceilings above plus request abort are the decision. |
| 4 | Write-retry ownership | **Corrected against `dotnet-configuration-resilience` during implementation:** the SDK resends a POST on `408, 425, 429, 503` (retried on every method) but never on 500/transport failures/timeouts (those gate on `IdempotentMethods`). Decision implemented: both writes carry `RequestOptions { MaxRetries = 0 }` per call (`MaxioSubscriptionService.NoRetryWrites`) — the SDK never resends them at all; no application-level retry is added (a resend could double-create); ambiguity is settled by reconciliation (§ UNKNOWN OUTCOMES), never by retry. Verified: exactly-once POST asserted in the unknown-outcome tests and in live wire logs. GETs (reads and reconciliation re-reads) keep the SDK's default retries — safe, they are reads (the retry behavior on the reconciliation GET was observed in tests and scripted accordingly). |
| 5 | Idempotency & ambiguous writes | `CreateCustomer`: real key = the `Reference` member of its request (provider-enforced uniqueness: "you can only create one customer for a given reference value", `Api/Customers.cs`); the app's claim store precedes the call, and the provider uniqueness is the cross-process backstop. `CreateSubscription`: **no idempotency-key member exists** on `CreateSubscriptionOperationRequest`/`CreateSubscription` (no key-shaped member in the declaring files); `Reference` is the app-supplied subscription reference that `FindSubscription` looks up — reconciliation path: deterministic reference + `FindSubscription` re-read (§ UNKNOWN OUTCOMES). The injected `Idempotency-Key` header (fresh Guid per call) is not a key and is not cited as one. |
| 6 | Observability | **Implemented — mechanism corrected during implementation:** per-attempt logging is `MaxioRequestLoggingHandler` (a `DelegatingHandler` chained onto the SDK's named client via `.AddHttpMessageHandler<…>()` in `Dependencies.ConfigureMaxioServices`), not an `SdkHook.OnResponse`: the `AddMaxioAdvancedBillingClient` configure callback runs once at first resolution with no access to container services, so a hook cannot hold an injected `ILogger`. The handler runs once per attempt, logging `{Method} {path} → {status} ({ms})` at Information and response headers at Debug — where any provider request-id echo is captured (whether Maxio returns a specific correlation header is `UNVERIFIED`; the handler records whatever arrives). Query strings are stripped and no request headers/bodies are logged. The SDK's built-in logger is also active (`AddMaxioAdvancedBillingClient` fills `LoggerFactory` from the container). App logs: Information — settlements/reconciliation outcomes (ids and references — never bodies); Warning — handled provider refusals (status + payload via the typed accessors: `ErrorListResponseModel.Errors`, `ErrorsCustomerErrorResponse` arms, `RawError.ReadAsString()`); Error — unknown outcomes that stayed unknown and page-cap exhaustion. |
| 7 | Sensitive data | Yes — the scope carries customer PII: `CreateCustomer` takes `FirstName/LastName/Email` (and optional address/phone fields, omitted here); subscription responses carry customer email/name. Decisions: `LogRequestBody` stays **off**; `LoggerFactory` is assigned explicitly — `AddMaxioAdvancedBillingClient` "always supplies the container's" (README), and app logs never echo request bodies on these paths; no form bodies exist in scope (all writes are JSON), so the form deny-list is N/A; `MAXIO_ADVANCED_BILLING_LOG=trace` must not be set on builds carrying these fields (it forces body logging with no code change). |
| 8 | Environment selection | Server groups from sdk-map *Servers & auth*: `Production` (used by every in-scope operation) and `Ebb` (events base URL — untouched by this scope). Environments: `ServerEnvironment.Us` (set explicitly) and `.Eu` (not used). **The SDK declares no sandbox environment** — sandbox-ness is a property of the *site*, not the SDK. Deployment rule: development/target deployments set `Maxio:Subdomain` to the sandbox site subdomain (resolved from `MAXIO_SITE_SUBDOMAIN`; the seeded demo site), so base URL derives as `https://{site}.chargify.com`; when `Maxio:BaseUrl` is set it is used verbatim as `options.Server.Production.Us.BaseUrl`, which is the explicit lever that keeps test traffic off the live system and allows pointing at any site/catalog. No deployment in this scope uses `Ebb` or `Eu`. |
| 9 | Duplicate prevention under concurrency | Two caller-triggerable writes, both with rows in **DUPLICATE CLAIMS**: `CreateCustomer` and `CreateSubscription`. The claim store is the codebase's own EF Core store — a new `DbSet` on `src/Infrastructure/Data/CatalogContext.cs` with the deterministic reference as **primary key** (PK is refused even by the in-memory provider used in this environment; a unique index may not be — task caveat). Order per row: claim insert → SDK call → record result; claim deleted when the provider refuses the call. Cross-restart/cross-process gap (in-memory DB loses claims on restart) is covered by provider-side reconciliation: customer reference uniqueness + `ReadCustomerByReference`, subscription reference + `FindSubscription` — see §6. **Settled:** implemented — entities `MaxioCustomerClaim` / `MaxioSubscriptionClaim` (`src/ApplicationCore/Entities/SubscriptionBilling/`), `DbSet`s on `CatalogContext`, configurations `src/Infrastructure/Data/Config/MaxioCustomerClaimConfiguration.cs` / `MaxioSubscriptionClaimConfiguration.cs` (PK = `Reference`, max lengths, `UserName` index). Provider behavior verified by test: the in-memory store refuses the second claim with a raw `ArgumentException` (relational providers wrap it in `DbUpdateException`) — the catch filter covers both. Cross-restart reconciliation verified live: after an in-memory restart, the customer created in a prior run was found by reference (zero duplicate `POST customers`) and the settled subscription re-read by `FindSubscription` (zero duplicate `POST subscriptions`). |
| 10 | Partial results | One paged read: `ListProductsForProductFamily` (`PerPage` capped at 200). The response type `IReadOnlyList<ProductResponse>` carries no total/count field, and a log line is not legal here — so the plan-catalog service walks pages itself (loop until a page returns fewer than `PerPage` items; request-record docs: "If there are no results to return, then an empty result set will be returned") and the endpoint's DTO list is the full aggregated set; no caller-visible truncation exists because truncation never reaches a caller. |
| 11 | Unknown outcomes | Two writes: `CreateCustomer` and `CreateSubscription`. Both settle inside their own failing `catch`, before returning: re-read by the reference the write carried (`ReadCustomerByReference` / `FindSubscription`); found → record success (store id, return the subscription/customer); 404 → report genuine failure and release the claim. Rows and tests in **UNKNOWN OUTCOMES**. Neither write leaves the caller to retry blindly, and no failure is reported where the provider may have acted without a settlement. |

---

## 6. Assumptions & Blockers

1. **"Plans" are Products of the product family.** The map has no "plan" concept; the task's
   seeded "Pro Plan/Basic Plan" live in the product family configured via `Maxio:ProductFamilyHandle`, `ListProductsForProductFamily`
   returns the family's `ProductResponse`s, and `CreateSubscription` subscribes by
   `product_handle`. The mapping plan↔Product is therefore the integration's reading of the
   task against the map (no map page calls a product a "plan"; the operations themselves are
   fully grounded above) — **decided and implemented at implementation time**, see §7.
2. **Next-billing-date field — SETTLED at implementation.** The generated `Subscription`
   response model declares **no** `next_billing_at` member (verified against
   `src/MaxioAdvancedBilling/Models/Subscription.cs`). Implemented member:
   `MaxioSubscriptionService.ResolveNextBillingDate` — it first inspects the
   `AdditionalProperties` extension-data bag for the `next_billing_at` wire key (string →
   `DateTimeOffset` parse, unreadable values fall through), then defaults to
   `CurrentPeriodEndsAt` (end of the current period = next renewal). Live traffic: the
   subscribe response reported the scheduled first-billing date correctly (+1 month from
   activation, equal to both the sent `next_billing_at` and the provider's
   `current_period_ends_at` for this catalog), so the confirmation the task requires is
   delivered either way; which branch the wire exercised is not distinguishable from one
   response and does not change the value reported.
3. **Deterministic references — SETTLED at implementation** (app-invented formats; the map
   documents only that references are app-supplied strings):
   `MaxioSubscriptionService.BuildCustomerReference` / `BuildSubscriptionReference` produce
   `eshop-user-{userKey}` and `eshop-{userKey}-{sanitizedHandle}`, where
   `userKey = SanitizeForReference(username) + "-" + SHA256(username)[0..10]`
   (`UserKey`) and `SanitizeForReference` lowercases, keeps `[a-z0-9._-]` (everything else →
   `-`), caps at 32 chars and trims. The hash fragment makes the key collision-resistant
   across usernames that sanitize alike (e.g. differing only in `@` vs `-`). Live-verified:
   `eshop-demouser-…-eshop-pro` was accepted by the provider as customer and subscription
   reference, and `FindSubscription`/`ReadCustomerByReference` reconciliation re-reads by the
   exact same values. Whether `/subscriptions/lookup.json` errors or picks one on duplicate
   references remains `UNVERIFIED` and moot: the claim store's PK prevents duplicates from
   ever being created.
4. **Subscribe without payment capture — CORRECTED BY LIVE TRAFFIC.** The task's note said the
   seeded plans require no payment method, but the first live run returned
   `422 "No payment method was on file for the $299.00 balance"`: the plans carry an initial
   balance due at signup, and per the `CreateSubscription` method doc "if the card cannot be
   successfully charged, the subscription will not be created." The mechanism grounded in the
   `NextBillingAt` member doc settles it: "If you provide a next_billing_at timestamp that is
   in the future, no trial or initial charges will be applied when you create the subscription.
   In fact, no payment will be captured at all." Implementation: `SubscribeAsync` schedules the
   first billing one plan interval out (interval/interval-unit from the validated family
   listing; defaults to one month) via `CreateSubscription.NextBillingAt`. Live-verified:
   subscriptions were created `active` with no card capture, and the double-click returned the
   same subscription. A future catalog whose plan genuinely requires a card at signup still
   surfaces the provider's 422 (`ErrorListResponseModel.Errors`) through the endpoint's error
   ladder — demonstrated live against the seeded `gold-test-plan`
   (`requireCreditCard: true`).
5. **Claim store vs in-memory database.** The repo's default EF configuration in this
   environment is the in-memory provider (`UseOnlyInMemoryDatabase=true`), which loses all data
   on restart — claims do not survive a restart there. This is not a Blocker: the same
   `CatalogContext` runs on SQL Server in a real deployment (claims persist), and within a
   single run the in-memory store enforces the PK refusals the DUPLICATE CLAIMS rows rely on;
   across restarts the provider-side references (§5 rows 5, 9, 11) reconcile. The task itself
   acknowledges the mapping "only survives within a single run" — the design treats Maxio as
   the system of record and the local store as a cache-with-claims, never the reverse.
6. **Identity source — CORRECTED at implementation.** The planning text assumed a JWT `sub`
   claim, but `IdentityTokenClaimService` (the app's token issuer) issues only
   `ClaimTypes.Name` (the username; on the wire as `unique_name`) plus role claims — there is
   no `sub` claim. The caller's identity is therefore the **username**:
   `PublicApi/SubscriptionEndpoints/CurrentUser.GetName` resolves it from the principal
   (trying `ClaimTypes.Name`, `unique_name`, `name`, then `Identity.Name`), and each endpoint's
   route lambda assigns it server-side; any `userName` in a request body is discarded (verified
   live — a spoofed body identity returned the caller's own subscription). Maxio customer
   records are keyed by the app-chosen reference (§6.3), not by any Maxio-side identity.
   Assumption kept: one Maxio customer per eShopOnWeb username, for life.
7. **No Blockers.** Every operation the plan calls exists with the signatures in §2; nothing
   in the map suggests the provider rejects a call the plan makes against the seeded catalog.

---

## 7. Source labels

Every **source** cell in §2 is one of:

- a map page (`map/operations/<Controller>.md`) or a map-named file under the SDK root
  (`src/MaxioAdvancedBilling/...`, `README.md`, `sdk-map.md`) it was read from — plugin-relative
  paths; a later lookup is one targeted open.
- `UNVERIFIED` — only live traffic can settle it: §6 item 2 (wire `next_billing_at` key in
  `AdditionalProperties`), §6 item 3 (duplicate-reference lookup behaviour), §5 row 6 (whether
  a provider request-id header is returned — the hook captures whatever headers arrive).
- `YOUR CALL — not in the map` — **all settled in place at implementation (Step 3.5/3.6):**
  §6 item 1 (plan↔Product reading — implemented: `GET /api/subscription-plans` lists the family's
  products as plans via `SubscriptionPlanInfo`/`SubscriptionPlanDto`; `SubscribeAsync` validates
  the requested handle against that listing before any write), §6 item 3 (reference formats —
  `BuildCustomerReference`/`BuildSubscriptionReference`/`UserKey`/`SanitizeForReference`),
  §5 row 2 (rotation posture — static key captured at registration; restart to rotate),
  §5 row 3 (30 s per-attempt timeout — `ConfigureMaxioServices`; single-attempt writes),
  §5 row 9 / DUPLICATE CLAIMS (claim entities + PK — `MaxioCustomerClaim`/`MaxioSubscriptionClaim`
  on `CatalogContext`), §1 step ordering (claim insert → SDK call → record, implemented in
  `EnsureCustomerAsync`/`SubscribeAsync` as sequenced). All `TBD` cells in DUPLICATE CLAIMS /
  PAGED READS / UNKNOWN OUTCOMES have been replaced with the implementing members and their tests.