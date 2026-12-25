# Maxio Advanced Billing integration plan

## 1. Scope & sequence

1. Register the Maxio .NET client from `Maxio:` configuration in PublicApi, resolve the US production server node for the sandbox site, and fail startup for missing required settings.
2. Add an owned EF subscription claim/mapping store with primary-key claims, then a service that provides catalog products, idempotent Maxio customer resolution, site-architecture-aware enrollment, and account reads.
3. Add JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions` endpoints. The caller's ASP.NET identity supplies the user id and customer data.
4. Verify catalog pagination, provider error paths, duplicate submits, unknown outcomes, build, and the sandbox flow.

## 2. CONTRACT SHEET

Signatures below are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.

Every SDK type is fully qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property · operation | Method signature | Request record and members | Body model and fields | Response envelope and inner fields read | Error case and accessors | Pagination | Source |
|---|---|---|---|---|---|---|---|
| `client.ProductFamilies` · `ListProductsForProductFamily` | `Task<IReadOnlyList<ProductResponse>> ListProductsForProductFamily(ListProductsForProductFamilyRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId:string (required; value is "handle:" + Maxio:ProductFamilyHandle)`, `Page:int (optional, defaults 1)`, `PerPage:int (optional, defaults 20; send 200)`, `IncludeArchived:bool? (optional; send false)`. Leave date filters, `Filter`, and `Include` unset. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; each response has required `Product` (`product`). Read `MaxioAdvancedBilling.Models.Product`: `Id:int? (id)`, `Name:string? (name)`, `Handle:string? (handle)`, `Description:string? (description)`, `PriceInCents:long? (price_in_cents)`, `Interval:int? (interval)`, `IntervalUnit:MaxioAdvancedBilling.Models.Enums.IntervalUnit? (interval_unit)`, `ArchivedAt:DateTimeOffset? (archived_at)`, `RequireCreditCard:bool? (require_credit_card)`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. | Manual 1-based `Page`, max `PerPage=200`; application cap 10 pages and set a public `IsTruncated` field if the tenth page is full. | `map/operations/ProductFamilies.md`; request fields/docs: `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; product envelope/fields: `src/MaxioAdvancedBilling/Models/ProductResponse.cs`, `src/MaxioAdvancedBilling/Models/Product.cs`; operation behavior: `src/MaxioAdvancedBilling/Api/ProductFamilies.cs` (accepts family id or `handle:`-prefixed handle in request docs). |
| `client.Sites` · `ReadSite` | `Task<SiteResponse> ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request record or inputs. | None. | `MaxioAdvancedBilling.Models.SiteResponse` → required `Site`; read `RelationshipInvoicingEnabled:bool? (relationship_invoicing_enabled)` from `MaxioAdvancedBilling.Models.Site`. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | None. | `map/operations/Sites.md`; envelope/site fields: `src/MaxioAdvancedBilling/Models/SiteResponse.cs`, `src/MaxioAdvancedBilling/Models/Site.cs`; operation behavior: `src/MaxioAdvancedBilling/Api/Sites.cs`. |
| `client.Customers` · `ReadCustomerByReference` | `Task<CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference:string (required; stable eShop user reference)`. | None. | `MaxioAdvancedBilling.Models.CustomerResponse` has required `Customer` (`customer`); use its provider `Id` and `Reference`. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; use `StatusCode` to distinguish lookup 404 from other failures. | None. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`; `src/MaxioAdvancedBilling/Models/Customer.cs`; `src/MaxioAdvancedBilling/Api/Customers.cs`. |
| `client.Customers` · `CreateCustomer` | `Task<CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: optional `Body:MaxioAdvancedBilling.Models.CreateCustomerRequest?`; set it. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer` is required (`customer`), type `MaxioAdvancedBilling.Models.CreateCustomer`; set required `FirstName:string (first_name)`, `LastName:string (last_name)`, `Email:string (email)`, plus `Reference:string? (reference)` to the stable eShop user reference. | `MaxioAdvancedBilling.Models.CustomerResponse` → required `Customer`; persist its `Id`/`Reference`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. | None. | `map/operations/Customers.md`; request/body: `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomerRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`; response: `src/MaxioAdvancedBilling/Models/CustomerResponse.cs`, `src/MaxioAdvancedBilling/Models/Customer.cs`; operation remarks: `src/MaxioAdvancedBilling/Api/Customers.cs` (reference is the app's unique customer identity; only one customer per reference). |
| `client.Subscriptions` · `FindSubscription` | `Task<SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference:string (required; stable eShop user + plan reference)`. | None. | `MaxioAdvancedBilling.Models.SubscriptionResponse` → nullable `Subscription`; read `Id`, `Reference`, `State`, `ProductPriceInCents`, `NextAssessmentAt`, and `Product` (`Name`, `Handle`, `PriceInCents`, `Interval`, `IntervalUnit`). | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` [404], `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. | None. | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Models/Product.cs`; operation remarks: `src/MaxioAdvancedBilling/Api/Subscriptions.cs` (finds by reference). |
| `client.Subscriptions` · `CreateSubscription` | `Task<SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: optional `Body:MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`; set it. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription` is required (`subscription`), type `MaxioAdvancedBilling.Models.CreateSubscription`; set `ProductHandle:string? (product_handle)`, `CustomerReference:string? (customer_reference)`, `Reference:string? (reference)`, and `PaymentCollectionMethod:MaxioAdvancedBilling.Models.Enums.CollectionMethod? (payment_collection_method)` based on `ReadSite.Site.RelationshipInvoicingEnabled`. Omit `ProductId` because IDs can change on re-seed; omit price-point selectors to use the product's default; omit `PaymentProfileId` because the seeded products do not require a card; omit `CustomerId` and `CustomerAttributes` because the stable customer reference is used. | `MaxioAdvancedBilling.Models.SubscriptionResponse` → nullable `Subscription`; read `Id`, `Reference`, `State:MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents:long?`, `NextAssessmentAt:DateTimeOffset?`, `Product` (name/handle/price/interval). | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` fallback. | None. | `map/operations/Subscriptions.md`; request/body: `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscriptionRequest.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`; response: `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`; operation remarks: `src/MaxioAdvancedBilling/Api/Subscriptions.cs` (product handle or id; customer id or reference; price point optional). |
| `client.Customers` · `ListCustomerSubscriptions` | `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId:int (required; from resolved Maxio customer)`. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each has nullable `Subscription`; read `Id`, `Reference`, `State`, `ProductPriceInCents`, `NextAssessmentAt`, and nested `Product` name/handle/price/interval. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. | No paging inputs or SDK paging helper per operation map. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs`, `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Models/Product.cs`. |

### Cross-operation invariants

| Invariant | Operations | Enforced where |
|---|---|---|
| A submitted product handle must be one of the products offered from the configured product family. | `CreateSubscription` ← `ListProductsForProductFamily` | Subscription service validates against the full catalog before claiming/enrolling; reject unavailable handles. |

### Enum values used

`MaxioAdvancedBilling.Models.Enums.SubscriptionState` is returned to shoppers; do not make access decisions based on an unrecognized string. Known values: `Pending=pending`, `FailedToCreate=failed_to_create`, `Trialing=trialing`, `Assessing=assessing`, `Active=active`, `SoftFailure=soft_failure`, `PastDue=past_due`, `Suspended=suspended`, `Canceled=canceled`, `Expired=expired`, `Paused=paused`, `Unpaid=unpaid`, `TrialEnded=trial_ended`, `OnHold=on_hold`, `AwaitingSignup=awaiting_signup`; preserve unknown values. Source: `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs`.

`MaxioAdvancedBilling.Models.Enums.CollectionMethod` request values: `Invoice=invoice` for legacy Statements Architecture and `Remittance=remittance` for Relationship Invoicing Architecture. The service reads `Site.RelationshipInvoicingEnabled` and chooses the matching non-automatic method so plans that do not require a payment method can be subscribed without a card. Source: `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`, `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`.

### Client construction, auth, and server node

- Build one singleton `MaxioAdvancedBillingClient` with explicit `HttpClient` and `MaxioAdvancedBillingClientOptions`; use `BasicAuthCredentials.Username = Maxio:ApiKey`, `Password = "x"` (the SDK map's documented Basic auth password), and `Environment = ServerEnvironment.Us`.
- All scoped operations, including `ReadSite`, use server group `Production`. Map template is `https://{site}.chargify.com`; set `Server.Production.Us.Site = Maxio:Subdomain`. If `Maxio:BaseUrl` is nonblank, set the Production/US `BaseUrl` override to that value verbatim instead of deriving the base address from the subdomain. SDK source: `sdk-map.md` Servers & auth; `src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs`.
- SDK environments are `ServerEnvironment.Us` and `.Eu`, not a sandbox enum. Sandbox is selected by the provided sandbox subdomain/base URL; this app uses US `Production` calls. No scoped operation uses the `Ebb` server group.
- Required configuration is exactly `Maxio:ApiKey`, `Maxio:Subdomain`, and `Maxio:ProductFamilyHandle`; `Maxio:BaseUrl` is optional. Never add catalog IDs or credential values as defaults.

## 3. Trap notes

- Step 1: client settings and DI lifetime can change credential capture and deployment behavior. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Step 1: Basic auth fields and credential validation have SDK-specific failure modes. **MUST load maxio-advanced-billing:dotnet-authentication**
- Steps 2–3: generated request wrappers and endpoint calls have request construction and call semantics hazards. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Steps 2–3: response enum/record fields and nullability affect public response mapping. **MUST load maxio-advanced-billing:dotnet-models**
- Steps 2–3: typed errors, raw errors, connection failures, and deserialization failures differ. **MUST load maxio-advanced-billing:dotnet-error-handling**
- Steps 1–3: retries, per-attempt timeout, total request budget, and base URL overrides interact. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Step 4: SDK test seams and provider failure simulation have integration-specific constraints. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

- `maxio-advanced-billing:dotnet-client-initialization` · client setup, step 1.
- `maxio-advanced-billing:dotnet-authentication` · credentials, step 1.
- `maxio-advanced-billing:dotnet-calling-endpoints` · requests and calls, steps 2–3.
- `maxio-advanced-billing:dotnet-models` · SDK model fields, steps 2–3.
- `maxio-advanced-billing:dotnet-error-handling` · all provider error boundaries, steps 2–4.
- `maxio-advanced-billing:dotnet-configuration-resilience` · timeout/retry/base URL behavior, steps 1–3.
- `maxio-advanced-billing:dotnet-testing` · integration verification, step 4.

Hazard: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---:|---|---|
| 1 | Credential fail-fast | Bind `Maxio:ApiKey` from the PublicApi `IConfiguration` and require it, plus `Maxio:Subdomain` and `Maxio:ProductFamilyHandle`, nonblank at host startup; do not defer to an SDK `AuthSchemeException`. |
| 2 | Secret sourcing & rotation | Load sandbox credentials from environment into PublicApi .NET user-secrets; do not commit values. Register one singleton client/options instance when first resolved; rotation takes effect after PublicApi restarts. `Maxio:BaseUrl` is optional configuration, not a secret. |
| 3 | Total timeout budget | Enforce a 45-second end-to-end linked cancellation deadline around each service operation; cap each SDK attempt at 15 seconds. The map says SDK `Timeout` is per attempt. |
| 4 | Write-retry ownership | The SDK can retry POST on 408, 425, 429, and 503, but `CreateCustomer` and `CreateSubscription` pass `RequestOptions.MaxRetries=0`, so neither write is resent. Scoped GET reads use the SDK's default retry behavior. |
| 5 | Idempotency & ambiguous writes | Neither POST request record has a real idempotency member; the SDK's fresh `Idempotency-Key` header is not a provider key. Customer creation uses deterministic customer `Reference` plus `ReadCustomerByReference`; subscription creation uses deterministic per-user/per-product `Reference` plus `FindSubscription`. On ambiguous connection result, retain an `Unknown` claim and re-read; never repeat the create if the lookup is still 404. |
| 6 | Observability | The service logs successful customer/subscription creation at Information and inconclusive reference reconciliation at Warning, with deterministic hashed references; it does not log customer payloads, provider response bodies, or credentials. SDK logging is explicitly disabled with `NullLoggerFactory`. No provider correlation-id field is consumed. |
| 7 | Sensitive data | Customer request includes first name, last name, and email. Keep SDK request body logging off, set an explicit logger factory, and never include customer payload/error bodies in diagnostics. |
| 8 | Environment selection | Scoped calls, including `ReadSite`, resolve through `Production` only. Use `ServerEnvironment.Us` with the sandbox site subdomain; `Maxio:BaseUrl` overrides the Production/US base URL verbatim. `Ebb` is not used. The SDK defines US/EU, not a sandbox enum. |
| 9 | Duplicate prevention under concurrency | See `DUPLICATE CLAIMS`: own EF rows keyed by primary key per eShop user and per user/product; primary key rejects duplicate reservations even with EF InMemory. The requested InMemory development mode loses claims/mappings on process restart; durable production deployments use the normal database provider/migration. |
| 10 | Partial results | See `PAGED READS`: plan catalog cap is 10 pages × 200 products; `IsTruncated=true` signals the public response may be partial. |
| 11 | Unknown outcomes | See `UNKNOWN OUTCOMES`: resolve writes via their deterministic Maxio reference, retain unknown reservation if provider lookup cannot confirm the write. |

### DUPLICATE CLAIMS

| Write | Where claim is stored | What rejects second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `CreateCustomer` for eShop user | EF claim/mapping row keyed by app user id | Store primary-key constraint | `DbUpdateException`/`ArgumentException` catch re-reads the existing claim and blocks another create | `AcquireCustomerClaimAsync` (`MaxioCustomerLinks.Add` + `SaveChangesAsync`) → `Customers.CreateCustomer` (`CreateCustomer` call in `EnsureCustomerAsync`). |
| `CreateSubscription` for app user + product handle | EF enrollment row keyed by app user id and product handle | Store composite primary-key constraint | `DbUpdateException`/`ArgumentException` catch re-reads the existing claim and blocks another create | `AcquireSubscriptionClaimAsync` (`MaxioSubscriptionClaims.Add` + `SaveChangesAsync`) → `Subscriptions.CreateSubscription` (`CreateSubscription` call in `SubscribeCoreAsync`). |

### PAGED READS

| Read | What caps it | How caller learns answer was cut short | Where in the code |
|---|---|---|---|
| `ListProductsForProductFamily` | Provider page size max 200; local cap 10 pages | Public response has `IsTruncated=true` when the last allowed page has 200 items | `GetPlansCoreAsync` sets `isTruncated=true` on the tenth full page and returns it in `SubscriptionPlansDto`. |

### UNKNOWN OUTCOMES

| Write | Operation re-read with | Reference searched by | Where in the code | Test that fails the connection |
|---|---|---|---|---|
| `CreateCustomer` | `ReadCustomerByReference` | Stable eShop user reference | `CreateCustomer` catches `SdkConnectionException` → `ReconcileCustomerWriteAsync` → `ReconcileCustomerReferenceAsync`; inconclusive lookup sets the claim to `Unknown`. | `MaxioSubscriptionUnknownOutcomeTests.LostCustomerCreateRemainsUnknownAndCannotCreateADuplicate`. |
| `CreateSubscription` | `FindSubscription` | Stable eShop user + product reference | `CreateSubscription` catches `SdkConnectionException` → `ReconcileSubscriptionWriteAsync` → `ReconcileSubscriptionReferenceAsync`; inconclusive lookup sets the claim to `Unknown`. | `MaxioSubscriptionUnknownOutcomeTests.LostSubscriptionCreateRemainsUnknownAndCannotCreateADuplicate`. |

## 6. Assumptions & Blockers

- Assumption: the API lets each eShop user have at most one subscription to a given plan through this route; the deterministic subscription reference is scoped to that user and plan, so distinct plans remain independently enrollable.
- Sandbox targeting uses the sandbox site's supplied subdomain (and optional configured base URL) with the SDK's US server environment. No SDK `Sandbox` environment member exists in the map.
- The repository's `UseOnlyInMemoryDatabase=true` mode is explicitly ephemeral. It supports within-process duplicate claims, while restart durability requires the normal configured database and its schema migration.
- No Maxio operation blocker: the map has site-read, customer-reference lookup, family-product listing by handle, subscription lookup by reference, create customer/subscription, and list customer subscriptions.

## 7. Source labels

Every SDK contract row cites the map operation page and/or the map-named SDK source file. Decisions about the app-owned EF claims, catalog cap, response shape, and timeout budget are application decisions, not Maxio contract claims. No live-traffic-only contract is asserted.

