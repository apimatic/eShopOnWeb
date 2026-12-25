# Maxio Advanced Billing — eShopOnWeb subscription plan

## 1. Scope & sequence

Implemented. Add a JWT shopper capability in `src/PublicApi`; do not alter Catalog → Basket → Order, provision catalog data, collect payment details or enroll components. Maxio owns the catalog, subscriptions and billing facts. Implementation evidence is recorded in §5.

| Step | Work in order | Operations |
| --- | --- | --- |
| 1 | Reference the plugin project in place from Infrastructure; keep generated types behind an ApplicationCore billing interface. Register only in PublicApi. Bind and validate §5 settings. Add a CatalogContext migration for customer links, enrollment links and pre-dispatch claims; no new service dependency. | Client setup; no remote writes |
| 2 | Add `SubscriptionEndpoints` using the `IEndpoint` / `AddRoute` / `HandleAsync`, typed responses, tags and explicit bearer-scheme pattern of `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`, without its admin restriction. Authorize **all three** routes. Resolve `ClaimTypes.Name` from the validated token through Identity, use the resulting immutable user ID and account email; deny missing/unresolved identity before billing. Never accept identity, email, customer ID, price or reference from the request. | No billing call for unauthorized requests |
| 3 | `GET /api/subscription-plans` → 200 with `plans` and `isPartial`. Walk the site catalog; select exact configured family handle, non-archived, card-not-required recurring products with usable handle, name, cents and interval. Return handle, name, price in cents and cadence. No fixed IDs, prices or implicit plan default. | `ListProducts` |
| 4 | `POST /api/subscriptions` → validate `productHandle` against the same fresh offer set **before any write**. Resolve or recover the customer by deterministic reference. Acquire the local claim before looking up the customer. Create only on confirmed absence; persist the verified link. | `ListProducts` → `ReadCustomerByReference` → conditional `CreateCustomer` |
| 5 | Resolve enrollment by deterministic reference, verify ownership and plan. On confirmed absence with no outstanding claim, claim, create once and persist result. Return 201 for new or 200 for recovered/replayed enrollment, with the same subscription DTO as step 6. In-flight or ambiguous → 202 with `pending` and a correlation ID; §5 settles without another POST. | `FindSubscription` → conditional `CreateSubscription`; re-read on uncertainty |
| 6 | `GET /api/my-subscriptions` → 200 with `subscriptions` and pending status. Resolve customer by reference; confirmed absence without pending work → empty, never create. List only this customer's subscriptions, verify ownership and select products of the configured family, including previously enrolled archived plans. Map live provider values, never local price/state snapshots. | `ReadCustomerByReference` → `ListCustomerSubscriptions` |
| 7 | Build, run automated fault and race tests, then verify the three authenticated endpoints against the isolated test site (§5). Record the compiled members/tests in the tracking tables. | All six operations |

## 2. CONTRACT SHEET

**WARNING: Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
**WARNING: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Signatures preserve the map's spelling; the common argument `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions`. Return cells describe the awaited result. `R` = generated `required`; `O` = optional/defaulted in C#, not necessarily omissible for this use. P, C and S expand below. Sources relative to plugin `sdk/dotnet/`; source shorthand `src/` below means `src/MaxioAdvancedBilling/` within that root.

| Controller property | Method signature | Request record + members | Body + fields | Response envelope + fields | Error case + accessors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.Products` | `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Products.ListProductsRequest` all O: `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` set false; omit `IncludeFeatures: bool = false`, `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?`, `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?`, `StartDate, EndDate, StartDatetime, EndDatetime: DateTimeOffset?`, `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?` | None | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → P per item | B | Manual `page`, `per_page` on single responses; stop on empty unfiltered page | `map/operations/Products.md#listproducts` |
| `client.Customers` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest` → `Reference: string R` (query `reference`) | None | `MaxioAdvancedBilling.Models.CustomerResponse` → C | B; no declared not-found arm | None | `map/operations/Customers.md#readcustomerbyreference` |
| `client.Customers` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest` → `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest? O` (send) | `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer R` → `FirstName (first_name), LastName (last_name), Email (email): string R` each; `Reference (reference): string? O` always send | `MaxioAdvancedBilling.Models.CustomerResponse` → C | A `MaxioAdvancedBilling.Errors.CreateCustomerError` 422 `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` + raw fallback | None | `map/operations/Customers.md#createcustomer` |
| `client.Subscriptions` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest` → `Reference: string? O` (query `reference`, always send) | None | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A `MaxioAdvancedBilling.Errors.FindSubscriptionError` 404 `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` + raw fallback | None | `map/operations/Subscriptions.md#findsubscription` |
| `client.Subscriptions` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest` → `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest? O` (send) | `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription R` → `ProductHandle (product_handle): string? O`, `CustomerId (customer_id): int? O`, `Reference (reference): string? O`; also send `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod? O` as `Remittance` | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A `MaxioAdvancedBilling.Errors.CreateSubscriptionError` 422 `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` + raw fallback | None | `map/operations/Subscriptions.md#createsubscription` |
| `client.Customers` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest` → `CustomerId: int R` | None | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → S per item | B | None; all subscriptions for one customer | `map/operations/Customers.md#listcustomersubscriptions` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| Caller `productHandle` must exactly match one unambiguous eligible handle in **this application's configured-family offer set**. No direct lookup or numeric ID substitutes for membership. | `CreateSubscription` ← `ListProducts` | `SubscriptionService.SubscribeAsync` calls the same `MaxioGateway.ListOfferedAsync` as GET before either create. Reject empty, unknown, archived, unsupported or foreign handles; incomplete catalog → unavailable, not permission to write. |
| Customer ID is server-only and must come from the authenticated account's validated customer reference, never a request parameter or stale numeric mapping. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | `MaxioGateway.RequireCustomer` and `SubscriptionService.EnsureAsync` check positive ID, exact reference and link consistency before use. |

