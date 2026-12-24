# Maxio Advanced Billing — sandbox subscriptions

## 1. Scope & sequence

| Step | Work |
|---|---|
| 1 | Reference the plugin project in place. Register a sandbox-only adapter and an application-owned EF claim store. Add JWT endpoints in `src/PublicApi`, independent of Catalog, Basket and Order. |
| 2 | `GET /api/subscription-plans`: `ListProducts`, filter unarchived products by configured family handle; return handle, name, integer cents and cadence. Validate the POST selection against this same live set **before any write**. |
| 3 | `POST /api/subscriptions`: resolve the JWT NameIdentifier via Identity, not a caller-supplied user or customer. `ReadCustomerByReference` → claim if absent → `CreateCustomer`; `ListCustomerSubscriptions` → claim if absent for that plan → `CreateSubscription`. Return provider confirmation or existing match. |
| 4 | `GET /api/my-subscriptions`: `ReadCustomerByReference` → `ListCustomerSubscriptions`; no customer means empty. Project the same plan, price, state and next assessment as POST, not a local billing snapshot. |
| 5 | Build, run HTTP-fake and existing tests, then verify JWT flows over assigned HTTPS in sandbox; document replay, account isolation and restart checks. |

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Sources relative to plugin `sdk/dotnet/`: operation pages `map/operations/`, declarations `src/MaxioAdvancedBilling/` by namespace and type name. Signatures retain generated short names; fully qualified types follow. `!` required; `?` nullable/optional. All calls use Basic and Production. B = `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` (StatusCode, ReadAsBytes, ReadAsString, ReadAsJson<T>); A = same exception generic over named typed error, plus `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. Request options: `MaxioAdvancedBilling.Core.RequestOptions`.

| Controller · signature | Record · inputs | JSON body | Response → fields below | Error | Pages | Source |
|---|---|---|---|---|---|---|
| Products · `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Products.ListProductsRequest`: Page (page): int=1, PerPage (per_page): int=20, max 200; IncludeArchived (include_archived): bool? | — | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → P | B | Manual, increment page; empty when exhausted | Products.md · Api/Products.cs · Requests/Products/ListProductsRequest.cs |
| Customers · `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: Reference (reference): string! | — | `MaxioAdvancedBilling.Models.CustomerResponse` → C | B | None | Customers.md · Api/Customers.cs · Requests/Customers/ReadCustomerByReferenceRequest.cs |
| Customers · `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: Body: `MaxioAdvancedBilling.Models.CreateCustomerRequest?` | Customer (customer): `MaxioAdvancedBilling.Models.CreateCustomer`! → FirstName (first_name), LastName (last_name), Email (email): string! each; Reference (reference): string? **unique**, always supply | `MaxioAdvancedBilling.Models.CustomerResponse` → C | A `MaxioAdvancedBilling.Errors.CreateCustomerError` 422 `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` | None | Customers.md · Api/Customers.cs · Models/CreateCustomer{Request,}.cs |
| Customers · `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: CustomerId (customer_id): int! | — | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → S | B | None; all for customer | Customers.md · Api/Customers.cs · Requests/Customers/ListCustomerSubscriptionsRequest.cs |
| Subscriptions · `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: Body: `MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | Subscription (subscription): `MaxioAdvancedBilling.Models.CreateSubscription`! → ProductHandle (product_handle): string?, CustomerId (customer_id): int?, Reference (reference): string?, PaymentCollectionMethod (payment_collection_method): `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A `MaxioAdvancedBilling.Errors.CreateSubscriptionError` 422 `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` | None | Subscriptions.md · Api/Subscriptions.cs · Models/CreateSubscription{Request,}.cs |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| Exactly one offered product matches the requested handle, case-sensitive; no numeric ID, price or family override | CreateSubscription ← ListProducts | `SubscribeAsync` calls `ListPlansAsync` and checks membership before customer creation or enrollment; reject missing, archived, foreign-family and incomplete results. |
| Customer ID belongs to the resolved caller; never an HTTP input | ListCustomerSubscriptions, CreateSubscription ← ReadCustomerByReference or CreateCustomer | `EnsureCustomerAsync` verifies the expected reference and positive ID before reuse. |

| Shape | Fields (wire): type | Source |
|---|---|---|
| P | Product (product): `MaxioAdvancedBilling.Models.Product`! → Handle (handle), Name (name): string?; PriceInCents (price_in_cents): long?; Interval (interval): int?; IntervalUnit (interval_unit): `MaxioAdvancedBilling.Models.Enums.IntervalUnit?`; RequireCreditCard (require_credit_card): bool?; ArchivedAt (archived_at): DateTimeOffset?; ProductFamily (product_family): `MaxioAdvancedBilling.Models.ProductFamily?` → Handle (handle): string?, ArchivedAt (archived_at): DateTimeOffset? | Models/ProductResponse.cs, Product.cs, ProductFamily.cs |
| C | Customer (customer): `MaxioAdvancedBilling.Models.Customer`! → Id (id): int?, Reference (reference): string? | Models/CustomerResponse.cs, Customer.cs |
| S | Subscription (subscription): `MaxioAdvancedBilling.Models.Subscription?` → Id (id): int?, Reference (reference), Currency (currency): string?; Customer (customer): `MaxioAdvancedBilling.Models.Customer?`; Product (product): `MaxioAdvancedBilling.Models.Product?` as P (can be absent for component-only); State (state): `MaxioAdvancedBilling.Models.Enums.SubscriptionState?`; NextAssessmentAt (next_assessment_at): DateTimeOffset? (next capture/retry, not period end) | Models/SubscriptionResponse.cs, Subscription.cs · Api/Customers.cs |
| 422 | Customer Errors (errors): `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` (TryGetCustomerError, TryGetListOfString, TryGetUnknown); subscription Errors (errors): IReadOnlyList<string>! | Models/CustomerErrorResponseModel.cs, AnyOf/ErrorsCustomerErrorResponse.cs, ErrorListResponseModel.cs |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | Day=day, Month=month | Models/Enums/IntervalUnit.cs |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | Pending=pending, FailedToCreate=failed_to_create, Trialing=trialing, Assessing=assessing, Active=active, SoftFailure=soft_failure, PastDue=past_due, Suspended=suspended, Canceled=canceled, Expired=expired, Paused=paused, Unpaid=unpaid, TrialEnded=trial_ended, OnHold=on_hold, AwaitingSignup=awaiting_signup; preserve unknown wire values | Models/Enums/SubscriptionState.cs |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | Automatic=automatic, Remittance=remittance, Prepaid=prepaid, Invoice=invoice. Current invoicing supports Remittance; Invoice is legacy. | Models/Enums/CollectionMethod.cs · Models/CreateSubscription.cs |
| Acceptance | Send product_handle instead of product_id and existing customer_id instead of customer_reference/customer_attributes. Omit specific price point, custom/list price, trial, components and payment profile for supplied no-card products. Omit customer country/state, locale, VAT and paired identifiers. | Api/Subscriptions.cs, Api/Customers.cs |
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)` or AddMaxioAdvancedBillingClient. BasicAuth: `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with required string Username from `Maxio:ApiKey`, required string Password fixed SDK literal `x`. `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` default; Server.Production.Us.Site from `Maxio:Subdomain` instead of SDK placeholder `subdomain`, or BaseUrl override. | sdk-map.md § Getting a client, Servers & auth |

## 3. Trap notes

- 1 · Wrong client ownership or DI lifetime breaks connection reuse. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- 1 · Missing credential parts can surface only on the first request. **MUST load maxio-advanced-billing:dotnet-authentication**
- 1–4 · Server selection, timeout scope, retries, paging and log defaults can misroute, duplicate or expose requests. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- 2–4 · Call overloads and cancellation placement affect execution. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- 2–4 · Required envelopes, nullable fields and open enums can break projections. **MUST load maxio-advanced-billing:dotnet-models**
- 3–4 · Misclassified transport or response errors can make a committed write look refused. **MUST load maxio-advanced-billing:dotnet-error-handling**
- 5 · Mocking above the transport misses serialization, retry and error regressions. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

Load before implementation:

- maxio-advanced-billing:dotnet-client-initialization · 1 DI
- maxio-advanced-billing:dotnet-authentication · 1 credentials
- maxio-advanced-billing:dotnet-configuration-resilience · 1–4 transport and paging
- maxio-advanced-billing:dotnet-calling-endpoints · 2–4 operations
- maxio-advanced-billing:dotnet-models · 2–4 payloads
- maxio-advanced-billing:dotnet-error-handling · 3–4 boundary
- maxio-advanced-billing:dotnet-testing · 5 HTTP tests

| Hazard |
|---|
| a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | PublicApi startup validates nonblank `Maxio:ApiKey`, `Maxio:ProductFamilyHandle` and (without an override) `Maxio:Subdomain`; fixed nonblank Basic password. Validate optional `Maxio:BaseUrl` as absolute HTTPS or loopback HTTP. No other bindings. |
| 2 | Secret sourcing & rotation | Main agent verifies sandbox before loading .NET user secrets. IConfiguration → options once at first singleton resolution; restart on rotation. Never persist values in repo. |
| 3 | Total timeout budget | Linked cancellation deadline 30 s per endpoint including reconciliation, passed through EF and SDK; 8 s per attempt, no HttpClient timeout competition. If canceled retain unresolved claim. |
| 4 | Write-retry ownership | Disable SDK retries; neither POST may be resent automatically. |
| 5 | Idempotency & ambiguous writes | No caller-supplied key on either record. Stable namespaced reference per immutable Identity ID; deterministic subscription reference per user + canonical handle. Read through Maxio even after local mapping loss. Do not assume subscription reference uniqueness. |
| 6 | Observability | Info outcomes; warning refusal/unknown; error upstream failure. Operation, status and local trace ID only: neither typed body declares a correlation ID; none assumed from raw errors. |
| 7 | Sensitive data | JSON contains names/email; explicit null logger factory instance, LogRequestBody off, no headers, bodies, raw exceptions or provider URLs in diagnostics. No form fields to deny-list. |
| 8 | Environment selection | No SDK sandbox member. Production Us `https://{site}.chargify.com` (used, sandbox credentials/site only), Eu `https://{site}.ebilling.maxio.com` unused. Explicit BaseUrl wins verbatim. Ebb Us/Eu `https://events.chargify.com/{site}` unused. No live deployment. |
| 9 | Duplicate prevention | EF primary-key claims as below. SQL persists via additive migration; requested InMemory enforces keys only within the running store. Never use a local cache as billing truth. |
| 10 | Partial results | Fail closed on product cap, never offer a partial catalog. Customer list is unpaged. |
| 11 | Unknown outcomes | Re-read on transport failure, timeout, 5xx or unusable success. Persist pending if still indeterminate; subsequent account/enrollment reads reconcile, never blindly recreate. Return pending rather than false failure. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| CreateCustomer | AppIdentityDbContext billing claim, customer key per user; insert pending before call, then record ID | Primary key, SQL or EF InMemory | `TryClaimAsync`: catch DbUpdateException or InMemory ArgumentException, detach and confirm existing key else rethrow; reconcile loser | `SubscriptionService.TryClaimAsync` → `MaxioGateway.CreateCustomerAsync` |
| CreateSubscription | Same store, subscription key per user + plan handle; insert pending before call, then record ID | Primary key, SQL or EF InMemory | `TryClaimAsync`: same catches and confirmation; loser reads existing result or pending | `SubscriptionService.TryClaimAsync` → `MaxioGateway.CreateSubscriptionAsync` |

