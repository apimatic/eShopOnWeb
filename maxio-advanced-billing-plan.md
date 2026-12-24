# eShopOnWeb — Maxio Advanced Billing integration plan

## 1. Scope & sequence

Maxio owns plans, customers and subscription state. eShop owns authentication and duplicate-write coordination. This is a parallel PublicApi capability, not a change to Catalog → Basket → Order. No catalog seeding, metering, card collection, Web cookie flow or new infrastructure.

| Step | Work in order | Operations |
| --- | --- | --- |
| 1 | Allow `latestMajor` SDK roll-forward in `global.json`; keep the application target. Baseline restore/build/test with `DOTNET_ROLL_FORWARD=Major`. Reference the installed plugin project `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from Infrastructure; no copied source or NuGet substitute. SDK targets net10.0/netstandard2.0, C# 14; CI and other machines must install the plugin and point the reference at their copy. Bind/validate only in PublicApi. | Client setup, no provider call |
| 2 | Add provider-neutral contracts in ApplicationCore; orchestration, SDK adapter, mapping, claim store and reconciliation in Infrastructure. Add claim entity configuration and migration for the existing `CatalogContext`; exercise the same primary key in EF InMemory. Establish JWT shopper resolution and deterministic references before touching billing. | No provider call |
| 3 | `GET /api/subscription-plans` → 200 `{plans, isTruncated}`. Page site products, filter by embedded family and eligibility, project handle, name, price in cents and interval/unit. Reuse the same reader for POST authorization. | `Products.ListProducts` |
| 4 | `GET /api/my-subscriptions` → 200 `{subscriptions}`. Resolve the caller's customer; confirmed absence means an empty list, never a create. Read the customer's subscriptions, not a site-wide list. Verify ownership, return live subscription summaries including historical states. | `Customers.ReadCustomerByReference` → `Customers.ListCustomerSubscriptions` |
| 5 | `POST /api/subscriptions` accepts only `{productHandle}`. Validate against step 3 **before any write**. Resolve/claim/create customer, check stable subscription reference and customer list, claim/create only if absent. Recheck after winning each claim. Return 201 for confirmed creation, 200 for existing, 202 for pending reconciliation. Same summary as step 4: plan handle/name, recurring cents, currency if present, cadence, state and nullable next billing timestamp. | `ListProducts` → `ReadCustomerByReference` [→ `CreateCustomer`] → `FindSubscription` + `ListCustomerSubscriptions` [→ `CreateSubscription`]; reconcile with the corresponding reads |
| 6 | Wire three bearer-only endpoints, safe errors, bounded recovery worker and tests. Build after changes; run the suite and sandbox verification below. No subscription work on the checkout path. | All six operations |

| Repo pattern | One exemplar to imitate |
| --- | --- |
| MinimalApi.Endpoint `IEndpoint`, `AddRoute`, `HandleAsync`, request/response DTOs, tags and response metadata; require JWT bearer, **not** the catalog admin role | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Endpoint discovery, DI, JWT validation, middleware; explicitly order authentication before authorization | `src/PublicApi/Program.cs` |
| Token issuance: `ClaimTypes.Name` and roles, not a guaranteed user ID or email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Identity lookup and local user profile | `src/Infrastructure/Identity/ApplicationUser.cs` |
| In-memory identity reconstruction on boot | `src/Infrastructure/Identity/AppIdentityDbContextSeed.cs` |
| EF aggregate storage and assembly-applied entity configurations | `src/Infrastructure/Data/CatalogContext.cs` |
| Existing InMemory vs SQL Server provider selection | `src/Infrastructure/Dependencies.cs` |
| Obtain the PublicApi bearer, independent of Web login | `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` |

## 2. CONTRACT SHEET

**WARNING: Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Sources relative to plugin `sdk/dotnet/`; source file shorthand below is relative to `src/MaxioAdvancedBilling/`. Signatures preserve generated short names; their exact bindings are in the adjacent cells. Every `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions` (`Core/RequestOptions.cs`). `!` = C# required, `?` = nullable, `opt` = not required; `→` refers to expanded shapes below. All six use Basic auth and server group `Production`. Use throwing forms with a named cancellation token.

| Controller property | Generated method signature | Request record + members | Body | Response and fields read | Error | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.Products` | `Task<IReadOnlyList<ProductResponse>> ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Products.ListProductsRequest`: `Page: int opt = 1`, `PerPage: int opt = 20`, `IncludeArchived: bool? opt`, `IncludeFeatures: bool opt = false`; unused optional filters below | None | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → P | B raw | One page per call; explicit `page`, `per_page` (max 200) | `map/operations/Products.md` · `Requests/Products/ListProductsRequest.cs` · `Api/Products.cs` |
| `client.Customers` | `Task<CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string !` | None | `MaxioAdvancedBilling.Models.CustomerResponse` → C | B raw; no typed missing case | None | `map/operations/Customers.md` · `Requests/Customers/ReadCustomerByReferenceRequest.cs` · `Api/Customers.cs` |
| `client.Customers` | `Task<CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest? opt` (send) | → CC: `Customer` !, `FirstName`, `LastName`, `Email` !, `Reference` opt (send) | `MaxioAdvancedBilling.Models.CustomerResponse` → C | A `MaxioAdvancedBilling.Errors.CreateCustomerError`: 422 `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` + raw fallback | None | `map/operations/Customers.md` · `Requests/Customers/CreateCustomerOperationRequest.cs` · `Api/Customers.cs` · `Errors/CreateCustomerError.cs` |
| `client.Customers` | `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int !` | None | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → S per item | B raw | All for customer; no paging inputs | `map/operations/Customers.md` · `Requests/Customers/ListCustomerSubscriptionsRequest.cs` · `Api/Customers.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string? opt` (always send) | None | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A `MaxioAdvancedBilling.Errors.FindSubscriptionError`: 404 `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` + raw fallback | None | `map/operations/Subscriptions.md` · `Requests/Subscriptions/FindSubscriptionRequest.cs` · `Api/Subscriptions.cs` · `Errors/FindSubscriptionError.cs` |
| `client.Subscriptions` | `Task<SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest? opt` (send) | → CS: `Subscription` !, `CustomerId`, `ProductHandle`, `Reference`, `PaymentCollectionMethod` opt (send all four) | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A `MaxioAdvancedBilling.Errors.CreateSubscriptionError`: 422 `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` + raw fallback | None | `map/operations/Subscriptions.md` · `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs` · `Api/Subscriptions.cs` · `Errors/CreateSubscriptionError.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `productHandle` must exactly match a unique offered handle from the configured embedded family, not just any product on the site. Never accept a numeric ID, caller price, family or component as authority. | `CreateSubscription` ← `ListProducts` (same eligible set as GET) | `SubscriptionService.RequireOfferedPlanAsync` before customer creation or enrollment; fail closed on incomplete scan, missing family or ambiguous match. Pass the returned handle. |
| Customer ID must be positive and belong to the token-derived customer reference. Never accept it from a shopper. | `ListCustomerSubscriptions`, `CreateSubscription` ← `ReadCustomerByReference` or `CreateCustomer` | `MaxioGateway.RequireOwnedCustomer` before either call. |
| Replays and recovery must match the same customer and product, not an arbitrary matching reference. | `CreateSubscription` suppression ← `FindSubscription`, `ListCustomerSubscriptions`, `ReadCustomerByReference` | `MaxioGateway.MatchEnrollment` checks expected reference, customer and handle before returning an existing result or allowing a new write. |

### Wire routes for handler tests

Paths are appended to the selected base; assert query parameters by name, not order. These are assertions on the **SDK's** outgoing traffic, not a second HTTP client.

| Operation | Wire request | Source |
| --- | --- | --- |
| `ListProducts` | `GET /products.json?page={page}&per_page={perPage}&include_archived=false&include_features=false` | `Api/Products.cs` |
| `ReadCustomerByReference` | `GET /customers/lookup.json?reference={encodedCustomerReference}` | `Api/Customers.cs` |
| `CreateCustomer` | `POST /customers.json` · JSON `customer` wrapper (CC) | `Api/Customers.cs` |
| `ListCustomerSubscriptions` | `GET /customers/{customer_id}/subscriptions.json` | `Api/Customers.cs` |
| `FindSubscription` | `GET /subscriptions/lookup.json?reference={encodedSubscriptionReference}` | `Api/Subscriptions.cs` |
| `CreateSubscription` | `POST /subscriptions.json` · JSON `subscription` wrapper (CS) | `Api/Subscriptions.cs` |

### Models and acceptance rules

| Shape | C# member (JSON): type and obligation | Source |
| --- | --- | --- |
| P | `MaxioAdvancedBilling.Models.ProductResponse.Product (product): MaxioAdvancedBilling.Models.Product !`. Inside: `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `RequireShippingAddress (require_shipping_address): bool?`, `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?` → `Handle (handle): string?`. All inner fields optional. | `Models/ProductResponse.cs` · `Models/Product.cs` · `Models/ProductFamily.cs` |
| Product query, omitted | Optional `DateField (date_field): MaxioAdvancedBilling.Models.Enums.BasicDateField?`, `Filter (filter): MaxioAdvancedBilling.Models.ListProductsFilter?`, `EndDate (end_date)`, `EndDatetime (end_datetime)`, `StartDate (start_date)`, `StartDatetime (start_datetime): DateTimeOffset?` each; `Include (include): MaxioAdvancedBilling.Models.Enums.ListProductsInclude?`. No family selector required to read the embedded member. | `Requests/Products/ListProductsRequest.cs` · `Api/Products.cs` |
| C | `MaxioAdvancedBilling.Models.CustomerResponse.Customer (customer): MaxioAdvancedBilling.Models.Customer !` → `Id (id): int?`, `Reference (reference): string?`, both optional. Reference lookup returns one match. | `Models/CustomerResponse.cs` · `Models/Customer.cs` · `Api/Customers.cs` |
| CC | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer !` → `FirstName (first_name): string !`, `LastName (last_name): string !`, `Email (email): string !`, `Reference (reference): string? opt`. Supply unique app reference. Omit country/state, locale, entity identifier kind/value and VAT fields: no address or tax identity collected. | `Models/CreateCustomerRequest.cs` · `Models/CreateCustomer.cs` · `Api/Customers.cs` |
| CS | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription !` → `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?`, all optional in C#. Send `Remittance` for cardless signup; leave `DeferSignup (defer_signup)` and `DunningCommunicationDelayEnabled (dunning_communication_delay_enabled)` (`bool?`, default false) null so they are omitted. Use product handle rather than `product_id`; use **one** existing customer selector, not `customer_reference` or `customer_attributes` as well. Subscription reference is distinct. Omit price-point ID/handle, custom/list price, components, trial overrides and `payment_profile_id`; use product pricing and no payment data. Payment requirements depend on product; 422 can also indicate 3DS, which is outside this flow. | `Models/CreateSubscriptionRequest.cs` · `Models/CreateSubscription.cs` · `Api/Subscriptions.cs` |
| S | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?` → `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?` → C inner fields, `Product (product): MaxioAdvancedBilling.Models.Product?` → P inner fields, `ProductPriceInCents (product_price_in_cents): long?`, `Currency (currency): string?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`. All optional. Product may be null. Recurring version price can differ from today's product price; next assessment can diverge from period end. | `Models/SubscriptionResponse.cs` · `Models/Subscription.cs` · `Api/Customers.cs` |
| A/B | A = `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` with typed `.Error` above; each also has `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)`. B = `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. Raw payload: `StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Do not log content. | `sdk-map.md` · `Core/Exceptions/ApiException.cs` · `Core/ErrorResponse/RawError.cs` |
| Customer 422 | `MaxioAdvancedBilling.Models.CustomerErrorResponseModel.Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse? opt` → `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError? value)` with `Customer (customer): string? opt`, `TryGetListOfString(out IReadOnlyList<string>? value)` or `TryGetUnknown(out JsonElement value)`. Classify only; re-read rather than parsing duplicate message text. | `Models/CustomerErrorResponseModel.cs` · `Models/AnyOf/ErrorsCustomerErrorResponse.cs` · `Models/CustomerError.cs` |
| Subscription 422 | `MaxioAdvancedBilling.Models.ErrorListResponseModel.Errors (errors): IReadOnlyList<string> !`. Do not forward messages or assume a nonmatching body is a definitive refusal. | `Models/ErrorListResponseModel.cs` |

| Open enum | Members → wire values | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day` → `day`, `Month` → `month` | `Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending` → `pending`, `FailedToCreate` → `failed_to_create`, `Trialing` → `trialing`, `Assessing` → `assessing`, `Active` → `active`, `SoftFailure` → `soft_failure`, `PastDue` → `past_due`, `Suspended` → `suspended`, `Canceled` → `canceled`, `Expired` → `expired`, `Paused` → `paused`, `Unpaid` → `unpaid`, `TrialEnded` → `trial_ended`, `OnHold` → `on_hold`, `AwaitingSignup` → `awaiting_signup`. Preserve unknown wire values through `Match`'s `otherwise`; never assume active. | `Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Automatic` → `automatic`, `Remittance` → `remittance`, `Prepaid` → `prepaid`, `Invoice` → `invoice` | `Models/Enums/CollectionMethod.cs` |

