# maxio-advanced-billing-plan.md — eShopOnWeb Subscribe (Maxio Advanced Billing)

Capability: logged-in shopper browses plans under the configured product family (`Maxio:ProductFamilyHandle`), subscribes to one,
sees it in their account. Additive parallel capability — does not touch Catalog/Basket/Order.
Endpoints on `src/PublicApi` (JWT): `GET /api/subscription-plans`, `POST /api/subscriptions`,
`GET /api/my-subscriptions`. All SDK paths below are relative to the SDK root
`sdk/dotnet/` (plugin-relative; map = `sdk-map.md` + `map/operations/` there).

Repo conventions surveyed (exemplars to imitate, no code yet):
- Endpoint style: `MinimalApi.Endpoint` `IEndpoint<IResult, TRequest, TDependency>` classes, one folder per
  capability, `MapGet/MapPost("api/...")` + `.Produces<TResponse>()` + `.WithTags(...)`; exemplar
  `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs` (GET) and
  `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (POST, `[Authorize]`).
- Request/response types: `BaseRequest`/`BaseResponse` + `CorrelationId()` (`src/PublicApi/BaseMessage.cs`).
- Errors: `src/PublicApi/Middleware/ExceptionMiddleware.cs` maps `DuplicateException` → 409, else 500.
- Persistence: EF Core only — `CatalogContext` (`src/Infrastructure/Data/CatalogContext.cs`), entity
  configs `IEntityTypeConfiguration<T>` in `src/Infrastructure/Data/Config/` (exemplar
  `CatalogBrandConfiguration.cs`), repositories via `IRepository<T>`/`EfRepository<T>`
  (`src/Infrastructure/Data/EfRepository.cs`); `UseOnlyInMemoryDatabase` switches both contexts to the
  EF InMemory provider (`src/Infrastructure/Dependencies.cs`). PublicApi has no persistence layer of its
  own — it consumes Infrastructure.
- Identity: the JWT this repo issues carries `ClaimTypes.Name` = username + roles
  (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`; test tokens likewise
  `tests/PublicApiIntegrationTests/ApiTokenHelper.cs`). No `NameIdentifier` claim exists. The Web app keys
  users by `User.Identity.Name` (`src/Web/Controllers/OrderController.cs`). PublicApi has no existing
  claim→user mapping — this plan creates one (settled in §6.1).

## 1. Scope & sequence

1. **SDK reference + options + DI + fail-fast** — `dotnet add src/PublicApi/PublicApi.csproj reference
   <plugin>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`; bind `Maxio:` section
   (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, optional `BaseUrl`); register via
   `services.AddMaxioAdvancedBillingClient(...)`; startup validation refuses blank `Maxio:ApiKey`,
   `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`. No SDK operation.
2. **Claim store** — new entity `MaxioSubscriptionClaim` (string PK = eShopOnWeb username; fields:
   `SubscriptionReference` (our Guid), `CustomerId` (int?), `SubscriptionId` (int?)) in
   `src/ApplicationCore/Entities/` + `DbSet` on `CatalogContext` + `IEntityTypeConfiguration` in
   `src/Infrastructure/Data/Config/`; consumed through `IRepository<MaxioSubscriptionClaim>`. No SDK
   operation.
3. **GET /api/subscription-plans** — `ProductFamilies.ListProductsForProductFamily`
   (`ProductFamilyId = "handle:" + Maxio:ProductFamilyHandle`, `IncludeArchived = false`, paged loop).
4. **GET /api/my-subscriptions** — `Customers.ReadCustomerByReference` (username) → 404 = empty list;
   else `Customers.ListCustomerSubscriptions`.
