# Maxio Advanced Billing — PublicApi

## 1. Scope & sequence

| Step | Work / test |
|---|---|
| 1 | Reference the installed plugin's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in place. Register client and EF claims; no checkout changes. |
| 2 | Mimic `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (minimal endpoint, tags, explicit JWT bearer, **no** admin restriction). POST `/api/authenticate` with username/password, check Result, send `Authorization: Bearer <Token>` on all three routes; not a Web cookie. Issue `ClaimTypes.NameIdentifier` in `IdentityTokenClaimService.GetTokenAsync` and resolve it through Identity `GetUserAsync` in `BillingHttp.RunAsync`, never trust a body user ID (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`). |
| 3 | GET `/api/subscription-plans` → ListProducts; return unarchived configured-family plans with handle, name, cents and cadence. |
| 4 | POST `/api/subscriptions` → ListProducts validation → ReadCustomerByReference / CreateCustomer → FindSubscription / CreateSubscription; return confirmed plan, price, state and next assessment. |
| 5 | GET `/api/my-subscriptions` → ReadCustomerByReference then ListCustomerSubscriptions; empty when no customer. Verify unauthorized, other-user isolation, invalid handle, concurrent replay, ambiguous writes and live sandbox readback. |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Signatures below retain generated spelling; qualification key: `R = MaxioAdvancedBilling.Requests`, `M = MaxioAdvancedBilling.Models`, `E = MaxioAdvancedBilling.Errors`, `X = MaxioAdvancedBilling.Core.Exceptions`, `RawError = MaxioAdvancedBilling.Core.ErrorResponse.RawError`, `RequestOptions = MaxioAdvancedBilling.Core.RequestOptions`. `!` required, `?` nullable/optional. A = `X.ApiException<E.…>` with `TryGetRawError(out RawError?)` fallback; B = `X.ApiException<RawError>` (StatusCode, ReadAsBytes, ReadAsString, ReadAsJson<T>). Sources relative to plugin `sdk/dotnet/`; matching record files under `src/MaxioAdvancedBilling/` by namespace and type name.

| Controller · signature | Request members used | Body | Awaited result | Error | Paging | Source |
|---|---|---|---|---|---|---|
| Products · `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Products.ListProductsRequest: Page int optional default 1, PerPage int optional default 20 max 200, IncludeArchived bool? | — | IReadOnlyList<M.ProductResponse> → P | B | page/per_page until empty | map/operations/Products.md; Requests/Products/ListProductsRequest.cs |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Customers.ReadCustomerByReferenceRequest: Reference string! | — | M.CustomerResponse → C | B | — | map/operations/Customers.md; Api/Customers.cs |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Customers.CreateCustomerOperationRequest: Body M.CreateCustomerRequest? | Customer (customer) M.CreateCustomer! → FirstName (first_name), LastName (last_name), Email (email) string!; Reference (reference) string? unique, always supply | M.CustomerResponse → C | A E.CreateCustomerError 422 TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?) → Errors (errors) M.AnyOf.ErrorsCustomerErrorResponse? | — | map/operations/Customers.md; Models/CreateCustomer.cs; Api/Customers.cs |
| Subscriptions · `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Subscriptions.FindSubscriptionRequest: Reference string? always supply | — | M.SubscriptionResponse → S | A E.FindSubscriptionError 404 TryGetNoContent(out RawError?) | — | map/operations/Subscriptions.md; Requests/Subscriptions/FindSubscriptionRequest.cs |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Subscriptions.CreateSubscriptionOperationRequest: Body M.CreateSubscriptionRequest? | Subscription (subscription) M.CreateSubscription! → ProductHandle (product_handle) string?, CustomerId (customer_id) int?, Reference (reference) string?, PaymentCollectionMethod (payment_collection_method) M.Enums.CollectionMethod?; supply all four | M.SubscriptionResponse → S | A E.CreateSubscriptionError 422 TryGetErrorListResponseModel(out M.ErrorListResponseModel?) → Errors (errors) IReadOnlyList<string>! | — | map/operations/Subscriptions.md; Models/CreateSubscription.cs; Api/Subscriptions.cs |
| Customers · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | R.Customers.ListCustomerSubscriptionsRequest: CustomerId int! | — | IReadOnlyList<M.SubscriptionResponse> → S | B | none; all for customer | map/operations/Customers.md; Api/Customers.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Selected handle must be in the same live, unarchived, configured-family set offered to shoppers; reject before any write | CreateSubscription ← ListProducts | SubscriptionService.SubscribeAsync, using MaxioGateway.PlansAsync |
| Only the verified account's provider customer ID; match returned subscription to customer and requested product on replay | CreateSubscription / ListCustomerSubscriptions ← ReadCustomerByReference or CreateCustomer | SubscriptionService.SubscribeAsync and MineAsync; MaxioGateway.ToCustomer and ToEnrollment |