Release the owned claim on definitive refusal, not uncertainty. Reconcile reference conflicts before treating them as rejection. For both writes, a completed claim without a verified remote match must not authorize another POST.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| ListProducts | 100 pages at 200 each; count raw results before filtering | Incomplete-catalog error mapped to HTTP 502 instead of list or enrollment | `MaxioGateway.ListPlansAsync` throws InvalidBillingResponseException → `BillingActions.RunAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| CreateCustomer | ReadCustomerByReference | Same stable Identity-derived customer reference | `SubscriptionService.GetOrCreateAsync` catch → `EnsureCustomerAsync` lookup delegate → `MaxioGateway.FindCustomerAsync` | `SubscriptionTests.ReconcilesCommittedWriteOnLostResponse` (lost-customer) |
| CreateSubscription | ListCustomerSubscriptions | Verified customer ID + deterministic subscription reference and product handle; recognize existing same-plan enrollment even without reference | `SubscriptionService.GetOrCreateAsync` catch → `SubscribeAsync.FindAsync` → `MaxioGateway.ListSubscriptionsAsync` | `SubscriptionTests.ReconcilesCommittedWriteOnLostResponse` (lost-subscription) |

### HTTP-fake verification

Use real SDK over scripted HttpMessageHandler; synthetic credentials only. Assert Basic auth, cancellation, `GET /products.json` page/per_page/include_archived, `GET /customers/lookup.json?reference=…`, `POST /customers.json`, `GET /customers/{customer_id}/subscriptions.json`, `POST /subscriptions.json` and nested JSON fields above (Api/Products.cs, Customers.cs, Subscriptions.cs). Exercise multiple pages, foreign/archived handles rejected before writes, fresh account, changed provider state/date, two users, two plans, parallel requests with separate EF scopes sharing one store, lost local mapping, 422 release, malformed 2xx, non-JSON error and cancellation. For **each** POST save fake provider state then throw HttpRequestException; assert immediate recovery, one POST and no second write on replay. Also hide the result temporarily and assert pending then later convergence.

## 6. Assumptions & Blockers

- `SubscriptionService.SubscribeAsync` requires an explicit offered product handle. The default target was selected from the live list for verification. `MaxioGateway.CreateSubscriptionAsync` uses no-card remittance; `ToSubscription` reports actual state and nullable next assessment, not inferred payment.
- `IdentityTokenClaimService.GetTokenAsync` now emits NameIdentifier; `BillingActions.RunAsync` resolves the account via UserManager. `MaxioGateway.CreateCustomerAsync` uses the stored email and generic eShop Shopper display names because Identity has no personal names. InMemory reseeds new identities; never join accounts by email.
- Verified in sandbox: only a customer lookup 404 counts as missing; other errors or mismatched references fail closed. Validate optional provider fields before accepting a write result. If no matching subscription becomes visible after an ambiguous write, retain pending rather than guessing.
- No planning blocker. InMemory cannot preserve unresolved claims across process loss or coordinate multiple instances; use the existing SQL store for durable guarantees. No additional infrastructure for the sandbox.

## 7. Source labels

Map pages and named SDK sources establish contracts; UNVERIFIED marks defensive wire checks. Application decisions above are separate from provider guarantees.