5. **POST /api/subscriptions** — claim insert → plan-handle invariant check (re-read step 3's operation)
   → ensure customer (`ReadCustomerByReference` → `CreateCustomer` if absent) →
   `Subscriptions.CreateSubscription` (`Reference` = claim's `SubscriptionReference`) → record ids on the
   claim → DTO. Ambiguous-failure reconciliation via `Subscriptions.FindSubscription`.
6. **Error boundary + tests** — catch ladder per §2/§4; integration tests in
   `tests/PublicApiIntegrationTests` using `ApiTokenHelper`-style tokens; stub seam per
   `dotnet-testing`.

## 2. CONTRACT SHEET

> ⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as
> its first parameter (an operation with no inputs takes none), built with an object initializer whose
> property names are the record's own, never flat arguments.
>
> ⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the
> path the map gives for THAT type, never from where a neighbouring type sits.

| Controller · method | Signature | Request record + members | Body model + fields | Response envelope + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` → `IReadOnlyList<ProductResponse>` | `ListProductsForProductFamilyRequest` (`MaxioAdvancedBilling.Requests.ProductFamilies`): `ProductFamilyId: string, required` — "Either the product family's id or its handle prefixed with `handle:`"; `Page: int = 1` (min 1); `PerPage: int = 20` (max 200, clamped); `DateField: BasicDateField?`; `Filter: ListProductsFilter?`; `StartDate/EndDate/StartDatetime/EndDatetime: DateTimeOffset?`; `IncludeArchived: bool?`; `Include: ListProductsInclude?` (only value: `prepaid_product_price_point` — left out) | none (GET) | `ProductResponse` per item; envelope field `product` → **required** `Product` (`MaxioAdvancedBilling.Models`). Fields read: `Id (id): int?`, `Name (name): string?`, `Handle (handle): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `InitialChargeInCents (initial_charge_in_cents): long?`, `TrialPriceInCents/TrialInterval/TrialIntervalUnit`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `Taxable (taxable): bool?`, `ProductFamily (product_family): ProductFamily?` (`Id`, `Handle`), `ProductPricePointId/Handle`, `DefaultProductPricePointId` | **Case A** `ApiException<ListProductsForProductFamilyError>` (`MaxioAdvancedBilling.Errors`): `TryGetString(out string?)` [404] · `TryGetRawError` fallback | page-based: `Page`/`PerPage` params, no SDK helper — loop yourself until a short/empty page; cap in §PAGED READS | map `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/MaxioAdvancedBilling/Models/ProductResponse.cs`; `src/MaxioAdvancedBilling/Models/Product.cs`; `src/MaxioAdvancedBilling/Api/ProductFamilies.cs` (route `/product_families/{product_family_id}/products.json`, Production group) |
| `client.Customers.ReadCustomerByReference` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? = null, CancellationToken = default)` → `CustomerResponse` | `ReadCustomerByReferenceRequest` (`MaxioAdvancedBilling.Requests.Customers`): `Reference: string, required` | none (GET; sent as query `reference`) | `CustomerResponse`; envelope `customer` → **required** `Customer` (`MaxioAdvancedBilling.Models`). Fields read: `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?`, `FirstName/LastName` | **Case B** `ApiException<RawError>` (`MaxioAdvancedBilling.Core.ErrorResponse`): `StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`. Not-found status NOT declared by map — treat only `StatusCode == 404` as "absent", any other error status as unknown/failure — **UNVERIFIED** (live traffic) | none | map `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` (route `/customers/lookup.json`; remarks: "Returns a customer by their unique reference ID. It will return a single match.") |
| `client.Customers.CreateCustomer` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? = null, CancellationToken = default)` → `CustomerResponse` | `CreateCustomerOperationRequest` (`MaxioAdvancedBilling.Requests.Customers`): `Body: CreateCustomerRequest?` — record marks **nothing** required, so `required?` selects nothing; the body is what the endpoint's prose ties to acceptance and we always set it | `CreateCustomerRequest` (`MaxioAdvancedBilling.Models`): `Customer ("customer"): CreateCustomer, required`. `CreateCustomer`: `FirstName (first_name): string, required` · `LastName (last_name): string, required` · `Email (email): string, required` · `Reference (reference): string?` — optional on the model but **we always send it** (= username): remarks: "The only validation restriction is that you can only create one customer for a given reference value. If provided, the `reference` value must be unique." Left out (doc-named, optional): `cc_emails, organization, address, address_2, city, state, zip, country, phone, locale, vat_number, entity_identifier_kind/value, vat_country, tax_exempt*, parent_id, salesforce_id, branding_theme_id, surcharging` — no payment/billing data needed (plans require no card) | `CustomerResponse` — envelope `customer` → required `Customer` (fields as above; `Id` is the Maxio customer id to store) | **Case A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] — payload `CustomerErrorResponseModel.Errors ("errors"): ErrorsCustomerErrorResponse?` (AnyOf union, `MaxioAdvancedBilling.Models.AnyOf`): `TryGetCustomerError(out CustomerError?)` · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` · `TryGetRawError` fallback | none | map `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs`; `src/MaxioAdvancedBilling/Models/AnyOf/ErrorsCustomerErrorResponse.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` (remarks) |
| `client.Subscriptions.CreateSubscription` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? = null, CancellationToken = default)` → `SubscriptionResponse` | `CreateSubscriptionOperationRequest` (`MaxioAdvancedBilling.Requests.Subscriptions`): `Body: CreateSubscriptionRequest?` — record marks **nothing** required; we always set it | `CreateSubscriptionRequest`: `Subscription ("subscription"): CreateSubscription, required`. `CreateSubscription` (`MaxioAdvancedBilling.Models`) — fields we send: `ProductHandle (product_handle): string?` — "Required, unless a `product_id` is given instead" (we send handle) · `CustomerId (customer_id): int?` — "Required, unless a `customer_reference` or a set of `customer_attributes` is given" (we send the ensured customer's id) · `Reference (reference): string?` — "The reference value (provided by your app) for the subscription itself" (we send the claim's Guid — reconciliation key) · `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` — **we send `CollectionMethod.Invoice`** — live-verified 2026-12-22: the sandbox site rejects the default automatic-collection flow for these plans with 422 "No payment method was on file for the $299.00 balance" despite both plans carrying `require_credit_card: false`; with invoice collection the subscription is created **active with no card on file** (probe + live endpoint run), honoring the task's no-card-capture guarantee. Left out (doc-named, optional): `product_id, product_price_point_handle/id, custom_price, coupon_code(s), receives_invoice_emails, net_terms, customer_reference, customer_attributes, payment_profile_id, payment_profile_attributes, credit_card_attributes, bank_account_attributes, components, calendar_billing*, metafields, group, ref, expires_at, next_billing_at, initial_billing_at, defer_signup, agreement_*` etc. | `SubscriptionResponse`; envelope `subscription` → **nullable** `Subscription?` (`MaxioAdvancedBilling.Models`) — null-check before reading. Fields read: `Id (id): int?`, `State (state): SubscriptionState?`, `Reference (reference): string?`, `CreatedAt (created_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `ProductPriceInCents (product_price_in_cents): long?`, `Product (product): Product?`, `Customer (customer): Customer?`. **`next_billing_at`: no typed property exists on `Subscription`** — it can only arrive via `[JsonExtensionData] AdditionalProperties`; whether the server sends it is **UNVERIFIED** (live traffic): read `AdditionalProperties["next_billing_at"]` defensively, report null when absent. Live observation 2026-12-22 (create + list responses): the sandbox did **not** send `next_billing_at` — the field is reported null and `CurrentPeriodEndsAt` carries the declared period-end fact to the caller | **Case A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] — payload `ErrorListResponseModel.Errors ("errors"): IReadOnlyList<string>, required` · `TryGetRawError` fallback | none | map `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`; `src/MaxioAdvancedBilling/Models/Subscription.cs`; `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs` (remarks: product/customer identification, payment-info dependence, 3DS 422 flow) |
| `client.Subscriptions.FindSubscription` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? = null, CancellationToken = default)` → `SubscriptionResponse` | `FindSubscriptionRequest` (`MaxioAdvancedBilling.Requests.Subscriptions`): `Reference: string?` — optional member, we always set it (query `reference`) | none (GET) | `SubscriptionResponse` — same envelope/fields as CreateSubscription | **Case A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` fallback | none | map `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Errors/FindSubscriptionError.cs` (404 → `AsNoContent`); `src/MaxioAdvancedBilling/Api/Subscriptions.cs` (remarks: "Finds a subscription by its reference.") |
| `client.Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? = null, CancellationToken = default)` → `IReadOnlyList<SubscriptionResponse>` | `ListCustomerSubscriptionsRequest` (`MaxioAdvancedBilling.Requests.Customers`): `CustomerId: int, required` | none (GET) | `SubscriptionResponse` per item — same envelope/fields as above (state, product, price, created_at; `next_billing_at` via `AdditionalProperties`, UNVERIFIED) | **Case B** `ApiException<RawError>` | none — request record carries no page params; route `/customers/{customer_id}/subscriptions.json` ("Lists all subscriptions that belong to a customer.") | map `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs` |

