# Maxio Advanced Billing — eShopOnWeb integration plan

## 1. Scope & sequence

| Order | Deliverable | Maxio operations |
| --- | --- | --- |
| 1 | Reference the reached plugin SDK from PublicApi and validate configuration at startup. Keep Maxio behind `MaxioBilling` and use eShop-owned HTTP DTOs. | `ReadSite` for sandbox preflight, site identity and catalog currency. |
| 2 | Implement the same eligible-plan query for `GET /api/subscription-plans` and server-side POST validation. Existing catalog, basket, order and checkout behavior stays separate. | `ListProductsForProductFamily` directly by configured `handle:<family>`; no family-ID lookup or site-wide product search. |
| 3 | Migrate `CatalogContext`; implement durable claims, conditional state transitions, typed error translation and recovery. `POST /api/subscriptions` takes `productHandle` only; derive customer identity from the authenticated principal. | `ReadCustomerByReference` → `CreateCustomer` when absent; `FindSubscription` → `CreateSubscription` when absent and eligible. Both lookups are reused to reconcile ambiguous writes. |
| 4 | `GET /api/my-subscriptions` reads current Maxio facts, with separate pending enrollment summaries from local state. The shopper account view is the requested JWT-authenticated PublicApi endpoint; no storefront UI or cookie bridge. | `ReadCustomerByReference`, `ListCustomerSubscriptions`; `FindSubscription` for pending enrollments only. |
| 5 | Build/test, exercise PublicApi and the real sandbox, and hand over exact reproduction steps and observed results. | Reads and the two creates only; do not reseed, meter, amend, purge or cancel provider records. |

### Repository patterns

| Pattern | Exemplar |
| --- | --- |
| Register a MinimalApi.Endpoint route with explicit JWT scheme, response metadata and tags; omit catalog Administrator restriction for shoppers | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Issue JWT for a username resolved through Identity; current token has `ClaimTypes.Name`, not an emitted account ID | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Scoped business interface, host-independent | `src/ApplicationCore/Interfaces/IOrderService.cs` |
| EF configurations from Infrastructure assembly | `src/Infrastructure/Data/CatalogContext.cs` |
| SQL migration at startup already exists; add the billing migration and snapshot, and apply as a deployment step for multi-instance SQL | `src/Infrastructure/Data/CatalogContextSeed.cs` |
| SQL Server vs process-local in-memory context registration | `src/Infrastructure/Dependencies.cs` |
| Authorized MVC account controller and views | `src/Web/Controllers/OrderController.cs` |
| Authenticated account navigation | `src/Web/Views/Shared/_LoginPartial.cshtml` |
| Server-side configured API origin | `src/Web/HealthChecks/ApiHealthCheck.cs` |
| Hosted API tests | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

## 2. CONTRACT SHEET

WARNING: Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record’s own, never flat arguments.
WARNING: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Sources are relative to the plugin’s `sdk/dotnet/` root. In source cells, `src/MaxioAdvancedBilling/` is implicit before `Api/`, `Requests/`, `Models/`, `Errors/` and `Core/`. `required` denotes C# `required`; operationally required values are called out separately. All seven rows use Basic auth and the `Production` server group.

