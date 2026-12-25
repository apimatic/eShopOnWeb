# Maxio Advanced Billing integration plan

SDK sources below are relative to the plugin’s `sdk/dotnet/` root. Application rows name the implemented code.

## 1. Scope & sequence

| Step | Work and Maxio operations | Source |
| --- | --- | --- |
| 1. Boundary | `PublicApi.csproj` references the plugin source in place; `MaxioGateway` keeps SDK traffic behind the billing service. EF stores claims and provider IDs, not billing state. | Application — `MaxioGateway` |
| 2. Browse | `Sites.ReadSite` and `ProductFamilies.ListProductsForProductFamily` select compatible, current default-price products by configured family handle. No provider IDs, prices, product allowlist, or metered usage are hardcoded. | Application — `MaxioGateway.GetOfferedPlansAsync` |
| 3. Enroll | Validate against the same browse query. For each create, exact provider lookup can adopt an existing match, but only an atomic insert grants permission to issue a POST. Customer keys are shared across a shopper’s plans; enrollment keys are per shopper/plan. | Application — `SubscriptionBilling.EnrollAsync` and `EnsureCustomerAsync` |
| 4. Account | Read the exact namespaced customer and list that customer’s subscriptions, with no email-based or site-wide lookup. Show actual provider price, state and renewal; reject cross-customer responses. | Application — `SubscriptionBilling.ListMySubscriptionsAsync` |
| 5. Recover | Re-read exact references after a potentially dispatched write; a scoped worker rechecks unresolved claim rows without replaying writes. | Application — `SubscriptionBilling.RecoverAsync` and `BillingReconciliationWorker.ExecuteAsync` |
| 6. Verify | Test at the SDK’s HttpClient boundary and exercise the running JWT API against the sandbox. | Application — `SubscriptionBillingTest` and PublicApi README |

| Application surface / convention | Proposal and one exemplar where applicable | Source |
| --- | --- | --- |
| PublicApi browse | JWT-only `GET /api/subscription-plans`; returns `plans` and `isTruncated`. | `SubscriptionEndpoints.AddRoute` |
| PublicApi enroll | JWT-only `POST /api/subscriptions`; accepts `planHandle`, returns `201` created, `200` existing, `202` pending, `400` malformed, `422` unavailable plan or safe `5xx` for upstream failures. | `SubscriptionEndpoints.AddRoute` and `SubscriptionBilling.EnrollAsync` |
| PublicApi account | JWT-only `GET /api/my-subscriptions`; returns fresh `subscriptions` and `pendingPlanHandles`. No existing customer is a normal empty response. | `SubscriptionEndpoints.AddRoute` |
| JWT identity | Require the signed stable `NameIdentifier` and a current account for writes and account reads. Keep existing name and role claims; require deployment-managed signing outside Development. | `IdentityTokenClaimService.GetTokenAsync`, PublicApi `Program` and `SubscriptionEndpoints.AddRoute` |
| Web storefront | Out of scope: all three routes are in PublicApi as requested; cookie storefront and one-time checkout are unchanged. | `SubscriptionEndpoints.AddRoute` |
| EF and hosting | Add SQL migration to the existing `CatalogContext`; use the existing InMemory provider locally. Production replicas must share the durable catalog and identity databases. | `BillingClaimConfiguration.Configure` |

## 2. CONTRACT SHEET

WARNING: Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record’s own, never flat arguments.

WARNING: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

All operations below require Basic auth and use the `Production` server group. The table expands the map signatures with the declaring `Task` return type and SDK namespaces. `required` means the C# `required` modifier unless explicitly described as an endpoint semantic. Request records are not serialized. For case A, the listed `TryGet…` methods return `bool`, narrow a nullable reference payload on success, and have inherited `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` for other statuses. Case B uses `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `MaxioAdvancedBilling.Core.ErrorResponse.RawError` has `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Use the HTTP status on the exception, never derive status from an error string. Source: `sdk-map.md` (Error-handling model and operation defaults).