Out of scope (deliberately): `ListProducts` (site-wide; the family-scoped op above is the correct list),
`ListSubscriptions`/`ReadSubscription` (per-customer list + create-response suffice for the hero flow),
`ProductPricePoints`/`Components` (single default price per plan; metered component not part of Subscribe),
`SubscriptionStatus`, coupons, payment profiles, webhooks.

### Enum value tables needed

`SubscriptionState` — open string enum (`MaxioAdvancedBilling.Models.Enums`; source
`src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`); static members, resolve raw via
`TryGetKnownValue`, branch via `Match(..., otherwise)`:
`Pending ("pending")` · `FailedToCreate ("failed_to_create")` · `Trialing ("trialing")` ·
`Assessing ("assessing")` · `Active ("active")` · `SoftFailure ("soft_failure")` ·
`PastDue ("past_due")` · `Suspended ("suspended")` · `Canceled ("canceled")` · `Expired ("expired")` ·
`Paused ("paused")` · `Unpaid ("unpaid")` · `TrialEnded ("trial_ended")` · `OnHold ("on_hold")` ·
`AwaitingSignup ("awaiting_signup")`. Docs: `pending`/`assessing` are transient internal states — do not
base access decisions on them.

`IntervalUnit` — `Day ("day")` · `Month ("month")` + `otherwise` arm
(`src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs`). Used only to render plan price ("/mo" vs "/day").

### Client construction / auth / server-node facts

- Client: `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`;
  every API group is a property. DI: `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)`
  registers a **singleton** over its own named `IHttpClientFactory` client whose `HttpClient.Timeout` is
  `Timeout.InfiniteTimeSpan` — `options.Timeout` is the only bound (README, plugin SDK root).
- Auth: HTTP Basic. `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio API key>, Password = "x" }`
  — `BasicAuthCredentials` is `MaxioAdvancedBilling.Core.Authentication.Basic`; the username is the
  Maxio Chargify API key, the password is literally `x` (sdk-map *Servers & auth*). App binds
  `Username` from `Maxio:ApiKey` (fed by `MAXIO_API_KEY` via user-secrets). A credential option left `null`
  falls back to `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME/_PASSWORD` env vars (README) — we set it in
  code, which always wins.
- Environments: `options.Environment` — `ServerEnvironment.Us` (default) / `Eu`
  (`MaxioAdvancedBilling.Servers`). All six in-scope operations are on server group **`Production`**
  (no block carries a Server group bullet; `Api/*.cs` shows `_server.Production(...)` everywhere in scope).
  Us base URL template `https://{site}.chargify.com`, `{site}` defaults to `"subdomain"` — override
  `options.Server.Production.Us.Site` from `Maxio:Subdomain`; `Maxio:BaseUrl` (optional) overrides
  `options.Server.Production.Us.BaseUrl` verbatim (`ServerOptions`/`ProductionOptions`,
  `src/MaxioAdvancedBilling/ServerOptions.cs`, `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs`).
  `Ebb` group untouched by this scope.
