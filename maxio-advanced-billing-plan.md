# Maxio Advanced Billing plan — eShopOnWeb recurring subscriptions (.NET)

SDK source (plugin-relative): `sdk/dotnet/` (map: `sdk/dotnet/sdk-map.md`, pages `sdk/dotnet/map/operations/*.md`). All paths below in `src/...` are relative to it. Business rules: `business-rules/` (ids cited as `op.N`).

Repo facts read (project code): endpoints are `MinimalApi.Endpoint` classes, `IEndpoint<IResult, TRequest, TDeps>` with `AddRoute` + `HandleAsync`, grouped in `src/PublicApi/<Name>Endpoints/` — exemplar `src/PublicApi/CatalogItemEndpoints/DeleteCatalogItemEndpoint.cs` (+ its `...Request.cs`/`...Response.cs` siblings deriving `BaseRequest`/`BaseResponse`; `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the route). Service wiring: `src/PublicApi/Program.cs` (`builder.Services.Configure<...>(builder.Configuration)`, `AddScoped`). The only identity claim the token issuer sets is `ClaimTypes.Name` (the user name) plus roles: `src/Infrastructure/Identity/IdentityTokenClaimService.cs`. No NameIdentifier/email claim exists.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Bind `Maxio:` settings (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl` optional) into an options class; validate at startup (ApiKey, Subdomain unless BaseUrl set, ProductFamilyHandle non-blank). Register the client once (DI) + a singleton `Converge` + one scoped/singleton service fronting the SDK. | none |
| 2 | `GET /api/subscription-plans`: list the family's plans (non-archived), return handle, name, price (cents), interval. | `ProductFamilies.ListProductsForProductFamily` (`ProductFamilyId = "handle:" + ProductFamilyHandle`) |
| 3 | `POST /api/subscriptions` body `{planHandle?}` (default: see Assumptions). Identity = `Name` claim. Validate handle against step 2's set → `Converge` customer by reference → `Converge` subscription (find among customer's subscriptions on that plan not canceled/expired; else create) → return plan/price/state/next billing date. | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, step 2 |
| 4 | `GET /api/my-subscriptions`: find customer by reference (absent → empty list, never create on read), list its subscriptions, keep ones whose product is in the configured family. | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 5 | `POST /api/subscriptions/{subscriptionId}/switch` body `{planHandle}`: read subscription, verify owner, validate handle against plan list, `Converge` (find = already on that plan) → migrate. | `Subscriptions.ReadSubscription`, step 2, `SubscriptionProducts.MigrateSubscriptionProduct` |
| 6 | `POST /api/subscriptions/{subscriptionId}/cancel`: read, verify owner, `Converge` (find = state canceled) → cancel immediately. | `Subscriptions.ReadSubscription`, `SubscriptionStatus.CancelSubscription` |
| 7 | Map failures at the boundary: unknown plan handle → 400; not owner / not found → 404 (same answer, no leak); Maxio 422 on a state refusal → 409/422 with message; transport/timeout after retries → 502/504. | — |

