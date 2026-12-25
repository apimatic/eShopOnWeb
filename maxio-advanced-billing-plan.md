# Maxio Advanced Billing Plan

## 1. Scope & sequence

1. Configure one Maxio client from the `Maxio` section, and persist customer/subscription ownership references in the app's existing database.
2. `GET /api/subscription-plans`: list pages of products from the configured family handle and expose price/cadence; enforce that a plan requested later was in this list.
3. `POST /api/subscriptions`: derive the eShop user from JWT claims, atomically claim `(user, plan)`, resolve/create the Maxio customer by eShop user reference, then create and associate the subscription using a stable subscription reference.
4. `GET /api/my-subscriptions`: resolve only the authenticated user's Maxio customer and list that customer's subscriptions; return live plan, price, state, and next assessment date.

The catalog and billing endpoints remain independent of cart/checkout. Numeric catalog IDs are read from Maxio responses, but subscription creation uses the stable product handle.

## 2. CONTRACT SHEET

Signatures below are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type below is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation | Signature, request record, and inputs | Body model / envelope and fields used | Return envelope and fields used | Error / paging | Source |
|---|---|---|---|---|---|
| `client.ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (handle accepted as `handle:<handle>`); `Page: int, optional` (default 1); `PerPage: int, optional` (default 20, maximum 200); `IncludeArchived: bool?, optional`. | None. | Flat `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each envelope has required `Product` (`product`) with `Id (id)`, `Handle (handle)`, `Name (name)`, `PriceInCents (price_in_cents)`, `Interval (interval)`, `IntervalUnit (interval_unit)`, `ArchivedAt (archived_at)`. | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString` [404], `TryGetRawError` fallback. Paged by `Page`/`PerPage`; no SDK paging helper. | `map/operations/ProductFamilies.md`; request, `ProductResponse`, `Product`, and error files named there. |
| `client.Customers.ReadCustomerByReference` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required`. | None. | `MaxioAdvancedBilling.Models.CustomerResponse` wraps required `Customer (customer)`; use `Id (id)`, `Reference (reference)`, `Email (email)`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; 404 is the only absence signal. | `map/operations/Customers.md`; `CustomerResponse` and `Customer` files named there. |
| `client.Customers.CreateCustomer` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?, optional`. | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required`; fields used: `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?, optional` (stable eShop user ID). | `MaxioAdvancedBilling.Models.CustomerResponse` wraps required `Customer (customer)`; use `Id (id)`, `Reference (reference)`, `Email (email)`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422], `TryGetRawError` fallback. | `map/operations/Customers.md`; request, `CreateCustomerRequest`, `CreateCustomer`, `CustomerResponse`, `Customer`, and error files named there. |
| `client.Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required`. | None. | Flat `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each response has optional `Subscription (subscription)`; use `Id (id)`, `Reference (reference)`, `State (state)`, `ProductPriceInCents (product_price_in_cents)`, `NextAssessmentAt (next_assessment_at)`, `CurrentPeriodEndsAt (current_period_ends_at)`, and nested `Product (product).Name (name)` / `Product.Handle (handle)`. | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; list response is not paginated. | `map/operations/Customers.md`; request, `SubscriptionResponse`, and `Subscription` files named there. |
| `client.Subscriptions.CreateSubscription` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?, optional`. | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required`; fields used: `ProductHandle (product_handle): string?, optional` (selected catalog handle); `CustomerId (customer_id): int?, optional` (ID returned by customer lookup/create); `Reference (reference): string?, optional` (stable eShop user + plan reference); `PaymentCollectionMethod (payment_collection_method) = CollectionMethod.Invoice` so the seeded no-card plan does not attempt automatic collection. Map-named member docs say product handle is required unless product ID is sent, and customer ID is required unless customer reference or customer attributes are sent. | `MaxioAdvancedBilling.Models.SubscriptionResponse` wraps optional `Subscription (subscription)`; use `Id (id)`, `Reference (reference)`, `State (state)`, `ProductPriceInCents (product_price_in_cents)`, `NextAssessmentAt (next_assessment_at)`, `CurrentPeriodEndsAt (current_period_ends_at)`, nested `Product.Name` and `Product.Handle`. | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422], `TryGetRawError` fallback. | `map/operations/Subscriptions.md`; request, `CreateSubscriptionRequest`, `CreateSubscription`, `SubscriptionResponse`, `Subscription`, and error files named there. |
| `client.Subscriptions.FindSubscription` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?, optional` (set to the stable subscription reference). | None. | `MaxioAdvancedBilling.Models.SubscriptionResponse`; use the same `Subscription` fields as `CreateSubscription`. | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent` [404], `TryGetRawError` fallback. | `map/operations/Subscriptions.md`; request, response, and error files named there. |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
|---|---|---|
| A requested plan handle must be in the configured family products returned by Maxio. | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription`, match the requested handle against the product list; reject a miss. |
| A customer ID sent to `CreateSubscription` must come from the eShop user's Maxio customer record, never from request input. | `CreateSubscription` ← `ReadCustomerByReference` or `CreateCustomer` | Resolve and validate the authenticated user's persisted Maxio customer link before building the SDK request. |