| Client property | Method signature | Request record + members | Body model + fields | Response envelope + fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `Sites` | `Task<MaxioAdvancedBilling.Models.SiteResponse> ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | None | None | `MaxioAdvancedBilling.Models.SiteResponse.Site (site): MaxioAdvancedBilling.Models.Site` required; `Id (id): int?`, `Subdomain (subdomain): string?`, `Currency (currency): string?`, `Test (test): bool?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`, all optional. | B, raw¹ | None | `map/operations/Sites.md`; `Api/Sites.cs`; `Models/SiteResponse.cs`; `Models/Site.cs` |
| `ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, accepts an ID or handle **prefixed `handle:`**. `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` (send `false`), `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?`, `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`: `DateTimeOffset?` each, `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?`; omit unused filters and includes. | None | List of `MaxioAdvancedBilling.Models.ProductResponse` with required `Product (product): MaxioAdvancedBilling.Models.Product`. Read optional `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `RequireBillingAddress (require_billing_address): bool?`, `RequireShippingAddress (require_shipping_address): bool?`, `DefaultProductPricePointId (default_product_price_point_id): int?`. `RequestCreditCard` is a deprecated field, not the eligibility check. | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string? value)` [404], plus raw fallback¹. A 404 is a family/config error, not an empty catalog. | Manual 1-based `Page`/`PerPage`; request defaults and empty-page termination are documented in source even though the map block has no pagination bullet. | `map/operations/ProductFamilies.md`; `Api/ProductFamilies.cs`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`; `Models/Product.cs` |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required; wire query `reference`. Exact unique-reference lookup. | None | Customer² | B, raw¹ | None | `map/operations/Customers.md`; `Api/Customers.cs`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; customer shapes² |
| `Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`, optional in generated record, always set here. No caller idempotency-key member. | `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer` required. `FirstName (first_name)`, `LastName (last_name)`, `Email (email)`: required `string`; `Reference (reference): string?` always send deterministic app reference; provider documents uniqueness when sent. Omit optional addresses, tax/identifier data, etc. | Customer² | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` [422], plus raw fallback¹. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` (`TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError? value)`, `TryGetListOfString(out IReadOnlyList<string>? value)`, or unknown); no text/body logging. | None | `map/operations/Customers.md`; `Api/Customers.cs`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`; `Models/CreateCustomer.cs`; `Models/CustomerErrorResponseModel.cs`; `Models/AnyOf/ErrorsCustomerErrorResponse.cs`; customer shapes² |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` optional in C#, **always** set; wire query `reference`. Finds a subscription by its reference. | None | Subscription³ | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` [404], plus raw fallback¹. | None | `map/operations/Subscriptions.md`; `Api/Subscriptions.cs`; `Requests/Subscriptions/FindSubscriptionRequest.cs`; subscription shapes³ |
| `Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`, optional in C#, always set here. No caller idempotency-key member. | `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription` required. In inner model send `ProductHandle (product_handle): string?` instead of `ProductId`, `CustomerId (customer_id): int?` from the verified customer instead of `CustomerReference` or `CustomerAttributes`, and `Reference (reference): string?` for lookup; all optional in C# but operationally required here. Send `ProductPricePointId (product_price_point_id): int?` from the listed default when present and positive, never from caller input; omit alternate `ProductPricePointHandle`. Send `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` as `Remittance` (`remittance`) for Relationship Invoicing, otherwise `Invoice` (`invoice`). Omit `PaymentProfileId`, payment attributes, coupons, components, trials and price overrides. | Subscription³ | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` [422], plus raw fallback¹. Payload `Errors (errors): IReadOnlyList<string>` required. The controller also documents a post-authentication 422 containing an action link; do not equate arbitrary 422/malformed bodies with guaranteed non-creation. | None | `map/operations/Subscriptions.md`; `Api/Subscriptions.cs`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`; `Models/CreateSubscription.cs`; `Models/ErrorListResponseModel.cs`; `Models/Enums/CollectionMethod.cs`; subscription shapes³ |
| `Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required; only from customer lookup, never caller input. | None | List of Subscription³. Method remarks say all subscriptions belonging to the customer; product may be null for component-only subscriptions. | B, raw¹ | No page inputs or SDK paging helper. | `map/operations/Customers.md`; `Api/Customers.cs`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs`; subscription shapes³ |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller’s `productHandle` must be a canonical eligible handle returned from the configured family. No arbitrary site-wide product, archive, payment/address-required product, or component-only signup. The optional default price point is also taken from that same product record. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionEnrollment.SubscribeAsync` checks the canonical handle from `MaxioBilling.ListEligiblePlansAsync`, shared with `SubscriptionEnrollment.ListPlansAsync`. Require a complete allowlist for new enrollment; never substitute a product lookup by handle. Replay of an already-recorded enrollment is a read, not a new write. |

¹ Case B: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. Raw fallback for Case A is `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)`. `MaxioAdvancedBilling.Core.ErrorResponse.RawError`: `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Use HTTP status and safe metadata; do not expose payloads. Source: `sdk-map.md` and `Core/ErrorResponse/RawError.cs`, `Core/Exceptions/ApiException.cs`.

² `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer` required. Inner `Id (id): int?` and `Reference (reference): string?` are optional; enforce positive ID and exact reference before using them. Source: `Models/CustomerResponse.cs`, `Models/Customer.cs`.

³ `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?` optional. Inner fields used, all optional: `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?` (read `Id`, `Reference`), `Product (product): MaxioAdvancedBilling.Models.Product?` (read `Name`, `Handle`, `Interval`, `IntervalUnit`), `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?` (recurring subscribed price, may differ from catalog), `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (next payment attempt including retries), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` (regularly scheduled attempt). Display the provider’s next assessment as next billing, labelled as next attempt when applicable; do not infer a date for terminal or missing data or invent a price. Source: `Models/SubscriptionResponse.cs`, `Models/Subscription.cs`, `Models/Product.cs`, `Models/Customer.cs`.