| Controller property | Method signature | Request record members and request use | Body model and fields used | Response envelope and fields read | Error case / accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `MaxioAdvancedBilling.Api.Sites` / `client.Sites` | `Task<MaxioAdvancedBilling.Models.SiteResponse> ReadSite(MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | No request record. | None. | Site projection below. | B — raw. | None. | `map/operations/Sites.md` |
| `MaxioAdvancedBilling.Api.ProductFamilies` / `client.ProductFamilies` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `ProductFamilyId: string` required, path; exact `handle:<Maxio:ProductFamilyHandle>` or numeric ID per request docs; use the former. `Page: int` not required, default `1`, minimum `1` (`page`); `PerPage: int` not required, default `20`, maximum `200` (`per_page`); `IncludeArchived: bool?` optional (`include_archived`), send `false`. Omit optional `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?` (`date_field`), `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?` (`filter`), `StartDate: DateTimeOffset?` (`start_date`), `EndDate: DateTimeOffset?` (`end_date`), `StartDatetime: DateTimeOffset?` (`start_datetime`), `EndDatetime: DateTimeOffset?` (`end_datetime`), `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?` (`include`). | None. | Array of product wrappers; product projection below. | A — `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` 404 (generated JSON string decoder), raw fallback. | Manually walk `Page`/`PerPage`; no SDK pageable, cursor or total-count envelope. Request source defines paging even though the map entry only lists the parameters. | `map/operations/ProductFamilies.md` |
| `MaxioAdvancedBilling.Api.Customers` / `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string` required, query `reference`; exact unique app customer reference. | None. | Customer projection below; one exact match per remarks. | B — raw; only a confirmed not-found is absence (see `UNVERIFIED`). | None. | `map/operations/Customers.md` |
| `MaxioAdvancedBilling.Api.Customers` / `client.Customers` | `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` not C# required; always set. No other record member. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer`, required. Inner `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string` all required; `Reference (reference): string?` optional in C#, always supply; unique when provided per remarks. Omit address/country/state, locale, CC, tax/business identifiers and the rest of the optional profile. | Customer projection below. | A — `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` 422, raw fallback. | None. | `map/operations/Customers.md` |
| `MaxioAdvancedBilling.Api.Subscriptions` / `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Reference: string?` not C# required; supply the exact enrollment reference, query `reference`. | None. | Subscription projection below; check the reference and confirm ownership before adopting any result. | A — `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError?)` 404, raw fallback. | None. | `map/operations/Subscriptions.md` |
| `MaxioAdvancedBilling.Api.Subscriptions` / `client.Subscriptions` | `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` not C# required; always set. No other record member. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription`, required. Inner `ProductHandle (product_handle): string?` (supplies endpoint-required product instead of `ProductId`); `CustomerId (customer_id): int?` (supplies endpoint-required customer instead of `CustomerReference` or `CustomerAttributes`); `Reference (reference): string?` (always send); `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (send site-compatible non-card method). None of these four inner fields is marked `required`. Omit price-point ID/handle and custom price (default plan price), nested customer create, offers/coupons, all payment profile/card/bank fields and payment agreements, components, currency override, import/calendar dates and deferred signup. The generated defaults on `DeferSignup` and `DunningCommunicationDelayEnabled` are `false`; do not opt in. | Subscription projection below. | A — `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` 422, raw fallback. | None. | `map/operations/Subscriptions.md` |
| `MaxioAdvancedBilling.Api.Customers` / `client.Customers` | `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>> ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `CustomerId: int` required, path `customer_id`; positive resolved provider customer ID, never a caller-controlled value. | None. | Array of subscription wrappers; subscription projection below. Remarks say all subscriptions of the customer; `Product` can be null on productless subscriptions. | B — raw. | None (no paging inputs). | `map/operations/Customers.md` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| POST `planHandle` must exactly identify a current, eligible plan returned by the configured family’s browse query. | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionBilling.EnrollAsync` calls `MaxioGateway.GetOfferedPlansAsync`, then checks the exact canonical handle against a complete result before issuing either create. |

### Declaring shapes and behavioral detail