- Retries (defaults, `RetryOptions`, `MaxioAdvancedBilling.Core.Configuration`): retry statuses
  408/425/429/500/502/503/504; `IdempotentMethods` = GET, HEAD, PUT, DELETE, OPTIONS — **POST is not
  retried**; `MaxRetries` 3, `Delay` 1 s, `BackoffFactor` 2, `MaxJitter` 500 ms. `options.Timeout`
  (default 100 s per README) bounds **each attempt**.
- Idempotency: every non-GET call sends an `Idempotency-Key` header whose value is a fresh
  `Guid.NewGuid()` per call (observed in `src/MaxioAdvancedBilling/Api/Products.cs`; the getting-started
  skill states it deduplicates nothing) — **not** a key. Neither `CreateCustomerOperationRequest` nor
  `CreateSubscriptionOperationRequest` carries a key-shaped member (each has only `Body`).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller supplies to subscribe must be a product **offered under the configured family**: `CreateSubscription.ProductHandle` (or a `product_id` alternative) must equal the `Handle` (or `Id`) of a non-archived `Product` returned by `ListProductsForProductFamily` for `Maxio:ProductFamilyHandle`. The legal set is defined by that list call — `ReadProductByHandle` alone would prove existence at the provider, not that this app offers the plan. | `Subscriptions.CreateSubscription` ← `ProductFamilies.ListProductsForProductFamily` | POST `/api/subscriptions` handler: before claiming and before `CreateSubscription`, it lists the family's products (same call as GET `/api/subscription-plans`) and rejects a handle/id not present or archived with 400. The app never reads this set without checking — the check is the first SDK call in the handler. |