### Enum values in use

| Type | C# member → wire value | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day` → `day`; `Month` → `month`. Reject unsupported intervals for new offers; preserve or label unknown values on reads. | `Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending` → `pending`, `FailedToCreate` → `failed_to_create`, `Trialing` → `trialing`, `Assessing` → `assessing`, `Active` → `active`, `SoftFailure` → `soft_failure`, `PastDue` → `past_due`, `Suspended` → `suspended`, `Canceled` → `canceled`, `Expired` → `expired`, `Paused` → `paused`, `Unpaid` → `unpaid`, `TrialEnded` → `trial_ended`, `OnHold` → `on_hold`, `AwaitingSignup` → `awaiting_signup`. Carry wire state without a closed enum assumption. | `Models/Enums/SubscriptionState.cs` |

### Client / auth / server / wire facts

| Item | Contract | Source |
| --- | --- | --- |
| Reference & construction | Local project `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, generated spec 1.0, C# 14, `net10.0` + `netstandard2.0`.NET 8 consumers use the compatible `netstandard2.0` target. No SDK copy or public NuGet dependency. `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)` or `AddMaxioAdvancedBillingClient`; the DI singleton builds options when first resolved. Toolchains and CI must place the reached plugin source at the referenced location or provide its path via an MSBuild property. | `sdk-map.md`; `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs`; SDK project above |
| Auth | `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth` gets `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with required `Username` = API key and required `Password` = literal `x`. Set explicitly; no SDK credential environment fallback is part of the app. | `sdk-map.md`; `Core/Authentication/Basic/BasicAuthCredentials.cs` |
| Server nodes | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) and `.Eu`. `Production`: US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`; `Ebb`: both `https://events.chargify.com/{site}`. Each `{site}` defaults to `subdomain`. Configure only `Server.Production.Us.Site`, and if supplied `Server.Production.Us.BaseUrl` using the configured string verbatim; no `/api`, region inference, path rewriting or alternate server fallback. `Ebb` is not called. | `sdk-map.md` |
| HTTP for stubs | `GET /site.json`, `GET /product_families/{product_family_id}/products.json`, `GET /customers/lookup.json?reference=…`, `POST /customers.json`, `GET /subscriptions/lookup.json?reference=…`, `POST /subscriptions.json`, `GET /customers/{customer_id}/subscriptions.json`. Both generated create calls emit a fresh GUID `Idempotency-Key`; neither request record exposes a caller-controlled key. | `Api/Sites.cs`; `Api/ProductFamilies.cs`; `Api/Customers.cs`; `Api/Subscriptions.cs` |
| User/customer mapping | `IdentityTokenClaimService` emits the immutable user ID; `BillingEndpoint.ForShopperAsync` resolves the live Identity account using `UserManager.GetUserAsync`. `MaxioBilling.CreateCustomerAsync` uses stored email and fixed placeholders `eShop` / `Shopper`. | Application policy |
| Live contracts | Verified site identity, product-family responses, lookup misses and exact references in the sandbox. Default collection returned 422; explicit invoice-based collection passed for both plans without payment profile data. Subscription-reference uniqueness is not assumed. | `Models/Site.cs`; `Models/CreateSubscription.cs`; sandbox verification |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| Client setup | Using the wrong DI lifetime or disposing an injected transport breaks connection reuse. **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| Auth | Confusing the API key and password, or allowing credential fallback, can send the wrong identity or fail at first use. **MUST load maxio-advanced-billing:dotnet-authentication** |
| Calls | Flattening the operation request or reading through the wrong response envelope makes the integration fail or discard results. **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| Models | C# optionality does not imply provider optionality; absent fields and open enums can produce wrong prices or states if treated as defaults. **MUST load maxio-advanced-billing:dotnet-models** |
| Error boundary | A drifted error or success shape can bypass a catch for the generated typed error and lose the write outcome. **MUST load maxio-advanced-billing:dotnet-error-handling** |
| Resilience/privacy | The wrong timeout scope or retry policy can outlive the request or duplicate a charge; logging defaults and capped pages can expose data or imply completeness. **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| Tests | A seam that bypasses the actual SDK transport cannot prove wire shapes, credential placement or whether a POST was sent twice. **MUST load maxio-advanced-billing:dotnet-testing** |