### Client, authentication and server nodes

| Fact | Contract | Source |
| --- | --- | --- |
| Construction | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)`; `BillingRegistration.AddSubscriptionBilling` creates the named HTTP client with infinite HTTP timeout and configures SDK options on first singleton resolution. Controller types: `MaxioAdvancedBilling.Api.Products`, `MaxioAdvancedBilling.Api.Customers`, `MaxioAdvancedBilling.Api.Subscriptions`. | `sdk-map.md` · `MaxioAdvancedBillingClient.cs` · `ServiceCollectionExtensions.cs` |
| Authentication | `BasicAuth: MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials?` with required `Username: string` = `Maxio:ApiKey`, required `Password: string` = protocol literal `x`. Set explicitly; no credential fallback. | `sdk-map.md` § Servers & auth · `Core/Authentication/Basic/BasicAuthCredentials.cs` |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` default, `.Eu` alternate. No sandbox enum. `Server.Production.Us.Site` / `.Eu.Site` replace `{site}` (SDK default placeholder `subdomain`); corresponding `.BaseUrl` overrides the template. `Production`: US `https://{site}.chargify.com`, EU `https://{site}.ebilling.maxio.com`. `Ebb`: both `https://events.chargify.com/{site}`, corresponding `Server.Ebb.Us` / `.Eu` nodes; unused. | `sdk-map.md` § Servers & auth · `Servers/ServerEnvironment.cs` |
| Resilience | `Timeout` defaults to 100 s per attempt; `Retry: MaxioAdvancedBilling.Core.Configuration.RetryOptions` defaults to 3 retries for GET/HEAD/PUT/DELETE/OPTIONS on 408/425/429/500/502/503/504, delay 1 s, backoff factor 2, max jitter 500 ms. `Logging: MaxioAdvancedBilling.Core.Configuration.LoggingOptions`. | `sdk-map.md` · `MaxioAdvancedBillingClientOptions.cs` · `Core/Configuration/RetryOptions.cs` · `Core/Configuration/LoggingOptions.cs` |