### Needed enum wire values

| Type | Known wire values used | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `day`, `month` (other values remain possible only if added by a regenerated SDK; use its open-enum fallback). | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`; preserve unknown open-enum values. | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `invoice` (selected for this no-card enrollment); the SDK also defines `automatic`, `remittance`, and `prepaid`. | `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs` |

### Client construction and server selection

| Item | Contract |
|---|---|
| Client/options | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`; API groups are client properties. |
| Authentication | `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`: `Username` is `Maxio:ApiKey`, `Password` is the SDK-required literal `x`. All scoped operations use Basic auth. |
| Environments | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu`; the SDK defines no sandbox enum. |
| Server groups | `Production` (`https://{site}.chargify.com` US; `https://{site}.ebilling.maxio.com` EU) and `Ebb` (`https://events.chargify.com/{site}` in both). This scope calls only `Production`. Set `Server.Production.Us.Site` from `Maxio:Subdomain`; if `Maxio:BaseUrl` is nonblank, use it verbatim for `Server.Production.Us.BaseUrl`. |
| SDK source | Reference `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from the installed plugin; do not copy SDK source. This reference is machine-local to the plugin installation. |

### Trap notes

- Product-family reads use numeric page inputs and a hard cap can silently omit offers unless the API tells the caller it is incomplete. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.**
- Model fields and open-string enums can be nullable, nested, or unknown to the generated version; a wrong assumption can misstate a plan or subscription. **MUST load `maxio-advanced-billing:dotnet-models`.**
- Typed and raw errors have distinct shapes, and malformed success/error bodies take a separate exception path that can escape. **MUST load `maxio-advanced-billing:dotnet-error-handling`.**
- The generated POST header is not a caller-level idempotency key, and a connection loss can leave the subscription created. **MUST load `maxio-advanced-billing:dotnet-getting-started` and `maxio-advanced-billing:dotnet-configuration-resilience`.**
- A misconfigured base URL or wrong environment can send billing data to the wrong site. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.**
- DI client ownership/lifetime and a client built before configuration is validated can retain stale credentials or outlive its HTTP handler. **MUST load `maxio-advanced-billing:dotnet-client-initialization`.**
- Basic-auth credentials have separate username/password fields and missing credentials fail before a request is sent. **MUST load `maxio-advanced-billing:dotnet-authentication`.**
- Each controller operation accepts a request record and an optional nested body, not positional body arguments. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`.**
- A fake SDK response can hide the provider's actual validation and state behavior. **MUST load `maxio-advanced-billing:dotnet-testing`.**

### REQUIRED READING (before implementation)

- `maxio-advanced-billing:dotnet-getting-started` · map grounding, SDK identity, idempotency and sources.
- `maxio-advanced-billing:dotnet-client-initialization` · client construction and DI lifetime.
- `maxio-advanced-billing:dotnet-authentication` · Basic auth setup.
- `maxio-advanced-billing:dotnet-calling-endpoints` · request record calls.
- `maxio-advanced-billing:dotnet-models` · fields, envelopes, and open enums.
- `maxio-advanced-billing:dotnet-error-handling` · API/transport/deserialization errors at the PublicApi boundary.
- `maxio-advanced-billing:dotnet-configuration-resilience` · base URL, paging, retries, timeout, unknown writes.
- `maxio-advanced-billing:dotnet-testing` · verification strategy.

