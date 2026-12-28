# Maxio Advanced Billing integration plan

## Scope & sequence

1. Bind and validate `Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, and either `Maxio:Subdomain` or optional `Maxio:BaseUrl`; register one singleton `MaxioAdvancedBillingClient` for `Production`/`Us`.
2. `GET /api/subscription-plans`: call `ProductFamilies.ListProductsForProductFamily` using the family handle and manually walk the product pages; expose the chosen plans' handles, names, recurring price/interval and whether a payment method is required.
3. `POST /api/subscriptions`: validate the requested handle against the listed family products; claim by authenticated user plus canonical plan handle; find or create the Maxio customer using a stable hash of the JWT user's ID as its reference; read site billing architecture and create with its supported nonautomatic invoice collection method; persist the result and return plan, price, state, and next billing date.
4. `GET /api/my-subscriptions`: resolve the authenticated user to a Maxio customer (including a provider lookup by the user's reference when the local mapping is absent); call `Customers.ListCustomerSubscriptions`; return provider subscription state and billing details.
5. Reconcile uncertain create outcomes through `Customers.ReadCustomerByReference` and `Subscriptions.FindSubscription`; keep unresolved claims pending so a repeated call cannot issue another create.

## CONTRACT SHEET

> Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property · operation | Method signature | Request record + members | Body model + fields used | Response envelope + inner fields read | Error case | Pagination | Source |
|---|---|---|---|---|---|---|---|
| `client.ProductFamilies.ListProductsForProductFamily` | `ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (pass `handle:` + configured family handle); `Page: int, optional` (default 1); `PerPage: int, optional` (default 20; maximum 200); `IncludeArchived: bool?, optional` (set false). Omit `DateField`, `Filter`, date/datetime bounds, and `Include`. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each `ProductResponse.Product` is required `MaxioAdvancedBilling.Models.Product`. Read `Id`, `Name`, `Handle`, `Description`, `PriceInCents`, `Interval`, `IntervalUnit`, `TrialInterval`, `TrialPriceInCents`, `RequireCreditCard`, and `Taxable`. | Case A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString` [404], fallback `TryGetRawError`. | Page-based, page size max 200; SDK returns one page per call. Cap at 10 pages and signal possible truncation in the endpoint response. | `map/operations/ProductFamilies.md`; `src/MaxioAdvancedBilling/Api/ProductFamilies.cs`; request/model/error paths named in the map. |
| `client.Customers.ReadCustomerByReference` | `ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required`; use `eshop-` + SHA-256 of the authenticated user ID. | None. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` is required `MaxioAdvancedBilling.Models.Customer`; read `Id` and `Reference`. | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | None. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs`; request/model paths named in the map. |
| `client.Customers.CreateCustomer` | `CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?, optional` in generated record; supply it for this call. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer: MaxioAdvancedBilling.Models.CreateCustomer, required`; nested `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?, optional` (`eshop-` + SHA-256 of JWT user ID). Other optional address, phone, VAT, tax and organization fields are omitted. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` is required `MaxioAdvancedBilling.Models.Customer`; read `Id` and `Reference`. | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422], fallback `TryGetRawError`. | None. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs`; request/model/error paths named in the map. |
| `client.Sites.ReadSite` | `ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | None. | None. | `MaxioAdvancedBilling.Models.SiteResponse.Site`: read `RelationshipInvoicingEnabled` and `DefaultPaymentCollectionMethod`. | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | None. | `map/operations/Sites.md`; `src/MaxioAdvancedBilling/Api/Sites.cs`; response model path named in the map. |
| `client.Subscriptions.CreateSubscription` | `CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?, optional` in generated record; supply it for this call. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription: MaxioAdvancedBilling.Models.CreateSubscription, required`; nested generated fields are optional, but the operation prose requires a product identifier and customer identifier. Set `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?` (application operation reference), and `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (select `Remittance` for relationship invoicing or `Invoice` for legacy statement architecture). Omit `ProductId`, price-point overrides, customer/payment-profile attributes, coupon, component and scheduling fields. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription: MaxioAdvancedBilling.Models.Subscription?`; read `Id`, `State`, `ProductPriceInCents`, `CurrentPeriodEndsAt`, `NextAssessmentAt`, `Product`, and `Reference`. `CurrentPeriodEndsAt` is the timestamp for the next regularly scheduled attempted charge; retain `NextAssessmentAt` for a provider-scheduled retry date. | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422], fallback `TryGetRawError`. | None. | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs`; request/model/error paths named in the map. |
| `client.Subscriptions.FindSubscription` | `FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?, optional` query value; set it to the persisted application reference. | None. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription: MaxioAdvancedBilling.Models.Subscription?`; read `Id`, `Reference`, `State`, and `CurrentPeriodEndsAt`. | Case A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent` [404], fallback `TryGetRawError`. | None. | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Api/Subscriptions.cs`; request/model/error paths named in the map. |
| `client.Customers.ListCustomerSubscriptions` | `ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required`. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; for each non-null `Subscription`, read `Id`, `State`, `ProductPriceInCents`, `CurrentPeriodEndsAt`, `NextAssessmentAt`, `Product`, and `Reference`. | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | None. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Api/Customers.cs`; request/model paths named in the map. |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A caller-supplied plan handle must be one of the plans offered by the configured family. | `Subscriptions.CreateSubscription` ← `ProductFamilies.ListProductsForProductFamily` | Before `CreateSubscription`, match the requested handle against the freshly listed product handles; do not pass the browser's numeric Maxio product ID through. |
| Enroll without collecting a payment card. | `Sites.ReadSite` → `Subscriptions.CreateSubscription` | Select `CollectionMethod.Remittance` when Relationship Invoicing is enabled; otherwise use legacy `CollectionMethod.Invoice`. |

### Enum values used

| Fully-qualified enum | Known wire values in the SDK source | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `day`, `month`; open string enum, preserve unknown server values. | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`; open string enum, preserve unknown server values. | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |

### Client, auth and server nodes

- `MaxioAdvancedBilling.MaxioAdvancedBillingClient` takes an `HttpClient` and `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`; this app builds one singleton client through a named `IHttpClientFactory` client so it can set the connection lifetime and SDK options explicitly.
- Set `BasicAuth` with `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`: `Username` is the configured API key; `Password` is the SDK-documented literal `x`. Fail startup if `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing/blank, or if both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank.
- All in-scope operations use server group `Production`. Set `Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` and `Server.Production.Us.Site = Maxio:Subdomain`; if `Maxio:BaseUrl` is nonblank set `Server.Production.Us.BaseUrl` to that string verbatim. The SDK's `Us`/`Eu` setting is hosting region, not a sandbox selector; sandbox isolation comes from provisioning the configured site/subdomain and optional base URL for sandbox.
- Map facts: `sdk-map.md` — client constructor/options, `Servers & auth`, and operation defaults; `map/operations/ProductFamilies.md`, `Customers.md`, and `Subscriptions.md` — operation surfaces and server group.

### Trap notes

- Client lifetime and the point at which configured options are captured affect credential rotation and test isolation. MUST load `maxio-advanced-billing:dotnet-client-initialization`.
- Basic Auth's credential source and missing/blank credential behavior can change whether the first provider call reaches the network. MUST load `maxio-advanced-billing:dotnet-authentication`.
- Product-family handle formatting and create-subscription's accepted identifier combinations are easy to misconstruct and fail at runtime. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`.
- Open enum values and nested response fields can change the meaning or deserialization of plans and states. MUST load `maxio-advanced-billing:dotnet-models`.
- Typed operation errors and malformed success/error response bodies have different exception shapes. MUST load `maxio-advanced-billing:dotnet-error-handling`.
- Retry behavior, per-attempt timeouts, pagination, URL overrides and SDK logging interact across the multi-call subscribe flow. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`.
- A stubbed HTTP request may not exercise the same error and connection-failure paths as sandbox traffic. MUST load `maxio-advanced-billing:dotnet-testing`.

### REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` · client and DI registration.
- `maxio-advanced-billing:dotnet-authentication` · Basic Auth setup and fail-fast behavior.
- `maxio-advanced-billing:dotnet-calling-endpoints` · request construction and endpoint invocation.
- `maxio-advanced-billing:dotnet-models` · nested models and open enums.
- `maxio-advanced-billing:dotnet-error-handling` · all provider exception boundaries.
- `maxio-advanced-billing:dotnet-configuration-resilience` · retries, budgets, pagination, URLs, logging and reconciliation.
- `maxio-advanced-billing:dotnet-testing` · SDK HTTP stubs and failure-path verification.