### Envelopes, acceptance and errors

| Key | Contract facts and consequences | Source |
| --- | --- | --- |
| P | `MaxioAdvancedBilling.Models.ProductResponse.Product (product): MaxioAdvancedBilling.Models.Product R`. Product fields below are O; use the same product shape inside S. | `src/Models/ProductResponse.cs` |
| P fields | `Name (name), Handle (handle): string?`; `PriceInCents (price_in_cents): long?`; `Interval (interval): int?`; `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`; `ArchivedAt (archived_at): DateTimeOffset?`; `RequireCreditCard (require_credit_card): bool?`; `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?`. Require explicit false for card-free signup. | `src/Models/Product.cs` |
| Family | `MaxioAdvancedBilling.Models.ProductFamily.Handle (handle): string? O`; compare ordinally to `Maxio:ProductFamilyHandle`. Never infer membership from a product name. | `src/Models/ProductFamily.cs` |
| Pages | `Page` minimum 1; no results yields an empty set. Set `PerPage` to 200. Filter **after** deciding whether a raw page was empty; a page with no family matches is not exhaustion. | `src/Requests/Products/ListProductsRequest.cs` |
| C | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer R`. | `src/Models/CustomerResponse.cs` |
| C fields | `Id (id): int? O`, `Reference (reference): string? O`. Require both for a link. | `src/Models/Customer.cs` |
| Customer acceptance | Provided reference must be unique. No nested customer creation on the subscription path. Omit address/country/state, locale, organization, tax/business identifier pairs and VAT fields; no partial identifier data. | `src/Api/Customers.cs` |
| Subscription acceptance | Select `product_handle` not `product_id`, `customer_id` not `customer_reference` or `customer_attributes`. Omit price-point handle/ID, custom/list pricing, components, payment profile, payment details, and trial overrides. The sandbox rejected implicit collection with a payment-method 422; explicit remittance succeeded without card capture. Payment can depend on product settings; do not implement 3DS redirects from error text. | `src/Api/Subscriptions.cs` |
| S | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription? O`. A null inner object is not a successful confirmation. | `src/Models/SubscriptionResponse.cs` |
| S fields | All O: `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?`, `Product (product): MaxioAdvancedBilling.Models.Product?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at), CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`. Subscribed price may differ from catalog. Next assessment includes retries; period end is the regular charge boundary. | `src/Models/Subscription.cs` |
| Productless records | Customer list can contain subscriptions with a null product. Do not dereference, infer a plan, or assert membership from null. | `src/Api/Customers.cs` |
| A/B | A throws `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` with `.Error` and inherited fallback `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` on the error. B throws `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; raw payload has `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Never expose payloads. | `sdk-map.md` |
| Customer 422 | `MaxioAdvancedBilling.Models.CustomerErrorResponseModel.Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse? O`. | `src/Models/CustomerErrorResponseModel.cs` |
| Union | `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError? value)`, `TryGetListOfString(out IReadOnlyList<string>? value)`, `TryGetUnknown(out JsonElement value)`; classify without echoing contents. | `src/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| Customer error arm | `MaxioAdvancedBilling.Models.CustomerError.Customer (customer): string? O`. | `src/Models/CustomerError.cs` |
| Subscription 422 | `MaxioAdvancedBilling.Models.ErrorListResponseModel.Errors (errors): IReadOnlyList<string> R`. | `src/Models/ErrorListResponseModel.cs` |
| Customer miss | Only treat a clean lookup 404 as absence for a previously unlinked account; confirm this status with an unused reference on the isolated test site. Never create on another error, malformed success or disappearance of a previously linked customer; reconcile discrepancies. | Sandbox verified: lookup 404 on first use |
| Missing confirmation | Verify the live response supplies ownership, product, subscribed cents and state. On missing essential confirmation re-read by reference; keep unresolved writes pending. Preserve null dates, absent currency and unknown states; never substitute current catalog price, a guessed currency or a computed renewal. | Sandbox verified: create, lookup and list returned those fields |

### Enums needed

| Type | Members → wire values | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Remittance` → `remittance` for card-free invoice collection | `src/Models/Enums/CollectionMethod.cs`, `src/Models/CreateSubscription.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day` → `day`, `Month` → `month`; open string, do not offer unknown cadence. | `src/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending` → `pending`, `FailedToCreate` → `failed_to_create`, `Trialing` → `trialing`, `Assessing` → `assessing`, `Active` → `active`, `SoftFailure` → `soft_failure`, `PastDue` → `past_due`, `Suspended` → `suspended`, `Canceled` → `canceled`, `Expired` → `expired`, `Paused` → `paused`, `Unpaid` → `unpaid`, `TrialEnded` → `trial_ended`, `OnHold` → `on_hold`, `AwaitingSignup` → `awaiting_signup`. Preserve unknown wire strings through `Value`. | `src/Models/Enums/SubscriptionState.cs` |