| Applies to | Exact fields (wire names) or contract detail | Source |
| --- | --- | --- |
| Site envelope | `MaxioAdvancedBilling.Models.SiteResponse.Site (site): MaxioAdvancedBilling.Models.Site`, required. | `src/MaxioAdvancedBilling/Models/SiteResponse.cs` |
| Site projection | `MaxioAdvancedBilling.Models.Site`: `Subdomain (subdomain): string?`, `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`, `DefaultPaymentCollectionMethod (default_payment_collection_method): string?`, `Test (test): bool?`; all optional. | `src/MaxioAdvancedBilling/Models/Site.cs` |
| Product envelope | `MaxioAdvancedBilling.Models.ProductResponse.Product (product): MaxioAdvancedBilling.Models.Product`, required. | `src/MaxioAdvancedBilling/Models/ProductResponse.cs` |
| Product projection | `MaxioAdvancedBilling.Models.Product`: `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `InitialChargeInCents (initial_charge_in_cents): long?`, `TrialPriceInCents (trial_price_in_cents): long?`, `TrialInterval (trial_interval): int?`; all optional. Use handle rather than ID. | `src/MaxioAdvancedBilling/Models/Product.cs` |
| Customer envelope | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer`, required. | `src/MaxioAdvancedBilling/Models/CustomerResponse.cs` |
| Customer projection | `MaxioAdvancedBilling.Models.Customer.Id (id): int?`, `Reference (reference): string?`; both optional. No PII from this model enters a public DTO. | `src/MaxioAdvancedBilling/Models/Customer.cs` |
| Subscription envelope | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?`, **not** required. | `src/MaxioAdvancedBilling/Models/SubscriptionResponse.cs` |
| Subscription projection | `MaxioAdvancedBilling.Models.Subscription`: `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?`, `Product (product): MaxioAdvancedBilling.Models.Product?` (use name/handle/interval), `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `Currency (currency): string?`, `ProductPriceInCents (product_price_in_cents): long?` (actual subscribed recurring amount, can differ from the current product price, including when the subscribed price differs from today’s default), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` (next regularly scheduled billing boundary), `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (payment attempt/retry date, not interchangeable with regular billing). All optional. Do not substitute the catalog price. | `src/MaxioAdvancedBilling/Models/Subscription.cs` |
| Customer 422 payload | `MaxioAdvancedBilling.Models.CustomerErrorResponseModel.Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`, optional. No declared error-body correlation ID. | `src/MaxioAdvancedBilling/Models/CustomerErrorResponseModel.cs` |
| Customer 422 union | `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse.TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)`, `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)`; `MaxioAdvancedBilling.Models.CustomerError.Customer (customer): string?` (`src/MaxioAdvancedBilling/Models/CustomerError.cs`). Treat null/unknown as unclassified; do not log contents. | `src/MaxioAdvancedBilling/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| Subscription 422 payload | `MaxioAdvancedBilling.Models.ErrorListResponseModel.Errors (errors): IReadOnlyList<string>`, required. No declared error-body correlation ID. | `src/MaxioAdvancedBilling/Models/ErrorListResponseModel.cs` |
| Family GET | GET `/product_families/{product_family_id}/products.json`; request semantics including `handle:` selector and page limits in `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`. | `src/MaxioAdvancedBilling/Api/ProductFamilies.cs` |
| Customer wire and uniqueness | POST `/customers.json` (JSON); the remarks guarantee one customer per supplied reference. GET `/customers/lookup.json` with `reference` is exact; GET `/customers/{customer_id}/subscriptions.json` is customer-scoped. | `src/MaxioAdvancedBilling/Api/Customers.cs` |
| Subscription wire | POST `/subscriptions.json` (JSON); GET `/subscriptions/lookup.json` with `reference`. Payment data requirements vary with product options; the remarks mention a 3DS 422 with an action link, so 422 is not a universal proof of simple validation rejection. No reference uniqueness guarantee is declared for this create. | `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |
| Site wire | GET `/site.json`; no input. | `src/MaxioAdvancedBilling/Api/Sites.cs` |