### Consequences and application choices

| Constraint | Implementation direction | Source |
| --- | --- | --- |
| Stable shopper identity | Resolve the authenticated name through `UserManager<ApplicationUser>.FindByNameAsync`; reject missing/ambiguous identity, never use body identity or assume name is email. Use the persistent Identity ID. For InMemory only, assign deterministic distinct IDs to the existing demo accounts at seeding instead of accepting new generated IDs each boot. Do not derive permanent ownership from a mutable email. | `ShopperEndpoint.ForShopper`, `AppIdentityDbContextSeed.SeedAsync` |
| References | Versioned, domain-separated opaque strings: customer = prefix + lowercase hex SHA-256 of a length-prefixed UTF-8 tuple (app namespace, stable user ID); subscription = different prefix + digest of (customer reference, configured family handle, exact product handle). No timestamps, keys, prices, numeric catalog IDs or random request IDs. Partition local claims by logical billing site and kind; never by secret. Do not assume provider uniqueness for subscription references. | `SubscriptionService.Digest`, `CustomerReference`, `SubscribeAsync` |
| Profile | `ApplicationUser` has no custom name fields. Use Identity email only, reject missing/invalid email before creation, and use neutral non-PII display names `eShop` / `Shopper` for the two required names. No invented legal identity or email parsing. | `SubscriptionService.SubscribeAsync`, `MaxioGateway.CreateCustomerAsync` |
| Offers | Require nonblank handle/name, exact ordinal family and handle matching, no archival timestamp, valid nonnegative cents and positive cadence, no required card or shipping input. Exclude unsupported products. Do not guess currency or invent a default handle. Reject empty/invalid input with 400, unoffered plan with 422; incomplete catalog cannot authorize a POST. | `MaxioGateway.ListPlansAsync`, `SubscriptionService.RequireOfferedPlanAsync` |
| Account and replay | One enrollment per shopper/family/handle; different handles independent. Check for a matching existing plan even if a legacy reference differs; never create over an ambiguous match. No automatic replacement of canceled or expired subscriptions. For account reads project nullable product fields for productless rows, preserve actual state and `NextAssessmentAt` as ISO 8601 with offset or null. Never substitute zero, current catalog price or period end. Withhold conflicting ownership, fail closed on malformed data; do not return raw SDK models. | `MaxioGateway.FindEnrollmentAsync`, `Summary`, `SubscriptionService.SubscribeAsync` |
| Missing customer | No status-specific accessor on this lookup. The sandbox returned raw 404 for an absent customer. Only that status on this lookup signals absence. Never interpret auth, routing, transport, deserialization, empty 2xx or other failures as absence. | Sandbox · `MaxioGateway.FindCustomerAsync` |
| Live optional fields | Check family, reference echo, IDs and nested objects explicitly. If a lookup lacks proof of ownership, verify via the scoped customer list or stop. If create lacks confirmation fields, reconcile rather than posting again. Verified reference round-trip and no-card signup in sandbox. The default collection method returned 422; explicit remittance succeeded. Failed-to-create rows are not enrollments. | Sandbox · `MaxioGateway.CreateEnrollmentAsync` |