### Client, auth and server nodes

| Item | Contract | Source |
| --- | --- | --- |
| Build | Project reference `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` in installed plugin, not NuGet or copied source. Targets `net10.0` and `netstandard2.0`; use compatible latter target for app and compiler supporting C# 14 for SDK. Each developer/CI runner must provision plugin and re-point reference if moved. | `sdk-map.md` |
| Client | Only constructor `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)`. DI `AddMaxioAdvancedBillingClient` registers singleton, named HttpClient with infinite timeout, and builds options in singleton factory. | `src/ServiceCollectionExtensions.cs` |
| Auth | All six use `options.BasicAuth`: `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials` with required string `Username` from `Maxio:ApiKey`, required string `Password` fixed protocol literal `x` (not a setting). | `sdk-map.md` |
| Nodes | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` default; `.Eu` for EU hosting. `Production`: Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`. `Ebb`: both `https://events.chargify.com/{site}`. `options.Server.{group}.{environment}.Site` defaults to SDK placeholder `subdomain`; `.BaseUrl` is the override point. | `sdk-map.md` |
| Limits | `options.Timeout` per attempt. `MaxioAdvancedBilling.Core.Configuration.RetryOptions` defaults to 3 retries on eligible GET, HEAD, PUT, DELETE, OPTIONS; POST excluded. | `sdk-map.md` |

## 3. Trap notes

- Step 1: Client lifetime and transport ownership mistakes can leak connections or freeze configuration. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Step 1: Credential precedence and blank parts can hide misconfiguration until a real request. **MUST load maxio-advanced-billing:dotnet-authentication**
- Steps 1–3: Server node selection, timeout scope, retry eligibility, logging and page termination can route or disclose data incorrectly or truncate the catalog. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Steps 3–6: Operation inputs and cancellation placement affect compilation and abandoned requests. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Steps 3–6: Optional inner records, wire names, unions, dates and open values can corrupt confirmations. **MUST load maxio-advanced-billing:dotnet-models**
- Steps 4–6: Error-body drift and transport failures can turn a committed enrollment into an apparent failure. **MUST load maxio-advanced-billing:dotnet-error-handling**
- Step 7: Stubbing the wrong boundary can miss extra sends and serialization defects. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

Load all before implementation starts.