| Topic | Contract or defensive directive | Source |
| --- | --- | --- |
| Offer suitability and collection method | Exclude products known to require trial/setup/payment profile. Select `Remittance` for Relationship Invoicing, `Invoice` for legacy statements; if no flag, accept only a compatible explicit default. | `MaxioGateway.GetOfferedPlansAsync` and `PaymentMethod` |
| Sandbox readiness | Development enrollment requires `Site.Test == true`, matching `Site.Subdomain` and populated `Site.Currency`. Live sandbox confirmed both offered products and no-payment creation. | `SubscriptionBilling.EnrollAsync` |
| Reference mechanics | Live sandbox verified 404 on new references and exact reference readback after creation. Missing/mismatched owner or ID is not permission to dispatch; a 404 cannot resolve an ambiguous write. | `MaxioGateway.LookupAsync`, `CustomerId`, `ValidateEnrollment` |
| Account mapping | Map actual subscription cents/currency, provider state and `CurrentPeriodEndsAt`; preserve null and unknown state. | `MaxioGateway.Map` |

### Enum values actually needed

| Fully-qualified type | Generated members → wire values | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Automatic` → `automatic`; `Remittance` → `remittance`; `Prepaid` → `prepaid`; `Invoice` → `invoice`. Use `Remittance` or `Invoice` only. | `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day` → `day`; `Month` → `month`. Open enum; do not mislabel an unknown unit as monthly. | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending` → `pending`; `FailedToCreate` → `failed_to_create`; `Trialing` → `trialing`; `Assessing` → `assessing`; `Active` → `active`; `SoftFailure` → `soft_failure`; `PastDue` → `past_due`; `Suspended` → `suspended`; `Canceled` → `canceled`; `Expired` → `expired`; `Paused` → `paused`; `Unpaid` → `unpaid`; `TrialEnded` → `trial_ended`; `OnHold` → `on_hold`; `AwaitingSignup` → `awaiting_signup`. Open enum; its `Match` otherwise arm gets the raw value. App claim status is separate from this provider state. | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |

### Client construction, auth & server nodes

| Item | Contract | Source |
| --- | --- | --- |
| Identity and reference | APIMatic source, spec `1.0`, SDK project targets `net10.0` and `netstandard2.0`, C# 14 for the generated library. No existing Maxio ref in Infrastructure. Do not copy SDK source or replace it with an unrelated package. CI/other developers must provision the same plugin SDK, and re-point the local project reference if its install path differs. | `sdk-map.md` |
| Construction | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)` is the sole constructor. SDK helper `AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>? configure = null)` returns `IHttpClientBuilder`; it registers a named `HttpClient` with infinite `Timeout`, and options are constructed in its singleton factory. | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Auth | Explicit `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth: MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials?`, with required `Username: string` = configured API key and required `Password: string` = literal `x`. No SDK env fallback or `BasicAuthProvider` used by this integration. | `sdk-map.md` |
| SDK server nodes | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` default and `.Eu`. `Server.Production.Us`: `https://{site}.chargify.com`; `Server.Production.Eu`: `https://{site}.ebilling.maxio.com`. `Server.Ebb.Us` and `.Eu`: `https://events.chargify.com/{site}`. Each node has `Site` (default `"subdomain"`) and `BaseUrl`; only selected group/environment resolves. No SDK `Sandbox` enum; all scoped calls use `Production`, not `Ebb`. | `sdk-map.md` |
| Options that govern this scope | `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.Timeout: TimeSpan` defaults to 100 seconds per attempt; `.Retry: MaxioAdvancedBilling.Core.Configuration.RetryOptions`; `.Logging: MaxioAdvancedBilling.Core.Configuration.LoggingOptions`; `MaxioAdvancedBilling.Core.RequestOptions.MaxRetries: int?` and `.Timeout: TimeSpan?` are per-call overrides. | `src/MaxioAdvancedBilling/MaxioAdvancedBillingClientOptions.cs` |

## 3. Trap notes