## 3. Trap notes

- Step 1 — SDK source, framework or generated version mismatch can break the build. **MUST load maxio-advanced-billing:dotnet-getting-started**
- Step 1 — HTTP client ownership and options lifetime can leak sockets or retain stale configuration. **MUST load maxio-advanced-billing:dotnet-client-initialization**
- Step 1 — Credential precedence and partial Basic credentials can cause first-request authentication failures. **MUST load maxio-advanced-billing:dotnet-authentication**
- Steps 1, 3, 5 — Server selection, timeout scope, paging and retry eligibility can misroute traffic, truncate offers or replay writes. **MUST load maxio-advanced-billing:dotnet-configuration-resilience**
- Steps 3–5 — Operation inputs, cancellation and return shape can silently lose caller intent. **MUST load maxio-advanced-billing:dotnet-calling-endpoints**
- Steps 3–5 — Optional wrappers, open states and wire names can produce false confirmations. **MUST load maxio-advanced-billing:dotnet-models**
- Steps 4–5 — Error shape drift and uncertain writes can turn a successful signup into a second charge. **MUST load maxio-advanced-billing:dotnet-error-handling**
- Step 6 — A stub at the wrong boundary can conceal serialization and retry defects. **MUST load maxio-advanced-billing:dotnet-testing**