> a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind only the user-mandated `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl` from `IConfiguration`; validate API key and family handle, and require either a subdomain or base URL, at host startup. |
| 2 | Secret sourcing & rotation | Source the sandbox values from .NET user-secrets locally and the deployment secret/config provider in production. Configure the client once on first singleton resolution; rotating `Maxio:ApiKey` takes effect after process restart. |
| 3 | Total timeout budget | Give the entire endpoint workflow 30 seconds through an application-level linked cancellation token; set SDK `Timeout` to 5 seconds per attempt. The outer budget bounds the full customer lookup/create plus subscription operation, while SDK timeout bounds each network attempt. |
| 4 | Retry decision, reads and writes | Keep GET reads at one retry. Pass `RequestOptions.MaxRetries = 0` for both customer and subscription POSTs; do not disable retries client-wide. |
| 5 | Idempotency & ambiguous writes | Neither create request carries a real idempotency member. Claims are saved before provider writes; customer claims key on user ID, subscription claims on authenticated user plus normalized plan handle. SDK's generated `Idempotency-Key` header is not relied on. Reconcile uncertain customer creation by `Customer.Reference` and uncertain subscription creation by app-generated `Subscription.Reference`. |
| 6 | Observability | Log operation name, method, status, elapsed time and app correlation/claim ID at Information; provider failures at Warning/Error with status and safe error category. The generated 422 payload has only `errors` plus extension data, so emit a provider correlation ID only when one is explicitly present in extension/raw error data; otherwise log no provider correlation ID. Do not log error bodies. |
| 7 | Sensitive data | Customer creation carries personal first name, last name and email. Keep `LogRequestBody` off and assign `LoggerFactory` explicitly so `MAXIO_ADVANCED_BILLING_LOG` cannot silently enable body logging; there are no form-body operations in this scope, so the form-key deny-list is N/A. |
| 8 | Environment selection | This scope touches only `Production`, on `ServerEnvironment.Us`; set its `Site` from `Maxio:Subdomain` unless `Maxio:BaseUrl` is supplied, then assign that string verbatim. The SDK defines `Us`/`Eu` hosting but no sandbox enum, so development/test must use the configured sandbox site. |
| 9 | Duplicate prevention under concurrency | Use the application's persistent billing-operation store with primary-key claims for both writes; details in **DUPLICATE CLAIMS**. The in-memory provider supports the demo only for one process lifetime; production persistence must use the existing durable application database. |
| 10 | Partial results | `ListProductsForProductFamily` stops at 10 pages × 200 products and the endpoint's `IsTruncated` result field informs the caller that its plans may be incomplete; see **PAGED READS**. |
| 11 | Unknown outcomes | On transport/timeout exceptions, run the provider lookup in the same error path. If it still cannot confirm the write, persist an `Unknown`/pending claim and return a pending result; do not release the claim or tell the caller to replay the create. See **UNKNOWN OUTCOMES**. |
| 12 | Missing local records | When `/api/my-subscriptions` has no local customer mapping, look up Maxio by the JWT user's own stable ID in `Customer.Reference` before returning an empty list. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `MaxioCustomerMappings`, primary key = authenticated eShop user ID; saved before Maxio create. | Primary-key collision on the pre-call claim insert. | Catch `DbUpdateException`, detach the losing EF entity, and read/recover the existing row before any second create. | `src/PublicApi/Subscriptions/MaxioSubscriptionService.cs` (`EnsureCustomerAsync`); `src/Infrastructure/Identity/AppIdentityDbContext.cs` |
| `Subscriptions.CreateSubscription` | `MaxioSubscriptionClaims`, primary key = SHA-256 of authenticated user ID plus canonical plan handle; saved before Maxio create. | Primary-key collision on the pre-call claim insert. | Catch `DbUpdateException`, detach the losing entity, and resolve the existing claim before any second create. | `src/PublicApi/Subscriptions/MaxioSubscriptionService.cs` (`SubscribeCoreAsync`); `src/Infrastructure/Identity/AppIdentityDbContext.cs` |

For each claim: claim → SDK call → record the returned provider ID/state. On a definite provider refusal, release/mark the claim failed; keep it on an ambiguous connection outcome.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ProductFamilies.ListProductsForProductFamily` | 10 pages at 200 products per page (2,000 products maximum). | Set the PublicApi plan response's `IsTruncated` field when the cap is reached; include it even when returning the collected plans. | `src/PublicApi/Subscriptions/MaxioSubscriptionService.cs` (`ListPlansCoreAsync`); `src/PublicApi/Subscriptions/SubscriptionContracts.cs` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | `eshop-` + SHA-256 of authenticated eShop user ID stored as `Customer.Reference`. If found, persist the Maxio customer ID; if absent/unavailable, leave the customer mapping pending for the worker. | `src/PublicApi/Subscriptions/MaxioSubscriptionService.cs` (`ReconcileCustomerWriteAsync`, `ReconcilePendingCoreAsync`) | No connection-failure injection test was run; sandbox create and reference lookup were exercised. |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | App-generated `Subscription.Reference` unique to user + canonical plan handle. If found, persist ID/state; if absent/unavailable, keep the claim pending for retry/reconciliation. | `src/PublicApi/Subscriptions/MaxioSubscriptionService.cs` (`ReconcileSubscriptionWriteAsync`, `ReconcilePendingCoreAsync`) | No connection-failure injection test was run; sandbox create, repeat, and customer subscription listing were exercised. |

## Assumptions & Blockers

- Assumption: the authenticated JWT's stable user identifier is the eShop user ID used in local records and is hashed to produce Maxio `Customer.Reference`.
- Assumption: the existing application database can hold the customer mapping and unique operation-claim rows. The task's `UseOnlyInMemoryDatabase=true` verification mode loses those records at restart, matching the stated single-run caveat; durable production operation uses the app's persistent database.
- Sandbox verification confirmed plan lookup, a cardless `eshop-pro` subscription, repeat-request reuse, and the subscription in `GET /api/my-subscriptions`. The subscription was created with the site's supported nonautomatic collection method, selected from the `Sites.ReadSite` response.