| The customer the subscription is created for must be the customer this request ensured for the token's user: `CreateSubscription.CustomerId` must be the `Id` returned by `ReadCustomerByReference`/`CreateCustomer` for the same username (never a customer id from anywhere else). | `Subscriptions.CreateSubscription` ← `Customers.ReadCustomerByReference` / `Customers.CreateCustomer` | POST handler: the ensure-customer step runs before `CreateSubscription` and its result is the only `CustomerId` source; if the ensure step ends unknown (reconciliation), the handler stops and does not call `CreateSubscription`. |
| The reference used to reconcile an ambiguous `CreateSubscription` must be the one generated **before** the call and stored on the claim: `FindSubscription.Reference` = `MaxioSubscriptionClaim.SubscriptionReference` = the `CreateSubscription.Reference` sent. | `Subscriptions.FindSubscription` ← `Subscriptions.CreateSubscription` (claim row) | POST handler: `SubscriptionReference` is assigned on the claim row before `CreateSubscription` is called; reconciliation reads it from the stored row, never regenerates it. |
| The customer reference used everywhere must be the token's username — one stable external id across `ReadCustomerByReference.Reference`, `CreateCustomer.Customer.Reference`, and the claim PK. | `Customers.ReadCustomerByReference` ← `Customers.CreateCustomer` (same value both) | POST + GET handlers: username resolved once per request from the JWT (settled in §6.1, SubscriptionUser.GetUsername) and passed unchanged to both operations and the claim store. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` (ensure step of POST `/api/subscriptions`) | `MaxioSubscriptionClaim` row in `CatalogContext` (EF Core, via `IRepository<MaxioSubscriptionClaim>` — the store this codebase keeps its records in), string PK = username; row inserted **before** any SDK call | EF Core primary-key uniqueness on the claim row's `UserId` — the store itself refuses the second insert; enforced by the EF InMemory provider as well as SQL Server (**live-verified 2026-12-22**; the two providers surface the refusal differently — relational providers wrap it in `DbUpdateException`, the InMemory provider throws the store's raw `ArgumentException` "An item with the same key has already been added"). A read-before-write (`ReadCustomerByReference`) is a fast path only, not the refusal; the provider's reference-uniqueness 422 is a backstop, not the refusal. | POST handler `catch (Exception ex) when (ex is DbUpdateException or ArgumentException)` around the claim `AddAsync`, which **detaches the refused entity from the change tracker first** (a failed save leaves it tracked as `Added`, and EF identity resolution would otherwise hand the reconcile read back this request's phantom row instead of the persisted claim — live-verified failure mode), then loads the existing row and returns/reconciles the earlier result (idempotent success); it does not re-enter the SDK writes. | Claim write: `MaxioSubscriptionService.SubscribeAsync` — `await _claimRepository.AddAsync(claim)`; refusal caught in its `catch (… DbUpdateException or ArgumentException)`; SDK writes it precedes: `EnsureCustomerAsync` → `client.Customers.CreateCustomer`, then `client.Subscriptions.CreateSubscription`. |
| `Subscriptions.CreateSubscription` (POST `/api/subscriptions`) | Same single `MaxioSubscriptionClaim` row (one user-visible subscribe action = customer ensure + subscription create); inserted before `CreateSubscription`, updated with `SubscriptionId`/`CustomerId` after | Same PK refusal — the second caller never reaches `CreateSubscription`; a conflicting save *after* the SDK call would be too late, so the insert precedes both SDK writes. Released (row deleted) when the provider refuses the call with a definite error (typed 422 / non-404 lookup error), so a later retry can proceed. | Same POST-handler catch as the row above (detach → `HandleExistingClaimAsync`); release path: `ReleaseClaimAsync` in the provider-error catches of `EnsureCustomerAsync`/`SubscribeAsync`. | Claim write: `MaxioSubscriptionService.SubscribeAsync` — `await _claimRepository.AddAsync(claim)` (same row as above); SDK call it precedes: `client.Subscriptions.CreateSubscription` in `SubscribeAsync`; release: `ReleaseClaimAsync`; reconcile: `HandleExistingClaimAsync` → `FindSubscriptionAsync`. |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| GET `/api/subscription-plans` ← `ListProductsForProductFamily` | `PerPage` (max 200, clamped) × the handler's page-loop cap — **DECIDED: 10 pages × 200** (`MaxPages = 10`, `PageSize = 200`); loop stops at a short page or the cap | The response DTO carries a `Truncated` flag set when the loop hit the page cap without seeing a short page (a full page at the cap means more may exist; the list itself has no total-count field — `IReadOnlyList<ProductResponse>`). | `MaxioSubscriptionService.FetchFamilyPlansAsync` (loop + cap) sets `SubscriptionPlanList.Truncated` → `ListSubscriptionPlansResponse.Truncated`; asserted by `SubscriptionPlanListEndpointTest.ReportsTruncatedWhenThePageLoopHitsItsCap`. |
| `ListCustomerSubscriptions` | none — request record carries no page params | n/a (single call returns all of a customer's subscriptions) | n/a |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Subscriptions.CreateSubscription` (connection can fail after the provider may have acted: `SdkConnectionException`/`SdkTimeoutException`/5xx) | `Subscriptions.FindSubscription` | `Reference` = the claim row's `SubscriptionReference` (our Guid, sent as `CreateSubscription.Reference` before the call) — settled **inside the failing write's own catch**, before it returns | POST handler catch around `CreateSubscription`: success → record `SubscriptionId` on claim, return subscription; `TryGetNoContent` (404) → provider did not act → release claim, report failure; any other error → keep claim row Pending (not released), return 503 "subscription pending" — the settle-later code is the claim-conflict branch of the same POST handler (existing row with null `SubscriptionId` runs this same `FindSubscription` reconciliation) and GET `/api/my-subscriptions` (which lists from the provider, so a created-but-unrecorded subscription still appears). | `MaxioSubscriptionService.SubscribeAsync` catches (`SdkConnectionException`; `ApiException<CreateSubscriptionError>` with non-definite status; `ResponseDeserializationException` on 2xx) → `SettleSubscriptionAsync` → `FindSubscriptionAsync` by `claim.SubscriptionReference`. Tests failing the connection: `SubscribeEndpointTest.ConnectionFailureOnSubscriptionCreateSettlesWhenWriteLanded` (write landed → 200 with the recorded subscription, POST not resent), `.ConnectionFailureOnSubscriptionCreateReleasesClaimWhenWriteDidNotLand` (confirmed-absent → 502 + claim released; retry reaches the provider again), `.UnsettleableOutcomeKeepsTheClaimPendingAndReports503` (settle read also failing → 503 pending sentinel, claim kept, no second write). |
| `Customers.CreateCustomer` (same connection hazard) | `Customers.ReadCustomerByReference` | `Reference` = the token's username (sent as `CreateCustomer.Customer.Reference` before the call) — settled in the failing write's catch | POST handler ensure-customer catch: success → store `CustomerId` on claim; 404 → release claim, report failure; other status → keep claim Pending, 503; settle-later code = the same handler re-run on claim conflict (ensure step re-reads by reference). | `MaxioSubscriptionService.EnsureCustomerAsync` catches (`SdkConnectionException`; `ApiException<CreateCustomerError>` — definite rejection also settles by re-read, since a concurrent racer may have created it; `ResponseDeserializationException` on 2xx) → `SettleCustomerAsync` → `ReadCustomerByReference` by username. Tests failing the connection: `SubscribeEndpointTest.ConnectionFailureOnCustomerCreateSettlesWhenWriteLanded` (settle finds the customer → flow continues → 200) and `.ConnectionFailureOnCustomerCreateReleasesClaimWhenWriteDidNotLand` (confirmed-absent → 502 + claim released; retry runs the create again). |

## 3. Trap notes

- Step 1 (client + options): the options surface, HttpClient ownership/lifetime and DI registration are
  not what their names suggest — e.g. which timeout governs what, and what happens to a credential left
  null. **MUST load dotnet-client-initialization**
- Step 1 (auth): the BasicAuth credential's two members take different things than you would guess, and
  an unset credential surfaces as an exception at first call, not at registration. **MUST load
  dotnet-authentication**
- Step 3/4/5 (first calls): request records are built one way and their optional-looking members are not
  all optional for acceptance; the operation's own docs carry the call-acceptance rules. **MUST load
  dotnet-calling-endpoints**
- Step 3/4/5 (models): wire names differ from C# names, response envelopes wrap the payload (one is
  nullable, two are `required`), enums are open string enums, and the 422 payloads are unions — reading
  any of them from memory loses fields. **MUST load dotnet-models**
- Step 6 (errors): Case A vs Case B catch ladders, and a body that does not match its declared type
  escapes the `ApiException<TError>` catch entirely (see REQUIRED READING row, verbatim). **MUST load
  dotnet-error-handling**
- Step 1/3 (resilience): what `Timeout` actually bounds, which verbs retry and when, how to loop pages
  yourself without an SDK helper, and what the log environment variable can force on. **MUST load
  dotnet-configuration-resilience**
- Step 6 (tests): stubbing the SDK seam and constructing SDK exceptions directly has rules of its own.
  **MUST load dotnet-testing**

## 4. REQUIRED READING

Load all before implementation starts (plugin-qualified copies):

| Skill | Governs step |
| --- | --- |
| dotnet-error-handling | Step 6 — every try/catch; Case A/B ladders; `…AsResult` when needed |
| dotnet-client-initialization | Step 1 — client/options/DI construction |
| dotnet-authentication | Step 1 — BasicAuth credential wiring + fail-fast |
| dotnet-calling-endpoints | Steps 3–5 — request records, per-call options, cancellation |
| dotnet-models | Steps 3–5 — wire names, envelopes, open enums, unions |
| dotnet-configuration-resilience | Steps 1, 3 — timeout/retry budget, base URL, page looping, logging |
| dotnet-testing | Step 6 — HttpClient stub seam, SDK exception construction |

Verbatim hazard row: a body that does not match its declared type — a drifted or malformed **2xx**
response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated
`{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps
the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that
handles only `ApiException<TError>` lets it escape, so it must also catch
`ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | The decision the plan must record |
| --- | --- | --- |
| 1 | Credential fail-fast — **IMPLEMENTED** in `MaxioDependencies.ConfigureServices` (called from PublicApi's `Program.cs` at registration time): bound from `IConfiguration` section `Maxio:` (`Maxio:ApiKey` ← `MAXIO_API_KEY`, `Maxio:Subdomain` ← `MAXIO_SITE_SUBDOMAIN`, `Maxio:ProductFamilyHandle` ← `MAXIO_DEFAULT_PRODUCT_FAMILY`, loaded by the main agent into PublicApi user-secrets; names referenced, values never committed). The SDK's own env vars (`MAXIO_ADVANCED_BILLING_BASIC_AUTH_*`) are **not** used — the app sets `BasicAuth` in code, which wins. `Maxio:ApiKey` and `Maxio:ProductFamilyHandle` must be non-blank; `Maxio:Subdomain` must be non-blank **unless** `Maxio:BaseUrl` (the optional verbatim base-address override) is set — a BaseUrl-only deployment needs no subdomain. Any missing/blank → host refuses to start with an `InvalidOperationException` naming the missing keys (never the values), never an `AuthSchemeException` on the first call. |
| 2 | Secret sourcing & rotation | Source: user-secrets → `IConfiguration`. The options object is built once when `AddMaxioAdvancedBillingClient`'s singleton is first resolved and captured in it — a rotated API key does **not** take effect until process restart. Decision: accept restart-based rotation (documented); no-restart rotation would require `BasicAuthProvider` (not chosen for this scope). |
| 3 | Total timeout budget | Caller-visible budget — **DECIDED (supersedes "keep defaults")**: `options.Timeout = 30 s` **per attempt**, set explicitly in `MaxioDependencies.ConfigureServices` (the 100 s default is too long for a request path); GET reads retry up to `MaxRetries` 3 additional attempts (1 s base delay, ×2 backoff, ≤500 ms jitter) → worst-case read ≈ 4 × 30 s + backoff; writes (POST) get **one** attempt on connection failure/5xx (POST not in the SDK's `IdempotentMethods`; 408/425/429/503 are still resent per SDK rules). Total: `MaxioSubscriptionService.Bounded` links the request's `RequestAborted` token to a **90 s** `CancelAfter` — one home for the whole-call budget covering every SDK call an endpoint makes. Per-attempt elapse surfaces as `SdkTimeoutException`; budget expiry surfaces as `OperationCanceledException` (never retried; a pending claim row settles it later). |
| 4 | Write-retry ownership | The scope's only writes are `CreateCustomer` and `CreateSubscription` — both POST, **not** in the default `IdempotentMethods` list, so the SDK never resends them (status-based retry applies to idempotent verbs only). No custom retry is added for writes. GET reads (`ListProductsForProductFamily`, `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription`) are retried by default — safe, they are reads. |
| 5 | Idempotency & ambiguous writes | Neither write's request record carries a key-shaped member (`CreateCustomerOperationRequest`/`CreateSubscriptionOperationRequest` hold only `Body`); the injected `Idempotency-Key` header is a fresh GUID per call and is **not** cited as a key. Real keys: the claim row (string PK = username, inserted before both writes) and our subscription `Reference` (claim Guid, sent on `CreateSubscription`). Reconciliation paths: UNKNOWN OUTCOMES table — `FindSubscription` by reference for the subscription, `ReadCustomerByReference` by username for the customer. |
| 6 | Observability | Log via the codebase's `IAppLogger<T>`/`ILogger`: Information per endpoint entry (operation, our `BaseRequest.CorrelationId()`, username), Warning on typed 422 (provider messages from `ErrorListResponseModel.Errors` / `ErrorsCustomerErrorResponse`), Error on unexpected (`ResponseDeserializationException`, non-404 lookup failures, reconciliation-unknown). The provider's error bodies document **no** correlation/request-id field (`ErrorListResponseModel` = `errors` + extension data; `RawError` = raw body) — so the correlation id that reaches our logs is our own request correlation id, paired with the SDK exception's named failed call and HTTP status. Decision recorded; no provider id exists to correlate. |
| 7 | Sensitive data | Yes — `CreateCustomer` carries personal data (first/last name, email; optional phone/address — not sent). Posture: `LogRequestBody` stays **off** (never enabled, incl. via `MAXIO_ADVANCED_BILLING_LOG=trace` discipline); `LoggerFactory` explicitly assigned by `AddMaxioAdvancedBillingClient` (it supplies the container's — README); our diagnostics never echo request bodies; all bodies are JSON (no form bodies) → form deny-list N/A. |
| 8 | Environment selection | Two server groups exist (`Production`, `Ebb`); **all six in-scope operations resolve through `Production`** (no block carries a Server group bullet; `Api/*.cs` confirms `_server.Production`). Dev/test deployment: `ServerEnvironment.Us` (SDK default — the SDK declares no sandbox-specific environment; sandbox separation is by site, not environment) with `Maxio:Subdomain` = the sandbox site taken from the environment → `https://{subdomain}.chargify.com`; `Maxio:BaseUrl` overrides `options.Server.Production.Us.BaseUrl` verbatim when set. No live-system base URL is hard-coded anywhere; test traffic stays on the sandbox because only the sandbox subdomain is ever configured. `Ebb` group: untouched. |
| 9 | Duplicate prevention under concurrency | Covered by DUPLICATE CLAIMS: claim store = `MaxioSubscriptionClaim` in `CatalogContext` via `IRepository<>`; refusal = EF PK uniqueness on insert, enforced by the store actually running (EF InMemory provider enforces PKs; SQL Server too). The store exists — no Blocker. Caveat recorded: under `UseOnlyInMemoryDatabase=true` the store (and the seeded identity users) live only within one run, by task design. |
| 10 | Partial results | `ListProductsForProductFamily`: capped by `PerPage` (≤200) × handler page-loop cap; no total-count field on `IReadOnlyList<ProductResponse>` — the response DTO's `Truncated` flag (set when the cap is hit with a full last page) is what tells the caller the answer was cut short (PAGED READS row). All other reads in scope are uncapped single calls. |
| 11 | Unknown outcomes | Covered by UNKNOWN OUTCOMES: `CreateSubscription` settled in its own catch via `FindSubscription` (claim reference); `CreateCustomer` settled via `ReadCustomerByReference` (username); the settle-later code is the claim-conflict branch of POST (Pending row → re-run reconciliation) so no outcome is left to the caller to retry. |

## 6. Assumptions & Blockers

No blockers — every operation the hero flow needs exists in the map. Assumptions (intent + design):

1. **Caller identity — SETTLED:** the JWT carries only `ClaimTypes.Name` (username) +
   roles — no user-id claim (`IdentityTokenClaimService`, `ApiTokenHelper`). The username **is** the
   external reference, used unchanged as Maxio customer `Reference` and as the claim PK — mirroring how
   the Web app keys users (`User.Identity.Name`). Implemented in `SubscriptionUser.GetUsername`
   (PublicApi): `ClaimTypes.Name` → `"unique_name"` → `Identity.Name`, 401 when absent. Live-verified
   2026-12-22: app-issued tokens carry `unique_name` and authenticate; integration tests obtain tokens
   through the app's own `/api/authenticate`.
2. **Customer profile fields — SETTLED:** implemented in
   `MaxioSubscriptionService.ResolveProfileAsync`: `UserManager<ApplicationUser>.FindByNameAsync(username)`
   supplies the real `Email` when the Identity user has one; fallbacks `FirstName = username`,
   `LastName = "Subscriber"`, `Email = username` (placeholder, never sent to any gateway — the enrolled
   subscriptions carry no payment method). Real names/emails guaranteed would need a signup-flow change
   outside this scope.
3. **Default subscribe target — SETTLED:** POST body `{ productHandle?: string }`; when omitted
   `SubscribeAsync` uses its `DefaultPlanHandle = "eshop-pro"` constant, validated against the family
   list like any caller-supplied handle (unknown handle → 400, no SDK writes).
4. **One active subscription claim per user — SETTLED:** the claim PK is the username
   (`MaxioSubscriptionClaim.UserId` + `MaxioSubscriptionClaimConfiguration`), so a second POST for the
   same user returns/reconciles the first subscription instead of creating a second one — live-verified
   (repeat POST returns the same subscription id, provider sees exactly one create). Multi-plan
   subscription per user would change the PK to (username, productHandle) — a claim-store change, not
   a contract change.
5. **`next_billing_at` on the subscription response — live-observed 2026-12-22:** `Subscription` declares
   no typed property for it; it can only arrive via `AdditionalProperties`. The sandbox did **not** send
   it in create or list responses; `MaxioSubscriptionService.TryGetNextBillingAt` reads it defensively
   and reports null when absent (tests cover the present case); `CurrentPeriodEndsAt` is returned
   alongside as the declared period-end fact.
6. **`ReadCustomerByReference` not-found status (UNVERIFIED):** map declares Case B with no status list;
   the handler treats only `StatusCode == 404` as "no such customer" and any other error status as a
   failure (never as "absent").
7. **`MAXIO_ENVIRONMENT` is not bound:** the task lists four `Maxio:` keys and `MAXIO_ENVIRONMENT` maps
   to none of them; the SDK environment stays at its documented default `ServerEnvironment.Us`, and the
   sandbox is reached via the subdomain/site, not via an environment member.
8. **SQL Server path:** the new `DbSet` on `CatalogContext` would need an EF migration before the
   SQL Server provider path could run; this task runs `UseOnlyInMemoryDatabase=true` (migrations ignored,
   schema auto-created), so no migration is produced — recorded as a follow-up, not a blocker.
9. **SDK reference is machine-local:** the `dotnet add reference` lives on **Infrastructure.csproj**
   (the service layer lives there per repo layering; PublicApi consumes it transitively) and points at
   the plugin's `sdk/dotnet` source — the projects build only where the plugin is installed at that
   path (hand-over note per getting-started).
10. **Settled during implementation (decisions the plan did not carry):**
    - `PaymentCollectionMethod = CollectionMethod.Invoice` on every `CreateSubscription` — the sandbox
      site demands a payment method for default automatic collection (422 "No payment method was on
      file for the $299.00 balance", live-verified 2026-12-22 on both seeded plans); invoice collection
      creates the subscription active with no card capture (§2 row corrected).
    - The claim refusal is caught as `DbUpdateException or ArgumentException` (relational vs InMemory
      providers) and the refused entity is detached from the change tracker before the reconcile read
      (EF identity resolution would otherwise return the phantom row — live-verified failure mode,
      DUPLICATE CLAIMS rows corrected).
    - Per-attempt timeout 30 s + a 90 s whole-request budget in `MaxioSubscriptionService.Bounded`
      (§5 row 3 corrected).
    - Fail-fast refinement: `Maxio:Subdomain` required unless `Maxio:BaseUrl` is set (§5 row 1).

## 7. Source labels

Every row's source cell (§2 tables) uses one of:
- **map page / map-named file** — `map/operations/{Products,Customers,Subscriptions,ProductFamilies}.md`
  and the `src/MaxioAdvancedBilling/...` files named there or in the row (all paths relative to SDK root
  `sdk/dotnet/`): `Api/Products.cs`, `Api/Customers.cs`, `Api/Subscriptions.cs`, `Api/ProductFamilies.cs`,
  `Requests/Products/ListProductsRequest.cs`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`,
  `Requests/Customers/{CreateCustomerOperationRequest,ReadCustomerByReferenceRequest,ListCustomerSubscriptionsRequest}.cs`,
  `Requests/Subscriptions/{CreateSubscriptionOperationRequest,FindSubscriptionRequest,ReadSubscriptionRequest}.cs`,
  `Models/{ProductResponse,Product,ProductFamily,ProductFamilyResponse,CustomerResponse,Customer,CreateCustomerRequest,CreateCustomer,CustomerErrorResponseModel,CreateSubscriptionRequest,CreateSubscription,SubscriptionResponse,Subscription,ErrorListResponseModel,SubscriptionPreview}.cs`,
  `Models/AnyOf/ErrorsCustomerErrorResponse.cs`, `Models/Enums/{SubscriptionState,IntervalUnit,SubscriptionInclude,ListProductsInclude}.cs`,
  `Errors/FindSubscriptionError.cs`, `Servers/ProductionOptions.cs`, `ServerOptions.cs`,
  `MaxioAdvancedBillingClientOptions.cs`, `README.md` (env vars, timeout, DI facts).
- **UNVERIFIED** (live traffic only) — status after the 2026-12-22 live runs:
  - `ReadCustomerByReference` not-found status — still unobserved live (the demo customer already
    existed, so only the 200 arm was exercised against the sandbox); the 404-only-as-absent handling is
    implemented as planned and covered by stub tests.
  - `next_billing_at` presence — **resolved by live traffic**: the sandbox did not send it (create and
    list); the defensive read reports null and `CurrentPeriodEndsAt` carries the period-end fact (§6.5).
  - All other signatures, envelopes, accessors, enums and server facts above were read from the named
    sources this session.
- **YOUR CALL — not in the map: all settled at implementation** — caller identity from the token (§6.1,
  `SubscriptionUser.GetUsername`), customer profile fallbacks (§6.2, `ResolveProfileAsync`), default plan
  handle (§6.3, `DefaultPlanHandle`), one-claim-per-user (§6.4, `MaxioSubscriptionClaim.UserId` PK),
  page-loop cap (§2 PAGED READS: 10 pages × 200, `MaxPages`/`PageSize`), claim-store entity placement
  (§1 step 2: ApplicationCore entity + `CatalogContext` DbSet + Infrastructure config, consumed through
  `IRepository<>`), plus the implementation-settled items listed in §6.10.
- Repo facts (endpoint conventions, EF/repository layout, identity claims, middleware, tests) come from
  the exemplar files listed under the survey at the top of this plan.