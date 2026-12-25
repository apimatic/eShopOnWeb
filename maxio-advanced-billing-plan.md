# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Register the Maxio SDK in PublicApi from validated `Maxio:` settings. Build URLs from the configured site subdomain unless `Maxio:BaseUrl` is set. Reference the SDK project bundled with the installed plugin.
2. Implement `GET /api/subscription-plans` by listing products for the configured product-family handle, walking product pages, and reading the site currency.
3. Implement `POST /api/subscriptions`: validate the requested product handle against step 2, claim a user/customer mapping, reconcile or create the Maxio customer, claim one subscription per user and product, choose the non-card collection method from the site's invoicing mode, then reconcile or create the subscription.
4. Implement `GET /api/my-subscriptions` from the current user's linked Maxio customer.
5. Add JWT identity ID claims and authentication middleware, persistent EF mappings and migration, safe provider error mapping, plus a hosted worker that sweeps pending references; then verify with builds, tests, and sandbox calls.

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Operation | Method signature | Request record and members | Request body model and fields | Response envelope and integration fields | Error | Pagination | Source |
|---|---|---|---|---|---|---|---|
| `client.ProductFamilies.ListProductsForProductFamily` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string (required; family handle is accepted as "handle:<handle>")`; `Page: int = 1`; `PerPage: int = 20, max 200`; optional filters/include fields omitted | none | `MaxioAdvancedBilling.Models.ProductResponse.product` (required) → `MaxioAdvancedBilling.Models.Product`: `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`, `RequestCreditCard`, `RequireCreditCard` (all optional). Site currency comes from `ReadSite` below. Exclude products with `RequireCreditCard == true`; `RequestCreditCard` is deprecated and ignored. | Case A `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString` [404], `TryGetRawError` fallback. | Page/per-page; SDK fetches one page only. | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`; `Models/Product.cs`; `Errors/ListProductsForProductFamilyError.cs` |
| `client.Sites.ReadSite` | `Task<MaxioAdvancedBilling.Models.SiteResponse> ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | none | none | `MaxioAdvancedBilling.Models.SiteResponse.site` (required) → `MaxioAdvancedBilling.Models.Site.Currency`, `RelationshipInvoicingEnabled`, `DefaultPaymentCollectionMethod` (optional) | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Sites.md`; `Models/SiteResponse.cs`; `Models/Site.cs` |
| `client.Customers.CreateCustomer` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (optional in the generated record; set it) | `MaxioAdvancedBilling.Models.CreateCustomerRequest.customer: MaxioAdvancedBilling.Models.CreateCustomer (required)`; required `FirstName`, `LastName`, `Email`; optional `Reference` | `MaxioAdvancedBilling.Models.CustomerResponse.customer` (required) → `MaxioAdvancedBilling.Models.Customer.Id` (optional), `Reference` (optional), `Email` (optional) | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel` [422], `TryGetRawError` fallback | none | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`; `Models/CreateCustomer.cs`; `Models/CustomerResponse.cs`; `Models/Customer.cs`; `Errors/CreateCustomerError.cs` |
| `client.Customers.ReadCustomerByReference` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string (required)` | none | Same `MaxioAdvancedBilling.Models.CustomerResponse.customer` fields as above | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`; `Models/Customer.cs` |
| `client.Customers.ListCustomerSubscriptions` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int (required)` | none | Each `MaxioAdvancedBilling.Models.SubscriptionResponse.subscription` is optional → `MaxioAdvancedBilling.Models.Subscription.Id`, `State`, `ProductPriceInCents`, `Currency`, `CurrentPeriodEndsAt`, `NextAssessmentAt`, `Reference`, `MaxioAdvancedBilling.Models.Product.Handle`, `MaxioAdvancedBilling.Models.Product.Name` (all optional) | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs`; `Models/Product.cs` |
| `client.Subscriptions.CreateSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (optional in the generated record; set it) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.subscription: MaxioAdvancedBilling.Models.CreateSubscription (required)`; `CustomerId: int?`, `ProductHandle: string?`, `Reference: string?`, `PaymentCollectionMethod: MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (set all four) | `MaxioAdvancedBilling.Models.SubscriptionResponse.subscription` (optional) → same subscription fields as `ListCustomerSubscriptions` | Case A `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel` [422], `TryGetRawError` fallback | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`; `Models/CreateSubscription.cs`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs`; `Errors/CreateSubscriptionError.cs` |
| `client.Subscriptions.FindSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string (required)` | none | Same `MaxioAdvancedBilling.Models.SubscriptionResponse.subscription` fields as above | Case A `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent` [404], `TryGetRawError` fallback | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs`; `Errors/FindSubscriptionError.cs` |
| `client.Subscriptions.ReadSubscription` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `SubscriptionId: int (required)` | none | Same `MaxioAdvancedBilling.Models.SubscriptionResponse.subscription` fields as above | Case B `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ReadSubscriptionRequest.cs`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs` |

### Enum values used for no-card enrollment

| Type | Values used | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Invoice = "invoice"` and `Remittance = "remittance"`; choose `Remittance` when `Site.RelationshipInvoicingEnabled` is true, otherwise `Invoice`, so signup does not default to automatic card collection. | `Models/Enums/CollectionMethod.cs`; `Models/Site.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| The requested `ProductHandle` must be one returned from the configured product family, which defines the plans this API offers. | `CreateSubscription` ← `ListProductsForProductFamily` | Before `CreateSubscription`; `SubscribeAsync` checks the complete plan set and declines to create when the requested handle is absent. |

### Client construction, authentication, and server selection

- Use `MaxioAdvancedBilling.MaxioAdvancedBillingClient` with `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = Maxio:ApiKey, Password = "x" }`; the SDK uses Basic auth and its documented password is `x` (`sdk-map.md`, `dotnet-authentication`). Validate the configured API key, subdomain, and product-family handle as nonblank at startup.
- Use `MaxioAdvancedBilling.Servers.ServerEnvironment.Us`. Only the `Production` server group is used by these operations; `Ebb` is unused. The SDK's US base template is `https://{site}.chargify.com`. Set `Production.Us.Site` from `Maxio:Subdomain`; when `Maxio:BaseUrl` exists, assign it verbatim to `Production.Us.BaseUrl`. The SDK distinguishes US/EU hosting, not sandbox/live accounts; development and tests use the supplied sandbox site credentials/subdomain (or an explicit sandbox `Maxio:BaseUrl`).
- `AddMaxioAdvancedBillingClient` registers one singleton SDK client and reads the bound credentials when it is first resolved. Secret rotation takes effect on process restart. Keep the SDK `HttpClient` timeout infinite, SDK attempt timeout 10 seconds, and set pooled connection lifetime to 5 minutes.