| Step | Hazard and consequence |
| --- | --- |
| 1 · client registration | Choosing the wrong lifetime for the generated client and its transport can strand DNS connections or prevent the expected options/credentials from taking effect · **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| 1 · configuration | Misreading which Basic credential each field carries or which source wins becomes a startup or first-call authentication outage · **MUST load maxio-advanced-billing:dotnet-authentication** |
| 1–5 · transport | The scope of an SDK timeout, which errors can resend a POST, and which server node actually resolves can defeat the deadline, duplicate a write or hit the wrong site · **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 2–5 · operations | Confusing the request record with its JSON body, or treating an array of wrappers as inner models, breaks the call or projection · **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| 2–5 · models | Making nullable data required by inference, overlooking an open enum or assuming one 422 union shape silently changes a shopper-facing result or recovery decision · **MUST load maxio-advanced-billing:dotnet-models** |
| 3–5 · error boundary | A catch that sees only the typed status arm misses the SDK failures that leave a provider write’s outcome unknown · **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 6 · verification | Mocking only the service result can miss a re-sent POST, a wrong JSON envelope, or a lost-response path that never reconciles · **MUST load maxio-advanced-billing:dotnet-testing** |

## 4. REQUIRED READING

Load all of these before implementation starts.

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-getting-started` | SDK reference and map lookups throughout |
| `maxio-advanced-billing:dotnet-client-initialization` | Shared DI and transport ownership |
| `maxio-advanced-billing:dotnet-authentication` | Basic credentials and fail-fast binding |
| `maxio-advanced-billing:dotnet-configuration-resilience` | Server selection, deadlines, retry, logging, pagination and unknown outcomes |
| `maxio-advanced-billing:dotnet-calling-endpoints` | SDK calls and request/response boundaries |
| `maxio-advanced-billing:dotnet-models` | Payloads, projection and open shapes |
| `maxio-advanced-billing:dotnet-error-handling` | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |
| `maxio-advanced-billing:dotnet-testing` | Test the on-wire contract, re-send count and recovery using the SDK transport seam |

## 5. PRODUCTION READINESS

| # | Concern | Decision | Source |
| --- | --- | --- | --- |
| 1 | Credential fail-fast | PublicApi binds the exact `Maxio` keys at startup, rejects invalid configuration without logging values, and supports verbatim optional HTTPS (or loopback HTTP) overrides. | `MaxioConfiguration.AddSubscriptionBilling` |
| 2 | Secret sourcing & rotation | Use PublicApi user-secrets locally and a deployment config/secret provider for production. The SDK singleton captures credentials once; restart to rotate. The transport disables redirects and rotates pooled connections. | `MaxioConfiguration.AddSubscriptionBilling` |
| 3 | Total timeout budget | A 20 s linked endpoint budget covers the workflow, with a 4 s SDK attempt timeout and at most one GET retry. A worker re-read gets 10 s per claim. | `SubscriptionEndpoints.ExecuteAsync`, `MaxioConfiguration.AddSubscriptionBilling` and `SubscriptionBilling.ReconcileAsync` |
| 4 | Write-retry ownership | Both SDK POSTs use `MaxRetries = 0`; Basic has no OAuth resend, and no external retry policy exists. | `MaxioGateway.CreateCustomerAsync` and `CreateSubscriptionAsync` |
| 5 | Idempotency & ambiguous writes | Neither operation has a request-record idempotency key. Unique customer reference and subscription lookup reference complement application-owned primary keys. The SDK-generated header is not used for deduplication. | `BillingClaims.Create` and `SubscriptionBilling.RecoverAsync` |
| 6 | Observability | Log operation, status and failure class for upstream issues, the page cap, pending outcomes and worker batch failures. No in-scope error model exposes a correlation ID. | `MaxioGateway.Translate` and `BillingReconciliationWorker.ExecuteAsync` |
| 7 | Sensitive data | Disable SDK/factory request logging, bodies and headers and do not log provider exception messages. No form bodies are sent. | `MaxioConfiguration.AddSubscriptionBilling` and `MaxioGateway.Translate` |
| 8 | Environment selection | Use `Production.Us` with configured site or verbatim base override; `Ebb` and the EU node are not used. No SDK sandbox enum, so Development checks `ReadSite` before writes. | `MaxioConfiguration.AddSubscriptionBilling` and `SubscriptionBilling.EnrollAsync` |
| 9 | Duplicate prevention under concurrency | The existing EF store enforces a PK encoded as an opaque deterministic digest of site, user ID and optional canonical plan. The insert is the only permission to dispatch; persisted provider IDs are concurrency tokens for recovery/deletion. | `BillingClaims.Create` and `TryInsertAsync` |
| 10 | Partial results | Browse returns `isTruncated` at the cap; enrollment refuses incomplete catalogs before provider writes. | `MaxioGateway.GetOfferedPlansAsync` and `SubscriptionBilling.EnrollAsync` |
| 11 | Unknown outcomes | A saved claim with no provider ID is possibly dispatched. Recover immediately if possible, otherwise reconcile read-only in batches of 10 and reschedule misses. After definite refusal and confirmed absence, release. No automatic replay or expiry on a lookup miss. | `SubscriptionBilling.RecoverAsync`, `ReconcileAsync`, and `BillingClaims.ResolveAsync` |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `CatalogContext.BillingClaims`; primary key is derived from site and stable user ID. | SQL Server or InMemory duplicate PK refusal. | `BillingClaims.TryInsertAsync` detaches the insert and verifies the conflicting row. | `BillingClaims.TryInsertAsync` → `MaxioGateway.CreateCustomerAsync` (in `SubscriptionBilling.EnsureCustomerAsync`) |
| `Subscriptions.CreateSubscription` | `CatalogContext.BillingClaims`; primary key includes the canonical plan handle. | SQL Server or InMemory duplicate PK refusal. | `BillingClaims.TryInsertAsync` detaches the insert and verifies the conflicting row. | `BillingClaims.TryInsertAsync` → `MaxioGateway.CreateSubscriptionAsync` (in `SubscriptionBilling.EnrollAsync`/`DispatchEnrollmentAsync`) |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` | 100 per page, cap of 10, with short-page stopping and the workflow deadline. | `SubscriptionPlansResponse.IsTruncated` or a failed request; capped enrollment returns 503. | `MaxioGateway.GetOfferedPlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | Same customer reference, validated against a positive provider ID. | `SubscriptionBilling.EnsureCustomerAsync` catch → `RecoverAsync`; worker `ReconcileAsync`. | `LostCustomerAndSubscriptionResponsesReconcileWithoutResending` |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` | Same enrollment reference, verified against expected customer, product and positive provider ID. | `SubscriptionBilling.DispatchEnrollmentAsync` catch → `RecoverAsync`; worker `ReconcileAsync`. | `LostCustomerAndSubscriptionResponsesReconcileWithoutResending` |