## 4. REQUIRED READING

| Skill | Step |
| --- | --- |
| `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` | Plan gate, map-first fixes and implementation verification. |
| `maxio-advanced-billing:dotnet-getting-started` | Local generated SDK reference and map grounding. |
| `maxio-advanced-billing:dotnet-client-initialization` | SDK DI and transport ownership. |
| `maxio-advanced-billing:dotnet-authentication` | Startup validation and explicit credentials. |
| `maxio-advanced-billing:dotnet-calling-endpoints` | Operation invocation and cancellation. |
| `maxio-advanced-billing:dotnet-models` | Payload construction, nullable shapes and open enums. |
| `maxio-advanced-billing:dotnet-error-handling` | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |
| `maxio-advanced-billing:dotnet-configuration-resilience` | Per-attempt vs total budget, server node, retry policy, paging and logging. |
| `maxio-advanced-billing:dotnet-testing` | Transport stubs and asserting write/recovery sequences. |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | PublicApi is the only billing writer and Maxio credential consumer. Bind exactly `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl` through `IConfiguration`. Validate on startup: nonblank key, valid subdomain and bare nonblank family handle; optional absolute BaseUrl, HTTPS for real traffic. Fail startup for missing/blank required values; never include values in validation errors. Web needs no Maxio secrets. |
| 2 | Secret sourcing & rotation | Development uses existing PublicApi .NET user-secrets, outside the repo; production uses the deployment secret provider through the same binding keys. The DI registration constructs the client options once when the singleton is first resolved; rotate through a controlled restart. No runtime provider that reads these credentials per request. |
| 3 | Total timeout budget | `BillingEndpoint.ForShopperAsync` uses one 25 s linked deadline. SDK attempts have a 4 s bound; reads get up to one retry. `BillingReconciliation` has a separate 25 s budget per batch. |
| 4 | Write-retry ownership | `MaxioBilling.WriteOptions` disables both SDK POST retries. The hosted job only reads. A saved claim is conservatively treated as potentially dispatched. |
| 5 | Idempotency & ambiguity | Neither create has a real request-record key. Customer reference is documented unique and reconciled with `ReadCustomerByReference`; subscription reference is a lookup tag, not a uniqueness guarantee, reconciled with `FindSubscription`. Use deterministic opaque namespace-prefixed references from local Identity ID and, for subscriptions, canonical product handle; include site scope from validated `ReadSite` identity in the claim key and derivation. Hash/encode variable keys into bounded ASCII to avoid PII and SQL collation differences. Store site/user/plan binding and attempt state before any POST. |
| 6 | Observability | `MaxioBilling` logs operation, status and exception type without bodies, paths or credentials. `SubscriptionEnrollment` logs confirmation and unknown writes using an opaque claim reference. No provider correlation field is declared in the scoped errors. |
| 7 | Sensitive data | Customer email/name, returned billing/account metadata, credentials, bearer headers and references are sensitive. Explicit SDK `LoggerFactory` and disable body logging (`LogRequestBody` and response body), and disable header/path/query diagnostics that could contain secrets. Redact Web→API `Authorization` and avoid additional raw HTTP logging. No form payloads are sent, so no form keys need to be added. Never return provider bodies, payment data, Maxio customer IDs, or diagnostic secrets to shoppers. |
| 8 | Environment selection | US and EU are hosting regions, not sandbox modes. Scope uses only the US `Production` node; `Ebb` is untouched in both regions. Test with the supplied sandbox credentials and the configured sandbox subdomain/the configured sandbox family only; verify source environment denotes sandbox and `ReadSite.Site` returns matching subdomain and `Test == true` before any live-test POST. Use HTTPS, normal certificate validation and no cross-origin redirects for provider/API clients. Production points only to the deployment’s explicitly configured site; do not copy sandbox secrets. |
| 9 | Duplicate prevention | Database key insert enforces **claim → SDK write → result** across all PublicApi replicas sharing SQL; EF in-memory supports the same key path within one PublicApi process. Web never independently owns the in-memory billing store. See DUPLICATE CLAIMS. |
| 10 | Partial results | `GET /api/subscription-plans` returns a DTO `{ plans, isPartial }`; cap-triggered `isPartial: true` means absence is not proven. An incomplete catalog blocks new enrollment (`503`). Provider errors are not empty catalogs. Account list has no public page controls on the scoped provider operation. |
| 11 | Unknown outcomes | `SubscriptionEnrollment.EnsureAsync` re-reads after ambiguous writes; if the record is not seen, the persisted claim is the recovery marker. Bounded `ReconcileBatchAsync` and subscription replay re-read by reference and never resend. A lookup miss does not release a claim. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `CatalogContext.BillingClaims`; site + immutable Identity ID encoded as its primary key. Also mapped in EF in-memory. Save before preflight lookup and any SDK create. | Primary-key insert conflict; do not rely on a check-then-act read or an in-memory unique index. Conditional app-managed concurrency token protects state transitions on both providers. | In the customer claim insert helper, catch SQL `DbUpdateException` for SQL Server duplicate-key errors only and in-memory duplicate-key `ArgumentException` at save only; detach failed insert and confirm winning PK with a fresh/no-tracking read. Propagate unrelated storage errors. | `SubscriptionEnrollment.TryClaimAsync` → `MaxioBilling.CreateCustomerAsync` via `EnsureAsync` |
| `Subscriptions.CreateSubscription` | `CatalogContext.BillingClaims`; site + immutable Identity ID + canonical product handle encoded as PK. Also mapped in EF in-memory. After verifying the customer, insert before the subscription POST. | Primary-key insert conflict stops duplicate POST requests; no worker dispatches a POST. | In the claim insert helper, handle SQL duplicate-key/in-memory PK exceptions as above; a loser only reads. | `SubscriptionEnrollment.TryClaimAsync` → `MaxioBilling.CreateSubscriptionAsync` via `EnsureAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 10 requests at `PerPage = 100`, starting page 1, stop on an empty provider page; shared request deadline. At cap without a provably complete read, report partial. | `SubscriptionPlansResponse.IsPartial`. POST uses the same result and returns `503` on partial/unusable catalog. | `MaxioBilling.ListEligiblePlansAsync` → `SubscriptionEnrollment.ListPlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | Exact saved customer reference; require positive ID and matching reference before recording the result. Read before first create as well. | `SubscriptionEnrollment.EnsureAsync` → `MaxioBilling.FindCustomerAsync`; `ReconcileBatchAsync` | `SubscriptionEndpointTests.CustomerConnectionLossIsRecoveredWithoutResending` |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | Exact saved subscription reference; require positive ID, exact reference, matching customer ID and plan handle before recording recovery. Read before first create as well. | `SubscriptionEnrollment.EnsureAsync` → `MaxioBilling.FindSubscriptionAsync`; `ReplayAsync` and `ReconcileBatchAsync` | `SubscriptionEndpointTests.SubscriptionConnectionLossAndDelayedVisibilityRemainPendingWithoutResending` |