### Trap notes

- SDK client and transport registration are coupled to singleton lifetime and per-attempt timeout; DNS pooling can outlive an address change. **MUST load `maxio-advanced-billing:dotnet-client-initialization`**.
- Basic auth requires both credential members; an unset half fails only when an SDK call runs. **MUST load `maxio-advanced-billing:dotnet-authentication`**.
- SDK operations take a single request record and model wrappers are nested; a flattened call or body silently uses the wrong shape. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`**.
- Optional nested response members and open string enums can be absent or unrecognized. **MUST load `maxio-advanced-billing:dotnet-models`**.
- Typed API errors do not cover connection errors, auth configuration errors, or response deserialization failures; reporting an ambiguous write as rejected can lose a real subscription. **MUST load `maxio-advanced-billing:dotnet-error-handling`**.
- SDK retries can resend POSTs on selected statuses, its timeout is per attempt, and its generated idempotency header is not a key. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**.
- Failure-injection verification needs the SDK's `HttpClient` seam and needs to distinguish transport loss from HTTP errors. **MUST load `maxio-advanced-billing:dotnet-testing`**.

## 3. REQUIRED READING (complete before implementation)

- `maxio-advanced-billing:dotnet-getting-started` · SDK map, request shapes, idempotency, sensitivity.
- `maxio-advanced-billing:dotnet-client-initialization` · client registration and lifetime.
- `maxio-advanced-billing:dotnet-authentication` · Basic auth and fail-fast credentials.
- `maxio-advanced-billing:dotnet-calling-endpoints` · SDK request records and endpoint calls.
- `maxio-advanced-billing:dotnet-models` · nested models, nullable values, open enums.
- `maxio-advanced-billing:dotnet-error-handling` · API errors, transport failures, and caller-safe mapping.
- `maxio-advanced-billing:dotnet-configuration-resilience` · URL overrides, retries, timeouts, logging, pagination.
- `maxio-advanced-billing:dotnet-testing` · HTTP stubs and connection-failure verification.

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 4. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | Bind `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle` from `IConfiguration`; reject startup if any is missing or blank. `Maxio:BaseUrl` is optional but must be an absolute URL when supplied. Populate both Basic auth members (`ApiKey`, SDK-required `x`) before constructing the client. |
| 2 | Secret sourcing & rotation | Local secret values come from .NET user-secrets populated from the provided environment. The SDK options are captured once by its singleton on first resolution; rotate by updating the secret source and restarting PublicApi. |
| 3 | Total timeout budget | 60 seconds for an entire HTTP request's Maxio work, enforced with a linked cancellation token around the full service operation. SDK `Timeout = 10s` bounds each attempt only; `HttpClient.Timeout = InfiniteTimeSpan`. |
| 4 | Write-retry ownership | `CreateCustomer` and `CreateSubscription` set `RequestOptions.MaxRetries = 0`; the application owns their reconciliation. SDK default retries remain for GET reads. |
| 5 | Idempotency & ambiguous writes | Neither create request has an idempotency-key member; the SDK's generated `Idempotency-Key` is not trusted. Persist a customer reference and subscription reference, then reconcile via `ReadCustomerByReference` and `FindSubscription` after an ambiguous result. |
| 6 | Observability | Log the PublicApi trace identifier, user ID hash, Maxio reference, operation, and HTTP status at Information/Warning/Error as appropriate. Do not log SDK request/response bodies or provider error text. The mapped Maxio error models expose validation strings, not a provider correlation ID; no provider body correlation ID is copied to logs. |
| 7 | Sensitive data | Customer creation carries first name, last name, and email. Keep `LogRequestBody = false` and use the SDK DI registration's `ILoggerFactory`. Calls use JSON bodies, not form bodies, so no form-key deny-list applies. |
| 8 | Environment selection | `MAXIO_ENVIRONMENT` selects the SDK's supported `Us` or `Eu` server region; sandbox access uses the sandbox API key and site subdomain in that region's server configuration. `Us` derives its API base from the configured subdomain. When set, `Maxio:BaseUrl` is assigned verbatim as the API base override. The SDK has no separate sandbox environment; `Ebb` is unused. |
| 9 | Duplicate prevention under concurrency | Two local primary-key claims (customer by user ID; subscription by a deterministic SHA-256 key of user ID + plan handle) are inserted before provider calls. The EF store rejects a duplicate primary key in SQL Server and InMemory; the duplicate `DbUpdateException` is caught and reconciled without calling Maxio a second time. See DUPLICATE CLAIMS below. |
| 10 | Partial results | Product list is capped at 50 pages × 200 records. `SubscriptionPlanListResponse.IsPartial` tells callers the cap truncated results; subscribe refuses an absent handle when the catalog read is partial. Customer subscriptions are returned by one unpaged operation. |
| 11 | Unknown outcomes | On transport/timeout or unreadable 2xx after either create, query by the deterministic reference. If the lookup confirms a resource, save the mapping and return it. If lookup says not found, keep the claim pending and return 202 “confirmation pending”; POST retries and a hosted worker sweep pending claims every minute, looking up the same reference before considering any create. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `CreateCustomer` | `MaxioCustomerLink` table, primary key `UserId`, inserted before the SDK call. | EF primary-key violation on a concurrent insert. | `DbUpdateException` catch reloads the existing link and reconciles it; no Maxio create follows the rejected claim. Remove the claim on a definite provider validation rejection. | `src/PublicApi/Billing/MaxioBillingService.cs` (`EnsureCustomerAsync`, `ReconcileCustomerOrPendingAsync`) |
| `CreateSubscription` | `MaxioSubscriptionLink` table, primary key is a deterministic SHA-256 key of `(UserId, ProductHandle)`, inserted before the SDK call. | EF primary-key violation on a concurrent insert. | `DbUpdateException` catch reloads the existing link and returns/reconciles it; no duplicate Maxio create follows the rejected claim. Remove the claim on a definite provider validation rejection. | `src/PublicApi/Billing/MaxioBillingService.cs` (`ClaimSubscriptionAsync`, `SubscribeCoreAsync`, `ReconcileSubscriptionOrPendingAsync`) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ListProductsForProductFamily` | 50 pages × `PerPage = 200`. | `SubscriptionPlanListResponse.IsPartial = true`; writes fail closed if an absent plan might be beyond the cap. | `src/PublicApi/Billing/MaxioBillingService.cs` (`GetPlansCoreAsync`, `MaximumPlanPages`, `PageSize`) |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `CreateCustomer` | `ReadCustomerByReference` | Stored deterministic customer reference derived from the authenticated user's ID. | `src/PublicApi/Billing/MaxioBillingService.cs` (`EnsureCustomerAsync`, `TryReadCustomerByReferenceAsync`, `ReconcileCustomerOrPendingAsync`) | Injected `HttpClient` handler test: `tests/PublicApiIntegrationTests/Billing/MaxioBillingServiceAmbiguousWriteTests.cs` (`UnresolvedCustomerCreateDoesNotCreateAgainOnRetry`) records the customer POST then throws `HttpRequestException`; the test asserts the service reads the same reference and never retries the POST. |
| `CreateSubscription` | `FindSubscription` | Stored deterministic subscription reference derived from authenticated user ID and plan handle. | `src/PublicApi/Billing/MaxioBillingService.cs` (`SubscribeCoreAsync`, `TryFindSubscriptionAsync`, `ReconcileSubscriptionOrPendingAsync`) | `tests/PublicApiIntegrationTests/Billing/MaxioBillingServiceAmbiguousWriteTests.cs` (`UnresolvedSubscriptionCreateDoesNotCreateAgainOnRetry`) records the subscription POST then throws `HttpRequestException`; the test asserts the service finds by reference and does not send a second POST. |

## 5. Assumptions & Blockers

- The local plugin SDK source is the required implementation dependency and must stay outside the repo. Its project reference is machine-local to the plugin install path; any CI/deployment build must install the same plugin at a known path or provide an equivalent path override.
- A user may have at most one mapped subscription for the same product handle. The routes do not expose cancellation or resubscription, so this claim key makes a repeated subscribe request idempotent while still allowing subscriptions to different plans.
- The existing Identity user has no first/last-name fields. Customer creation uses the email local part as a first-name fallback and a fixed `Shopper` last name; the email is the account's Identity email.
- Catalog products with `RequireCreditCard` true are excluded because this flow never collects a payment method; the SDK marks `RequestCreditCard` as deprecated and its docs say to ignore it outside legacy hosted pages.
- `UseOnlyInMemoryDatabase=true` loses claims and mappings on restart. SQL Server deployments persist them through the added Identity migration.

## 6. Source labels

Map contracts and source shapes in the table above use the paths named by the bundled SDK map. Application claims, time budgets, page cap, logging, and fallback naming are application decisions (`YOUR CALL — not in the map`).