### Verification guide (implementation acceptance)

| Stage | Run and record |
| --- | --- |
| Local configuration | See `src/PublicApi/README.md`. Sandbox values are loaded only into PublicApi user-secrets. |
| Build and deterministic tests | `env -u ASPNETCORE_URLS dotnet test Everything.sln` avoids machine-specific HTTPS redirects inside TestServer. |
| Stub coverage | `SubscriptionBillingTest` exercises JWT, offer eligibility, actual account pricing, owner isolation, duplicate primary-key claims, dropped responses, pending outcomes and no write retries. |
| Actual sandbox — PublicApi | Both seeded price points listed and both plans enrolled without payment capture; anonymous calls refused; invalid handle rejected; concurrent submits yielded one Pro enrollment; replay and account returned the same subscription with price, state and renewal. A different account could not see it. |
| Web | Not modified; no cookie billing endpoint. |
| Provider read-back | The repeated POST exercised the SDK’s exact customer/subscription lookups and the account endpoint called the SDK’s customer-scoped list; one matching subscription was visible. |

## 6. Assumptions & Blockers

| Kind | Item | Source |
| --- | --- | --- |
| Scope | Recurring default plans, no trial/setup/payment capture, component usage, changes or cancellation. | `MaxioGateway.GetOfferedPlansAsync` and `CreateSubscriptionAsync` |
| Scope | One enrollment per shopper and plan handle. Customer creation uses the authenticated account email and neutral name fields. | `BillingClaims.Create` and `MaxioGateway.CreateCustomerAsync` |
| Blockers | None. Live testing used the sandbox; SQL migration can be generated and inspected locally, but SQL Server was not available to execute it. | Application verification |