### Application boundaries and delivery checks

- `SubscriptionEnrollment.TryClaimAsync` inserts before either create. `EnsureAsync` releases the claim on a failed preflight or a definitive authorization rejection. A crash between claim and send intentionally favors no duplicate over a speculative retry. Local IDs are not used as the source of billing terms.
- `BillingEndpoint` requires JWT. `IdentityTokenClaimService` emits the immutable Identity ID; `ApiTokenSigning` replaces the sample JWT key. The existing Web admin token issuer can share the configured key; no Web subscription UI is part of this API deliverable.
- The sandbox verified both plans, live billing data, replay, simultaneous requests, and account isolation. SQL-only restart/replica properties were not tested against a running SQL Server. Automated tests use a stub behind the bundled SDK transport.
- Follow `src/PublicApi/README.md` for build and reproduction. No card capture, plan mutation, component metering, or sandbox fixture deletion.

## 6. Assumptions & Blockers

- **Enrollment policy:** One enrollment per shopper and product handle; shoppers may hold different plans. Re-enrollment after cancellation, plan changes, metering, payment collection, and dunning actions are outside scope.
- **Sandbox and persistence:** Both seeded plans enrolled without payment details in the sandbox. In-memory Identity and billing state are process-local. Durable claims and recovery across restarts require SQL Server; this workspace cannot demonstrate those SQL-only properties live.
- **Blockers:** No known SDK capability blocks planning. An ambiguous write remains pending until reconciled and is never automatically resent.

## 7. Source labels

| Label | Meaning |
| --- | --- |
| Map path or map-named source path | SDK contract read in the reached SDK. |
| `UNVERIFIED` | Only live traffic can settle the point; enforce the defensive directive in that row until verified. |
| Application policy | Decisions are recorded with the implementing member. |