| Plugin-qualified skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` | Plan gate, implementation and tracking evidence |
| `maxio-advanced-billing:dotnet-getting-started` | SDK reference, map and type lookup |
| `maxio-advanced-billing:dotnet-client-initialization` | Step 1 DI |
| `maxio-advanced-billing:dotnet-authentication` | Step 1 credentials |
| `maxio-advanced-billing:dotnet-configuration-resilience` | Steps 1–6 server, diagnostics, retries, budgets and pages |
| `maxio-advanced-billing:dotnet-calling-endpoints` | Steps 3–6 operation calls |
| `maxio-advanced-billing:dotnet-models` | Steps 3–6 envelopes and projection |
| `maxio-advanced-billing:dotnet-error-handling` | Steps 3–6 exception boundary and unknown outcomes |
| `maxio-advanced-billing:dotnet-testing` | Step 7 transport and failure tests |

**Hazard** — a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | PublicApi startup: validate `IConfiguration` section `Maxio` with exactly `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`. Reject missing/blank key or family, missing/invalid site when deriving, invalid or blank supplied override and either blank Basic part. No SDK environment fallback. Report key names only. |
| 2 | Secret sourcing & rotation | At implementation, transfer supplied key, site and family from process environment into PublicApi .NET user-secrets by redirected stdin outside the repo, without arguments containing values or printing them. Keep override absent unless supplied; use protected deployment configuration outside development. The supplied environment indicator gates test execution, not a fifth binding. Options built once on first client resolution are captured by the singleton: restart to rotate. |
| 3 | Total timeout budget | One 20-second deadline starting at endpoint entry, linked to request abort, covers DB, all pages, attempts, backoff and inline recovery. SDK attempt timeout 4 seconds, at most one GET retry. Stop normal work at 15 seconds, reserve remaining time for reconciliation. If disconnected or out of budget, committed pre-send claim is recoverable by worker under its own 15-second pass limit. |
| 4 | Write-retry ownership | Keep POST out of retried verbs; zero retries on both creates. No outer replay policy, including in the worker. Limit retries to reads. |
| 5 | Idempotency & ambiguous writes | Neither create request has a caller-supplied idempotency key. Stable opaque, domain-separated references derived from immutable user ID for customer and user ID + canonical plan handle for subscription, not email or numeric catalog IDs. Scope local keys by effective site; persist expected references and links. Unique customer reference is documented; do not assume subscription reference uniqueness. Recover via §5 tables, not generated headers. |
| 6 | Observability | Information: operation, duration, outcome, local trace ID. Warning: contention, cap, throttle, deferred recovery. Error: configuration, drift, ownership mismatch, persistent unknown. No declared provider correlation ID in the selected error models, so log none from bodies; correlate using local trace and opaque attempt ID. Metrics for pending age, reconciliations and duplicate suppression. |
| 7 | Sensitive data | Explicit `options.Logging.LoggerFactory` set to a no-op factory; `LogRequestBody`, request and response header logging off. Suppress transport URL/query logs. No raw exceptions, credentials, identifiers, names, email, bodies, tokens or profiles in telemetry. Both bodies JSON; no form fields. Retain `RedactedKeys` defaults and extend with `first_name`, `last_name`, `email`, `reference`, `customer_id` for defense in depth. |
| 8 | Environment selection | Both groups and both region members enumerated in §2. No SDK test environment. All calls use `Production`, none `Ebb`. For this deployment choose `Us` default and assign `options.Server.Production.Us.Site` from `Maxio:Subdomain` only if no override. Otherwise use `options.Server.Production.Us.BaseUrl` **verbatim**, no trimming, host reconstruction or appended suffix; use supplied regional URL for alternate hosting. Require trusted absolute HTTPS, permit HTTP only for isolated loopback tests. Automated tests use stub transport; development and smoke tests require validated test-site credentials and destination, never live traffic. Production deployment uses its own isolated configuration. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. Persist in existing `CatalogContext` with PKs and concurrency token, migration and snapshot. Relational storage spans instances; EF InMemory is single-host development only. Do not hold a transaction across network I/O. |
| 10 | Partial results | See PAGED READS. No customer-list cap: `ListCustomerSubscriptions` is not paged. Mark unprojectable account records `isPartial` rather than silently claiming complete results. Never return foreign data. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Persist pending intent **before** send; settle by re-read in catch or scheduled hosted reconciliation, including stale in-flight claims after process recovery. Never turn lookup unavailability into absence or blindly reissue a write. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | CatalogContext customer link PK (site, user ID); commit pending reference and attempt before send. | Duplicate PK insert, not a secondary index or prior lookup. | `BillingClaimStore.AcquireAsync`: catch PK-specific SQL `DbUpdateException` or InMemory duplicate-key `ArgumentException` around save; verify exact row via fresh context, rethrow unrelated errors. | `BillingClaimStore.AcquireAsync` → `MaxioGateway.CreateCustomerAsync` |
| `CreateSubscription` | CatalogContext enrollment link PK (site, user ID, canonical handle); commit pending reference, customer link and attempt before send. | Duplicate PK insert including concurrent requests from different scopes. | `BillingClaimStore.AcquireAsync`: catch PK-specific SQL `DbUpdateException` or InMemory duplicate-key `ArgumentException` around save; verify exact row via fresh context, rethrow unrelated errors. | `BillingClaimStore.AcquireAsync` → `MaxioGateway.CreateSubscriptionAsync` |

For each: claim → only winning attempt calls SDK → conditionally record verified ID and completion. Re-check provider reference under the winning claim before dispatch to close stale-read races. Loser returns pending or resolves completed result; never sends. Release only the owning attempt on definitive refusal after excluding a reference race, or proven pre-send failure. Never discard a completed customer after enrollment refusal. Do not expire uncertain claims into automatic resends.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProducts` | 50 requests of 200, repeated page guard or overall deadline before empty-page confirmation | GET `isPartial: true` for accumulated results; POST refuses incomplete validation with 503 and stable `catalog_incomplete` code. No usable page → sanitized availability/timeout failure. | `MaxioGateway.ListOfferedAsync` → `PlanCatalog.IsPartial` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | Persisted customer reference; verify same reference and positive ID, then link once. | `SubscriptionService.EnsureAsync` catch → `ResolveWriteAsync`, `ReconcileAsync` → `MaxioGateway.FindCustomerAsync` | `SubscriptionEndpointTests.RecoversBothLostCreateResponsesWithoutResending` |
| `CreateSubscription` | `FindSubscription` | Persisted enrollment reference; verify reference, customer ID, product handle/family and positive subscription ID, then link once. | `SubscriptionService.EnsureAsync` catch → `ResolveWriteAsync`, `ReconcileAsync` → `MaxioGateway.FindSubscriptionAsync` | `SubscriptionEndpointTests.RecoversBothLostCreateResponsesWithoutResending`, `WorkerSettlesDelayedWriteInAnotherScopeWithoutReposting` |