Business rules applied: `createCustomer.1` (reuse the reference-found customer, never create a second), `createSubscription` rule "one of customer_id/customer_reference/customer_attributes required", `migrateSubscriptionProduct` (subscription must be active/trialing; target must differ from current product), `cancelSubscription` (422 if already canceled; omitting schedule params cancels at once; state check first), `every-request` (HTTPS Basic, `.json` handled by SDK, treat timeout as unknown outcome, max 4 concurrent calls per site).

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.
⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Every operation also has `{Operation}AsResult` (no-throw). All below: auth `options.BasicAuth`, server group `Production`, no SDK paging helper (default), params `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Controller property | Method signature | Request record + members | Body model + fields | Response envelope + fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string, required` (doc: id or `handle:`-prefixed handle); `Page: int =1`, `PerPage: int =20` (max 200), `IncludeArchived: bool?` | none | `ProductResponse.Product` (`MaxioAdvancedBilling.Models.Product`): `Handle (handle): string?`, `Name (name): string?`, `Id (id): int?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `DefaultProductPricePointId (default_product_price_point_id): int?` | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>` (`MaxioAdvancedBilling.Core.Exceptions`): `TryGetString(out string?)` [404], `TryGetRawError` | manual `page`/`per_page` (no `Pageable`); stop when page returns < PerPage | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string, required` | none | `CustomerResponse.Customer` (`Models.Customer`): `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `.Error.StatusCode` (404 expected when absent — UNVERIFIED status) | none | `map/operations/Customers.md` |
| `client.Customers` | `Task<CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required` → `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?` (set = key; doc: must be unique) | `CustomerResponse.Customer.Id` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs` |
| `client.Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int, required` | none | `SubscriptionResponse.Subscription` (`Models.Subscription?`): `Id: int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt: DateTimeOffset?`, `Product (product): Models.Product?`, `Customer (customer): Models.Customer?` | B: `ApiException<RawError>` | none (no page params on the record) | `map/operations/Customers.md`; `Models/Subscription.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription (subscription): Models.CreateSubscription, required` → `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?` (or `CustomerReference (customer_reference): string?`), `Reference (reference): string?`. Left out: payment profile/credit card attrs, `PaymentCollectionMethod`, coupons, components, price point, trial/initial-charge fields (plans need none) | `SubscriptionResponse.Subscription`: fields above | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Include: IReadOnlyList<MaxioAdvancedBilling.Models.Enums.SubscriptionInclude>?` | none | `Subscription.Customer.Reference` (owner check), `Subscription.Product.Handle`, `State` | B: `ApiException<RawError>` (404 → not found) | none | `map/operations/Subscriptions.md` |
| `client.SubscriptionProducts` | `Task<SubscriptionResponse> MigrateSubscriptionProduct(MaxioAdvancedBilling.Requests.SubscriptionProducts.MigrateSubscriptionProductRequest request, ...)` | `SubscriptionId: int, required`; `Body: MaxioAdvancedBilling.Models.SubscriptionProductMigrationRequest?` | `.Migration (migration): Models.SubscriptionProductMigration, required` → `ProductHandle (product_handle): string?`; left out (defaults apply): `ProductPricePointHandle`, `PreservePeriod` (false → period reset, full price charged), `IncludeTrial`, `IncludeInitialCharge`, `IncludeCoupons`, `Proration` | `SubscriptionResponse.Subscription` | A: `ApiException<MaxioAdvancedBilling.Errors.MigrateSubscriptionProductError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], `TryGetRawError` | none | `map/operations/SubscriptionProducts.md`; `Models/SubscriptionProductMigration.cs` |
| `client.SubscriptionStatus` | `Task<SubscriptionResponse> CancelSubscription(MaxioAdvancedBilling.Requests.SubscriptionStatus.CancelSubscriptionRequest request, ...)` | `SubscriptionId: int, required`; `Body: MaxioAdvancedBilling.Models.CancellationRequest?` | omit body (immediate cancel; schedule params need a site feature) — if sent: `CancellationRequest.Subscription (subscription): Models.CancellationOptions, required` → `CancellationMessage (cancellation_message): string?`, `ReasonCode (reason_code): string?` | `SubscriptionResponse.Subscription.State` | A: `ApiException<MaxioAdvancedBilling.Errors.CancelSubscriptionError>`: `TryGetNoContent(out RawError?)` [404], `TryGetCancelSubscriptionErrorResponse(out MaxioAdvancedBilling.Models.AnyOf.CancelSubscriptionErrorResponse?)` [422], `TryGetRawError` | none | `map/operations/SubscriptionStatus.md` |

Request-record namespaces: `MaxioAdvancedBilling.Requests.<Controller>`; models `MaxioAdvancedBilling.Models`; enums `MaxioAdvancedBilling.Models.Enums`; unions `MaxioAdvancedBilling.Models.AnyOf`; errors `MaxioAdvancedBilling.Errors`; exceptions `MaxioAdvancedBilling.Core.Exceptions`; `RawError` `MaxioAdvancedBilling.Core.ErrorResponse`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A plan handle accepted for subscribe must be one the family's plan list returns (non-archived) | `CreateSubscription` ← `ListProductsForProductFamily` | before `CreateSubscription`, in the plan-catalog member that reads the list and rejects an unlisted handle with 400 |
| A plan handle accepted for switch must be one the family's plan list returns | `MigrateSubscriptionProduct` ← `ListProductsForProductFamily` | before `MigrateSubscriptionProduct`, same member |
| A `{subscriptionId}` the caller supplies must belong to the caller's customer (the one found by the reference derived from the token) | `ReadSubscription` / `MigrateSubscriptionProduct` / `CancelSubscription` ← `ReadCustomerByReference` reference | after `ReadSubscription`, before the write: `Subscription.Customer.Reference` equals the derived reference, else 404 |
| The customer id passed to `CreateSubscription`/`ListCustomerSubscriptions` must be the one stored under the caller's derived reference | `CreateSubscription` ← `ReadCustomerByReference`/`CreateCustomer` | the customer `Converge` returns it; no id ever comes from the caller |

### Enums

`MaxioAdvancedBilling.Models.Enums.SubscriptionState` (open string enum, static members; read in `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`): `Pending, FailedToCreate, Trialing, Assessing, Active, SoftFailure, PastDue, Suspended, Canceled, Expired, Paused, Unpaid, TrialEnded, OnHold, AwaitingSignup`. "Active-ish" for dedupe/migrate = not `Canceled`/`Expired`/`FailedToCreate`. Compare via `==`/`TryGetKnownValue`, never as C# enum.

### Client construction / auth / server

- `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI: `services.AddMaxioAdvancedBillingClient(options => ...)` (`sdk-map.md`).
- Auth: `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (`sdk-map.md` Servers & auth; password is the literal `x`).
- Server: `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default; `Eu` = `https://{site}.ebilling.maxio.com`). Production group template `https://{site}.chargify.com`. Subdomain → `options.Server.Production.Us.Site = <Maxio:Subdomain>`. `Maxio:BaseUrl` set → `options.Server.Production.Us.BaseUrl = <value verbatim>` (a literal URL with no placeholders is used as-is) and Subdomain is not needed. Both configured before construction (`dotnet-configuration-resilience`). Which environment member (Us/Eu) the deployment uses: decided (Us default, `MaxioServiceCollectionExtensions`; BaseUrl override covers EU and mocks). Group `Ebb` is not touched.