## 4. REQUIRED READING

Load all before implementation starts.

| Plugin-qualified skill | Step governed |
| --- | --- |
| `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` | Workflow, contract gate and post-build evidence |
| `maxio-advanced-billing:dotnet-getting-started` | 1, SDK reference and map |
| `maxio-advanced-billing:dotnet-client-initialization` | 1, DI and HTTP lifetime |
| `maxio-advanced-billing:dotnet-authentication` | 1, Basic credentials |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 1, 3, 5, routing, retries, timeouts, logs and paging |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 3–5, operation calls |
| `maxio-advanced-billing:dotnet-models` | 3–5, payloads and DTO projections |
| `maxio-advanced-billing:dotnet-error-handling` | 4–5, error boundary and recovery |
| `maxio-advanced-billing:dotnet-testing` | 6, SDK transport tests |
| Hazard | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `IConfiguration` section `Maxio` in PublicApi. Validate on start: nonblank `Maxio:ApiKey`, `Maxio:ProductFamilyHandle`, valid single-label `Maxio:Subdomain` when deriving the host, and both effective Basic parts. If set, validate `Maxio:BaseUrl` as trusted absolute HTTP(S) without credentials, query or fragment; require HTTPS except loopback testing. Override needs no subdomain. Reject invalid values without printing them. |
| 2 | Secret sourcing & rotation | Provision PublicApi's existing .NET user-secrets store outside the tree by piping an in-memory JSON object to `dotnet user-secrets set` on stdin. Source names only: `MAXIO_API_KEY` → `Maxio:ApiKey`, `MAXIO_SITE_SUBDOMAIN` → `Maxio:Subdomain`, `MAXIO_DEFAULT_PRODUCT_FAMILY` → `Maxio:ProductFamilyHandle`. Optional `Maxio:BaseUrl` from trusted configuration only. `MAXIO_ENVIRONMENT` is a sandbox safety check, not a fifth binding or SDK enum. No values in arguments, logs, fixtures or repository. Production uses protected configuration. Options built once on first client resolution are captured in the singleton; restart for rotations. |
| 3 | Total timeout budget | One 20 s end-to-end billing service deadline, linked to request abort and passed through DB calls, all pages, retries and SDK calls. SDK per-attempt timeout 4 s; allow at most one GET retry within remaining time. Stop initiating writes at 15 s to reserve recovery time. If aborted or out of time after dispatch, the precommitted claim remains recoverable; worker uses its own 20 s bounded pass per claim. |
| 4 | Write-retry ownership | Neither `CreateCustomer` nor `CreateSubscription` may be automatically resent. Pass `RequestOptions.MaxRetries = 0` explicitly on both; disable redirect replay and use no outer retry policy. Only safe reads retry. |
| 5 | Idempotency & ambiguous writes | Neither create request record has a caller-supplied idempotency key. Each SDK POST generates a fresh `Idempotency-Key`, not a deduplication mechanism. Use separate primary-key claims and deterministic references; customer reference uniqueness is documented, subscription uniqueness is not assumed. Recover by reads below. |
| 6 | Observability | Information: operation, outcome, elapsed time, app trace ID and page count. Warning: failed operations and unresolved writes. Error: upstream auth, contract mismatch and persistent recovery failures. Neither typed error body declares a correlation ID; no raw-body ID assumed. Use the app trace ID, operation and HTTP status. Never log raw exceptions, URLs with references or provider messages. |
| 7 | Sensitive data | Customer names/email, references, tokens and possible billing profile responses are sensitive. Explicit `Logging.LoggerFactory` set to `NullLoggerFactory.Instance`, `LogRequestBody`, `LogRequestHeaders`, `LogResponseHeaders` false. Suppress named HTTP client URI/body diagnostics. JSON only; no form body keys in scope. Extend `RedactedKeys` defensively with `first_name`, `last_name`, `email`, `reference`, `customer_id`, `customer_reference`; retain defaults. No credentials, payloads, profile data or JWTs in diagnostics. |
| 8 | Environment selection | `Production` only, not `Ebb`; both groups and both `Us`/`Eu` templates are in §2. Use default `Us` with `Server.Production.Us.Site` set from configured subdomain. When override is set, assign `Server.Production.Us.BaseUrl` verbatim instead, preserving prefix and port; no suffix or host derivation. EU deployments can supply their full EU base override. No SDK sandbox enum: development/smoke tests require verified sandbox context, site and credentials; automated tests use an isolated fake handler. Production gets separate approved settings. |
| 9 | Duplicate prevention under concurrency | Use the existing EF store, not a process lock. Persist a primary-key claim before each provider POST. Use fresh contexts, owner token and conditional updates. Reject on duplicate insert as below; losers re-read, never post. No open DB transaction across network calls. |
| 10 | Partial results | `ListProducts` exposes `isTruncated` on the plan response; incomplete reads never authorize writes. `ListCustomerSubscriptions` has no page inputs; do not truncate it locally. |
| 11 | Unknown outcomes | Persist a pending intent before dispatch. Catch connection loss, timeouts, cancellation after dispatch, ambiguous status, malformed success and failed result persistence. Re-read immediately when budget permits; otherwise a hosted reconciler scans pending/unknown claims including after restart. Never report definitive failure or blindly repeat the POST. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` billing claim, PK (site scope, customer kind, customer reference) | Committed PK insert; SQL Server duplicate PK or EF InMemory duplicate key | `BillingClaimStore.TryClaimAsync` around insert/save: catch only duplicate `DbUpdateException` for SQL Server or InMemory duplicate `ArgumentException`, verify exact winner in fresh context, rethrow unrelated errors | `BillingClaimStore.TryClaimAsync` → `MaxioGateway.CreateCustomerAsync` via `SubscriptionService.EnsureAsync` |
| `CreateSubscription` | `CatalogContext` billing claim, PK (site scope, enrollment kind, subscription reference) | Committed PK insert, same provider-specific refusal; concurrent different plans still share the customer claim | `BillingClaimStore.TryClaimAsync` around insert/save: catch duplicate `DbUpdateException` or InMemory duplicate `ArgumentException`, verify exact winner in fresh context, rethrow unrelated errors | `BillingClaimStore.TryClaimAsync` → `MaxioGateway.CreateEnrollmentAsync` via `SubscriptionService.EnsureAsync` |

For each: **claim → SDK call → record the result**. Winner repeats the reference check after acquiring the claim; record an existing match instead of writing. Persist only coordination data (kind, opaque scope/key, expected references/handle, owner, timestamps, status, confirmed provider ID). Complete with owner-checked update; completed claims still require live reads. Release only on definitive refusal or proven pre-dispatch failure. A duplicate-like validation response triggers a reference read before release. If the customer succeeds but subscription is refused, retain the customer. Do not treat stale pending claims as permission to issue another POST.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `Products.ListProducts` | Start page 1, 200 per page; advance until a short raw page, not an empty filtered page. Stop at 25 pages or a repeated eligible handle. No SDK auto-pager. | `isTruncated=true` on capped/repeated results; POST returns 503 without writing. Upstream failure/deadline returns an error, not an apparently complete list. | `MaxioGateway.ListPlansAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference`; require matching reference and positive ID | Same stable customer reference sent in CC | `SubscriptionService.EnsureAsync` catch → `ReconcileAsync` via `BillingRecoveryWorker.ExecuteAsync` | `SubscriptionTests.LostCustomerAndEnrollmentRepliesAreRecoveredWithoutResending` |
| `CreateSubscription` | `Subscriptions.FindSubscription`, then `Customers.ListCustomerSubscriptions` for the verified customer; validate ownership, reference and product | Same stable subscription reference sent in CS; do not conclude success from product alone | `SubscriptionService.EnsureAsync` catch → `ReconcileAsync` via `BillingRecoveryWorker.ExecuteAsync` | `SubscriptionTests.LostCustomerAndEnrollmentRepliesAreRecoveredWithoutResending` |

Recovery policy: on exact match, mark complete and return the live result; if not yet visible, persist unknown and return 202 with a trace ID and pending status. A scoped background worker retries **reads only** with bounded backoff, reconciles stale pending intents even if the initial catch could not save, completes verified matches and alerts on prolonged absence or conflict without releasing the claim. A customer-only recovery never creates a subscription without a validated enrollment intent. A 404 during recovery alone is not proof of non-creation.

### Verification record

1. The untouched baseline passed with `ASPNETCORE_URLS` unset for TestServer. Rebuilt the solution and ran the full suite including the fake-handler subscription tests. SQL migration scoped to BillingClaims; no LocalDB instance needed.
2. `SubscriptionTests` exercises bearer authorization, the base override with prefix, customer isolation, product eligibility/paging, parallel writes, stale and malformed responses, no POST retries, delayed reconciliation and validation failures.
3. Trusted HTTPS on the assigned PublicApi port: authenticated at `/api/authenticate`, checked anonymous 401s, browsed live offers, rejected an unlisted plan, submitted concurrent enrollments, verified recurring price, active state and next assessment. Replay returned the same ID, including after restarting the in-memory host. The other shopper saw no subscriptions.

## 6. Assumptions & Blockers

- The requested scope is cardless enrollment in an existing product, not plan changes, reactivation, usage reporting or payment collection. One enrollment per shopper and plan is the replay policy. Neutral display names cover the current Identity profile's missing name fields.
- The existing SQL Server provider can retain coordination claims in production. The required in-memory sandbox cannot retain them across restarts or coordinate multiple processes. Run one sandbox instance, stabilize seeded user IDs and re-read Maxio by reference on every fresh start. A restart during an unobservable write cannot provide a durable exactly-once guarantee with InMemory alone.
- No missing SDK operation blocked the integration. Customer lookup absence and live optional fields were checked against the sandbox as recorded in §2.

## 7. Source labels

`map/operations/*.md`, `sdk-map.md` and their named source files identify contract evidence under the plugin’s `sdk/dotnet/`. Application policies name the members implementing them; sandbox observations describe live verification rather than provider guarantees.