| Shape | Fields read | Source |
|---|---|---|
| P | Product (product) M.Product! → Handle (handle), Name (name) string?, PriceInCents (price_in_cents) long?, Interval (interval) int?, IntervalUnit (interval_unit) M.Enums.IntervalUnit?, ArchivedAt (archived_at) DateTimeOffset?, ProductFamily (product_family) M.ProductFamily? → Handle (handle) string? | Models/ProductResponse.cs, Product.cs, ProductFamily.cs |
| C | Customer (customer) M.Customer! → Id (id) int?, Reference (reference) string? | Models/CustomerResponse.cs, Customer.cs |
| S | Subscription (subscription) M.Subscription? → Id (id) int?, Reference (reference), Currency (currency) string?, Customer (customer) M.Customer?, Product (product) M.Product?, State (state) M.Enums.SubscriptionState?, NextAssessmentAt (next_assessment_at) DateTimeOffset? | Models/SubscriptionResponse.cs, Subscription.cs |
| M.Enums.IntervalUnit | Day=day, Month=month | Models/Enums/IntervalUnit.cs |
| M.Enums.CollectionMethod | Automatic=automatic, Remittance=remittance, Prepaid=prepaid, Invoice=invoice. Send Remittance for cardless invoicing: sandbox automatic collection rejected the unpaid balance with 422. | Models/Enums/CollectionMethod.cs; Models/CreateSubscription.cs |
| M.Enums.SubscriptionState | Pending=pending, FailedToCreate=failed_to_create, Trialing=trialing, Assessing=assessing, Active=active, SoftFailure=soft_failure, PastDue=past_due, Suspended=suspended, Canceled=canceled, Expired=expired, Paused=paused, Unpaid=unpaid, TrialEnded=trial_ended, OnHold=on_hold, AwaitingSignup=awaiting_signup; preserve unknown wire strings | Models/Enums/SubscriptionState.cs |
| Acceptance | Omit address, locale, tax IDs; use existing customer and product handle, not inline customer, alternate IDs, price-point overrides, components, trial or payment profiles. Payment requirement depends on product. Product can be null; never invent price/date. | Api/Customers.cs, Api/Subscriptions.cs |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)` or AddMaxioAdvancedBillingClient. BasicAuth = MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials; Username and Password both required strings, API key and protocol constant respectively (see Servers & auth, not deployment values). | sdk-map.md; Core/Authentication/Basic/BasicAuthCredentials.cs |
| Servers | MaxioAdvancedBilling.Servers.ServerEnvironment.Us default / Eu. Production `Us` `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; Ebb both `https://events.chargify.com/{site}`. Override `Server.Production.Us.Site` or `.BaseUrl` (Eu equivalent). | sdk-map.md § Servers & auth |

## 3. Trap notes

- 1: Client lifetime and transport ownership can exhaust connections. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- 1: Basic credential resolution can defer misconfiguration until the first checkout. **MUST load maxio-advanced-billing:dotnet-authentication**
- 1–5: Wrong server node, retry scope, timeout or page termination can misdirect, duplicate or truncate work. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- 3–5: Request argument order and cancellation can silently lose caller deadlines. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- 3–5: Nullable wrappers and open enums can misreport billing state. **MUST load maxio-advanced-billing:dotnet-models**
- 4: Error-body drift can conceal successful writes. **MUST load maxio-advanced-billing:dotnet-error-handling**
- 5: An incorrect stub seam can bypass serialization and transport failures. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

Before implementation:

- maxio-advanced-billing:dotnet-getting-started · 1–5 contract map
- maxio-advanced-billing:dotnet-client-initialization · 1 registration
- maxio-advanced-billing:dotnet-authentication · 1 credentials
- maxio-advanced-billing:dotnet-configuration-resilience · 1–5 transport and pages
- maxio-advanced-billing:dotnet-calling-endpoints · 3–5 calls
- maxio-advanced-billing:dotnet-models · 3–5 mapping
- maxio-advanced-billing:dotnet-error-handling · 3–5 failures
- maxio-advanced-billing:dotnet-testing · 5 verification

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | PublicApi startup validates IConfiguration Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle nonblank and both Basic parts before serving. Maxio:BaseUrl optional. |
| 2 | Sourcing & rotation | Import supplied environment into external .NET user-secrets, never repo files; singleton captures options on first resolution, restart after rotation. |
| 3 | Total timeout | Linked 30s endpoint deadline including all calls and reconciliation, 5s per SDK attempt. Preserve unknown claim if budget expires. |
| 4 | Write retries | Neither CreateCustomer nor CreateSubscription may be resent by SDK; disable SDK retries. |
| 5 | Idempotency | Neither write record has a caller key. Stable account and account+plan references for reconciliation, not a subscription uniqueness guarantee. |
| 6 | Observability | Information for outcomes, warning for conflicts/unknown, error for dependency failures; operation, HTTP status, app trace ID only. No declared provider correlation ID in selected error shapes. |
| 7 | Sensitive data | Names/email, references and auth never logged. Explicit LoggerFactory, LogRequestBody off, no response bodies, no form keys (JSON only). |
| 8 | Environment | Only Production group in §2; no sandbox enum. Development/tests use sandbox site and credentials, default Us; set Maxio:BaseUrl verbatim instead of site derivation when supplied. No live calls. |
| 9 | Concurrency | EF primary-key claims below; store confirmed provider IDs after success, release only on definitive refusal. In-memory only survives one run. |
| 10 | Partial results | At page cap return dependency error, never a partial catalog or write based on one. |
| 11 | Unknown outcomes | Re-read immediately below; retain unresolved claims for reference recheck without a second POST. Include transport loss, timeout and unreadable success. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | AppIdentityDbContext, site/account claim | EF primary key | claim save catch: SQL duplicate DbUpdateException or InMemory duplicate ArgumentException; detach loser, resolve winner | SubscriptionService.TryClaimAsync → MaxioGateway.CreateCustomerAsync |
| CreateSubscription | AppIdentityDbContext, site/account/plan claim | EF primary key | claim save catch: SQL duplicate DbUpdateException or InMemory duplicate ArgumentException; detach loser, resolve winner | SubscriptionService.TryClaimAsync → MaxioGateway.CreateSubscriptionAsync |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 50 pages of 200 | HTTP 502 ProblemDetails instead of partial success | MaxioGateway.PlansAsync → BillingHttp.RunAsync |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | stable account reference | SubscriptionService.EnsureAsync catch → MaxioGateway.FindCustomerAsync; SubscriptionService.ReconcileAsync | SubscriptionTests.RecoversDroppedWriteResponseByReference(customer) |
| CreateSubscription | FindSubscription | stable account + product handle reference; verify owner and handle | SubscriptionService.EnsureAsync catch → MaxioGateway.FindSubscriptionAsync; SubscriptionService.ReconcileAsync | SubscriptionTests.RecoversDroppedWriteResponseByReference(subscription) |

## 6. Assumptions & Blockers

- `SubscribeEndpoint.HandleAsync` requires `productHandle` from discovery, with no implicit purchase. `MaxioGateway.CreateCustomerAsync` uses the account email and neutral eShop / Shopper names because Identity has no first/last names. `SubscriptionService.EnsureAsync` returns the live existing subscription for the same site/account/handle, including terminal states; it never silently re-enrolls.
- Sandbox verified: `MaxioGateway.FindCustomerAsync` receives 404 for a missing account; fail closed on other errors or mismatched ownership. `SubscriptionService.ReconcileAsync` checks pending claims after 15 minutes, releases on confirmed absence only, and never sends a create.
- No planning blocker. Metering, card collection and subscription lifecycle changes are out of scope.

## 7. Source labels

SDK paths refer to the plugin copy above. UNVERIFIED means live evidence required; application decisions are not provider guarantees.