On connection loss, timeout, post-dispatch cancellation, ambiguous server error, malformed success or failed local completion, attempt immediate read within budget. If unresolved, keep pending; an in-process hosted worker scans pending and stale claims with bounded backoff, re-reads, and atomically records verified matches. Repeated misses stay blocked with an alert, not a new create. On 422 reconcile potential collisions before classifying a definitive refusal. Translate other reads/refusals to safe Problem Details: invalid input 400, unavailable plan 422, ownership inconsistency 409 without identifiers, provider drift/auth 502, throttling/unavailability 503, deadline 504; never map upstream credential rejection to shopper authentication failure.

### Implementation verification sequence

1. Establish untouched restore/build/test baseline with compatible SDK roll-forward; use major runtime roll-forward if the app runtime is absent. After changes build, test and inspect the migration. Use in-memory databases for local execution, no additional infrastructure.
2. Use stubbed SDK transport to assert configured host and verbatim override including path, request envelopes, paging across unrelated families, reseeded IDs, archived/card-required exclusions, short or capped pages, status translation, malformed 2xx/non-2xx, missing fields, unknown state, and price/date differences. Test blank configuration fails startup and telemetry remains clean.
3. Race independent scopes on the same plan and on different plans for one customer. Count outbound writes, not just rows. Drop the connection after each simulated commit, test delayed visibility and restarted reconciliation, assert one verified link and no replay. Cover refusal then correction, no cross-user reads, and no mutation on invalid handles or GET.
4. Check development HTTPS certificate; run only PublicApi within the allocated port block, stopping any prior instance first. Obtain a bearer token through authentication. Check all three routes reject anonymous requests. Browse, enroll using a returned handle, repeat concurrently and compare account results including plan, subscribed cents, currency, state and dates. Exercise an alternate offered plan and second shopper; confirm cart/checkout regression tests remain green. Stop the host. Record sanitized outcomes and supply a concise run guide.

## 6. Assumptions & Blockers

- `MaxioGateway.CreateCustomerAsync` uses a non-personal eShop Shopper label because Identity stores no given/family names. `ShopperBilling.ExecuteAsync` resolves identity and email from the authenticated account. Only `productHandle` is needed.
- `SubscriptionService.SubscribeAsync` enforces one enrollment per account and plan handle; different plans are independent. Re-enrollment after termination, plan changes and metered usage are outside scope. `MaxioGateway.Project` sets `nextBillingDate` from the next assessment and expose the regular period end separately.
- **No planning blocker.** In-memory claims cannot survive a restart, and regenerated Identity IDs may change references. Durable duplicate protection requires the existing relational store and stable user IDs. A permanently unobservable write remains blocked rather than being resent.

## 7. Source labels

`map/operations/…` supplies operation signatures, cases and type locations; `sdk-map.md` supplies common defaults. Named source files supply field shapes, method semantics and runtime details. Sandbox observations are labeled separately. Application decisions and verification evidence name the implementing members.