> A body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 3. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind only `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`; fail host startup if the first three are missing/blank. Password is the SDK's fixed `x`. Source the values from .NET user-secrets for local development and deployment secret configuration otherwise. Source: `sdk-map.md` + task mandate. |
| 2 | Secret sourcing & rotation | Build SDK options on first singleton client resolution from `IConfiguration`; secrets rotated in the provider are picked up on process restart. The host reloads only by restart; no live credential rotation is required by this integration. Source: `dotnet-client-initialization`; application decision. |
| 3 | Total timeout budget | Use a linked cancellation token with a 30-second budget for each complete PublicApi billing request (including page walks and customer/subscription reconciliation); set SDK per-attempt timeout to 5 seconds and use bounded retry settings. Source: `dotnet-configuration-resilience`; application decision. |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` are POST writes. Pass per-call `MaxRetries = 0` so the SDK does not resend them; Basic auth has no OAuth 401 refresh resend. Reads may use bounded SDK retries. Source: `dotnet-configuration-resilience`. |
| 5 | Idempotency & ambiguous writes | Neither create request record has a real idempotency-key member. Use an app-owned atomic claim, deterministic customer `Reference` from user ID, deterministic subscription `Reference` from user ID + selected product handle, and re-read by reference on connection/deserialization failure. Keep unresolved writes in `Unknown` until a reconciliation read settles them; never treat an injected `Idempotency-Key` header as protection. Source: operation request files, `Customers.md`, `Subscriptions.md`, and `dotnet-configuration-resilience`. |
| 6 | Observability | Use structured PublicApi logs for operation, app user ID, local claim key, Maxio reference, status, and elapsed time; never log credentials, customer request JSON, email, or card/payment data. Log provider correlation/request IDs only when present in error headers; do not copy error bodies into client responses. Source: `dotnet-getting-started`; application decision. |
| 7 | Sensitive data | Customer create sends first/last name, email, and user reference, so request-body logging stays off and the SDK logger is set explicitly. Do not expose customer email/reference in diagnostic logs. No card fields are sent by this flow. Source: `CreateCustomer.cs`, `CreateSubscription.cs`, and `dotnet-getting-started`. |
| 8 | Environment selection | Select `ServerEnvironment.Us` and the `Production` group for all scoped operations; `Ebb` is unused. The SDK has no sandbox environment selector, so the sandbox site subdomain/key select the sandbox. `Maxio:BaseUrl` is passed verbatim when configured. Live sandbox verification confirmed product listing, customer lookup/create, subscription creation, and customer subscription listing against the configured site. Production deployments supply their own site's key/subdomain/base URL. Source: `sdk-map.md` + task mandate + live verification. |
| 9 | Duplicate prevention under concurrency | Claims live in the existing eShop EF database. Customer reservation primary key is eShop `UserId`; subscription reservation primary key is a SHA-256 key derived from `(UserId, ProductHandle)`. In SQL the primary keys reject competing requests across processes; in EF InMemory they reject duplicate primary keys within the current run only. A later request reconciles a pending claim by Maxio reference; no background sweeper is installed. Source: `src/Infrastructure/Identity/AppIdentityDbContext.cs` + task's in-memory caveat. |
| 10 | Partial results | Walk product-family pages at `PerPage = 200` to a maximum of 1,000 products; expose `IsComplete` and `NextPage` in the plans response. When capped, `IsComplete=false` lets the caller know offers were omitted. Customer subscription listing is unpaged per the SDK map. Source: `ListProductsForProductFamilyRequest.cs` and `Customers.md`. |
| 11 | Unknown outcomes | For customer creation, re-read with `ReadCustomerByReference` using the exact sent reference; for subscription creation, re-read with `FindSubscription` using its exact sent reference. If lookup returns 404 or fails after an ambiguous write, retain the pending claim and retry reconciliation on a later subscribe request; do not issue a second write. A successful re-read completes the local link. Malformed responses are not treated as confirmed absence. Source: `Customers.md`, `Subscriptions.md`, and `dotnet-configuration-resilience`. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `CreateCustomer` | Existing eShop identity EF database; one row keyed by eShop `UserId`, initially pending and later holding Maxio customer ID/reference. | Primary key conflict on the pre-SDK claim insert. | Catch insert conflict, load the existing row, return its completed mapping or pending status without calling CreateCustomer. | `src/PublicApi/SubscriptionEndpoints/SubscriptionBillingService.cs` · `ResolveCustomerIdAsync` |
| `CreateSubscription` | Existing eShop identity EF database; one row keyed by a SHA-256 hash of `(UserId, ProductHandle)`, with state and Maxio subscription ID/reference. | Primary key conflict on the pre-SDK claim insert. | Catch insert conflict, load the existing row, return its completed subscription or pending/unknown status without another POST. | `src/PublicApi/SubscriptionEndpoints/SubscriptionBillingService.cs` · `SubscribeAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ListProductsForProductFamily` | 5 pages × 200 products = 1,000 product maximum. | Plans response `IsComplete=false` and `NextPage` is set when the cap is reached. | `src/PublicApi/SubscriptionEndpoints/SubscriptionBillingService.cs` · `ListPlansAsync`; live sandbox returned a complete catalog page. |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `CreateCustomer` | `ReadCustomerByReference` | Stable eShop user reference sent as customer `reference`. | `src/PublicApi/SubscriptionEndpoints/SubscriptionBillingService.cs` · `ResolveCustomerIdAsync`, `FindCustomerOrNullAsync` | Not fault-injected; live sandbox verified customer create. |
| `CreateSubscription` | `FindSubscription` | Stable eShop user + selected product handle sent as subscription `reference`. | `src/PublicApi/SubscriptionEndpoints/SubscriptionBillingService.cs` · `SubscribeAsync`, `FindSubscriptionOrNullAsync` | Not fault-injected; live sandbox verified repeat POST returns the same subscription ID. |

## 4. Assumptions & Blockers

- Assumption: an eShop user may hold at most one subscription per plan handle through this endpoint; requests for that same user/plan resolve the existing record rather than create another one. Different plan handles can have distinct subscriptions.
- Assumption: the existing eShop EF database is the application-owned store for links/claims. SQL-backed deployments retain them across restarts. `UseOnlyInMemoryDatabase=true` intentionally limits mappings/claims to the current process, as the task states.
- The SDK source is installed outside the repository and the required project reference is machine-local. A build agent or developer clone must install this plugin at the referenced path or re-point the reference. No Maxio SDK source will be copied into the repo.

No operation capability blocker: the SDK map provides list products by family, customer lookup by reference, customer create, subscription create, customer subscriptions list, and subscription lookup by reference.