### Trap notes

- Constructing the client / DI lifetime and who owns `HttpClient` — wrong ownership leaks sockets or cuts calls at 100s. **MUST load maxio:dotnet-client-initialization**.
- Credential shape (username=key, password literal) and the failure when blank. **MUST load maxio:dotnet-authentication**.
- Each operation's request record, `requestOptions`, and which controller owns it. **MUST load maxio:dotnet-calling-endpoints**.
- Nullable/optional fields, open enums, wire names on response models (`int?` ids, `DateTimeOffset?` dates). **MUST load maxio:dotnet-models**.
- Exceptions from a typed vs raw error, a deserialization failure, and a 404 meaning "absent" in the find step. **MUST load maxio:dotnet-error-handling**.
- What `Timeout` bounds vs a whole call; which POSTs are resent; paging loop caps; `BaseUrl`/`Site` precedence. **MUST load maxio:dotnet-configuration-resilience**.
- Stubbing the SDK transport for endpoint tests. **MUST load maxio:dotnet-testing**.

### REQUIRED READING

- maxio:dotnet-client-initialization · step 1 (registration)
- maxio:dotnet-authentication · step 1 (BasicAuth + fail-fast)
- maxio:dotnet-calling-endpoints · steps 2-6
- maxio:dotnet-models · steps 2-6
- maxio:dotnet-error-handling · steps 2-7 (always)
- maxio:dotnet-configuration-resilience · steps 1-6 (Converge, timeouts, paging)
- maxio:dotnet-testing · tests

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials come from `IConfiguration` (`Maxio:ApiKey`), bound to an options class and checked at host startup (validate-on-start): refuse to start if ApiKey is blank, ProductFamilyHandle is blank, or both Subdomain and BaseUrl are blank. The SDK's own env variables are not used for the key. `Maxio:BaseUrl` must parse as an absolute https/http URI when set. |
| 2 | Secret sourcing & rotation | Key from configuration (user-secrets/env/Key Vault via the app's existing provider; nothing committed). Options object is built once when the singleton client is first resolved, so rotation takes effect on process restart. No rotation-without-restart requirement is assumed. |
| 3 | Total timeout budget | `options.Timeout` = 10 s per attempt; `HttpClient.Timeout` infinite (DI client does this). Whole-call bound: one `Bounded` wrapper in the Maxio service with a 30 s budget (from config default) linked to `RequestAborted` for reads, `CancellationToken.None`+budget for writes. Each endpoint makes up to ~4 SDK calls under ONE shared deadline token, so worst case is 30 s, not the sum. |
| 4 | Write-retry ownership | `CreateCustomer`, `CreateSubscription`, `MigrateSubscriptionProduct` are POST: SDK resends only on 408/425/429/503, not on 500/transport/timeout; `CancelSubscription` is DELETE: SDK retries it on 5xx/timeouts. Decision: keep SDK defaults but set `MaxRetries = 0` per call on the four writes so ownership is the `Converge` find-again step alone; reads keep default retries (GET). |
| 5 | Idempotency & ambiguous writes | No write has a provider idempotency-key member (the `Idempotency-Key` header is a fresh Guid and is not a key). Keys: customer = `Customer.Reference` = `eshop-user:<normalized user name>`; subscribe = (customer, plan handle); dedupe is by find among the customer's subscriptions (uniqueness of `Subscription.Reference` is UNVERIFIED, so it is not relied on); `Reference` is still set to `eshop-sub:<userRef>:<planHandle>` as a tag; switch = (subscriptionId, target handle); cancel = subscriptionId. Reconciliation: REPEATS table. |
| 6 | Observability | Information: request/response lines from the SDK's logger (DI `ILoggerFactory`); app logs plan validation rejects, converge "found existing" vs "wrote", at Information; Warning on a find-after-failure that found a record; Error on terminal failures with the `ApiException` StatusCode and, for 422s, the Maxio error messages from `ErrorListResponseModel`. No Maxio correlation id is modelled in the typed errors read; log the response status and, via a hook, the `X-Request-Id`-style header if present (UNVERIFIED). User name logged as the derived reference only. |
| 7 | Sensitive data | Scope carries name/email of the shopper (personal data) in `CreateCustomer`. `LogRequestBody` stays off, `options.Logging.LoggerFactory` assigned explicitly (from DI), no body logging in app code. No card data is in scope. |
| 8 | Environment selection | Server groups: `Production` (touched: all operations) with `Us` (`https://{site}.chargify.com`, default) and `Eu` (`https://{site}.ebilling.maxio.com`); `Ebb` (`https://events.chargify.com/{site}`) not touched. Each deployment sets `Maxio:Subdomain` (and optionally `Maxio:BaseUrl` verbatim override for EU/mock/proxy). The SDK declares no sandbox environment: test traffic is kept off production by pointing a non-prod deployment at the sandbox site's subdomain/key (the seeded `eshop-subscribe` family) — separate config, never the prod key. |
| 9 | Repeats & races | See REPEATS. |
| 10 | Partial results | See PAGED READS. |
| 11 | Unknown outcomes | See REPEATS. |

### REPEATS

| Write | The key | How the provider shows it is done | Where in the code |
| --- | --- | --- | --- |
| Ensure customer (`CreateCustomer`) | user + "customer": `eshop-user:<user name from the token Name claim, trimmed, lower-cased>` sent as `CreateCustomer.Reference` | find = `ReadCustomerByReference(Reference = key)` → `Customer.Reference == key` is the success (404 `RawError` = absent). Refusal "reference taken" = 422 `CustomerErrorResponseModel` → find again. Process-level turn on key. | `SubscriptionService.EnsureCustomerAsync` → `Converge.Once` |
| Subscribe (`CreateSubscription`) | user + plan: `eshop-sub:<userRef>:<planHandle>` (process turn key) | find = `ListCustomerSubscriptions(CustomerId)` → first `Subscription` with `Product.Handle == planHandle` and state not Canceled/Expired/FailedToCreate (matches the handle sent); found = success, returned with same body as a fresh create. Refusal 422 or connection/timeout → find again; error stands only if empty. | `SubscriptionService.SubscribeAsync` → `Converge.Once` |
| Switch plan (`MigrateSubscriptionProduct`) | subscriptionId + target plan handle | find = `ReadSubscription` → `Product.Handle == target` is the success (migration refuses "migrated to its current product" otherwise, `migrateSubscriptionProduct.6`). Refusal 422 / dropped → find again. | `SubscriptionService.SwitchAsync` → `Converge.Once` |
| Cancel (`CancelSubscription`) | subscriptionId | find = `ReadSubscription` → `State == Canceled` is the success (cancel again → 422 "already canceled", `cancelSubscription.8`). Refusal 422 / dropped / the DELETE's own retries → find again. | `SubscriptionService.CancelAsync` → `Converge.Once` |

Across several app instances the find-then-write is the only guard: two instances racing a first subscribe may both create (the provider keeps nothing unique for the subscribe key; the customer reference is unique). Stated, not hidden; flagged in Assumptions.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| Plan list (`ListProductsForProductFamily`, manual page/per_page=200) | page cap of 20 pages (4,000 plans) and the shared deadline token | the service returns a result type `PlanList { Plans, IsTruncated }`; `GET /api/subscription-plans` response carries `truncated: true`; validation for subscribe/switch treats a handle not found in a truncated list as an error (503, "plan list incomplete"), never as "unknown plan" | `SubscriptionService.LoadPlansAsync` (`PlanList.IsTruncated` → `truncated` on `GET /api/subscription-plans`) |
| My subscriptions (`ListCustomerSubscriptions`) | none — the operation takes no page parameters and returns the whole list | N/A (not paged; the SDK record has no paging members) | N/A (not paged) |

## 6. Assumptions & Blockers

- No Blockers.
- Identity: the token carries only the `Name` claim (read in `IdentityTokenClaimService.cs`); caller identity = `User.Identity.Name`. The reference is derived from it (`eshop-user:<lower-cased name>`) — no new persistence. If the name is renamed, a new Maxio customer would be created (accepted).
- Customer fields: Maxio requires first name, last name and email on create but the token has none. Decision: email = the user name when it parses as an email (eShop user names are emails); first name = local part of the email, last name = `"-"` (placeholder, required by the model). If the user name is not an email, `CreateCustomer` cannot be satisfied: respond 422 "account has no email". Decided: implemented as stated in `SubscriptionService.EnsureCustomerAsync` (last name `Shopper`); seeded eShop users are emails.
- `POST /api/subscriptions` body `planHandle` is optional. The default subscribe target (`eshop-pro` in the seeded sandbox) must not be hard-coded: it comes from an optional setting `Maxio:DefaultPlanHandle` (a fifth key beyond the four named; unset is not a startup failure). When the body omits `planHandle` and the setting is unset, respond 400. The sandbox deployment sets `Maxio:DefaultPlanHandle = eshop-pro`. The chosen handle is still validated against the family's plan list.
- Ownership: subscription ownership is checked by `Subscription.Customer.Reference` from `ReadSubscription` (relies on the response populating `customer` — UNVERIFIED; if absent, fall back to `ListCustomerSubscriptions` of the caller's customer and match ids).
- `Product.ProductFamily.Handle` being populated on subscription products is UNVERIFIED; "my subscriptions" filters by family only when it is present, else returns all of the customer's subscriptions.
- Decided: switch uses default migration options (`PreservePeriod` false) in `SubscriptionService.SwitchAsync`.
- Decided (found live): subscribe without a payment method failed 422 "No payment method was on file for the $299.00 balance" (business rule `createSubscription.19`); `CreateSubscription.PaymentCollectionMethod` is now sent from `Maxio:PaymentCollectionMethod` (default `remittance`; `invoice` for legacy Statements sites), in `SubscriptionService.SubscribeAsync`. Verified against the sandbox with `remittance`.
- Cancel is immediate (no body); end-of-period needs a site feature and is out of scope.
- Next billing date returned = `Subscription.NextAssessmentAt` (falls back to `CurrentPeriodEndsAt`) — decided, `SubscriptionService.ToView`.
- Multi-instance race on first subscribe is not closed by the provider (see REPEATS).
- The 404 `StatusCode` for an absent customer reference is UNVERIFIED (Case B `RawError`); code treats `NotFound` as absent and every other failure as an error.
- Tests: unit tests with a stubbed `HttpClient` seam under `tests/UnitTests` or `tests/PublicApiIntegrationTests` (existing projects); no new infra, DB or docker.
