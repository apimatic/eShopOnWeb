# eShopOnWeb · Maxio Advanced Billing integration plan

## 1. Scope & sequence

Maxio owns products, pricing, subscriptions and dates. PublicApi is the **only billing writer**. Web adds a signed-in account flow alongside orders; no basket, checkout, payment, metering, provisioning or lifecycle changes.

| Step | Work and operations | Pattern · one exemplar |
|---|---|---|
| 1. Boundary | Add application DTOs and a billing interface, scoped Infrastructure adapter and EF claim store. Reference the installed plugin project `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from Infrastructure, never copy or substitute a package. Register the client only in PublicApi. | EF records/configuration · `src/Infrastructure/Data/CatalogContext.cs` |
| 2. Caller | Add three `IEndpoint` routes under `src/PublicApi` with tags, response metadata and request tracing. Explicit JWT bearer authorization for shoppers, not admin-only; authentication before authorization. Resolve the validated principal before any billing access. | `AddRoute`/`HandleAsync` · `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| 3. Browse | `GET /api/subscription-plans` → `ListProducts`. Return eligible handle, name, cents, interval and unit; expose incomplete results. No catalog constants, inferred numeric IDs or components. | Paged endpoint · `src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs` |
| 4. Enroll | `POST /api/subscriptions` → fresh `ListProducts` membership check → `ReadCustomerByReference` / claimed `CreateCustomer` → `FindSubscription` and `ListCustomerSubscriptions` for existing enrollment → claimed `CreateSubscription` only if absent. Validate returned owner, reference and plan. Return confirmed snapshot (201 new, 200 replay), 202 pending, never a fabricated success. | Request correlation · `src/PublicApi/AuthEndpoints/AuthenticateEndpoint.cs` |
| 5. Account | `GET /api/my-subscriptions` → `ReadCustomerByReference` → `ListCustomerSubscriptions` using only that customer's ID. No customer → empty, no creation. Reconcile outstanding references via `FindSubscription`. Return live plan, recurring price/cadence, currency, state and next billing timestamp, not EF snapshots. | Identity lookup · `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| 6. Web | Cookie-authorized MVC page linked from account menu. Server obtains JWT for the signed-in principal via the existing token service and calls the three API routes over HTTPS using configured `baseUrls:ApiBase`. Antiforgery POST, disable repeated clicks, redirect to refreshed account, distinguish pending, empty, unavailable and invalid plan. No credentials in browser markup. | Account navigation · `src/Web/Views/Shared/_LoginPartial.cshtml` |
| 7. Verify | Exercise all six SDK operations through the app; publish a short setup, run, verification and recovery guide. | Token handoff · `src/Web/Controllers/UserController.cs` |

**Application choices — implemented**

- `ShopperFilter.InvokeAsync` resolves the signed name to PublicApi Identity. `IdentityTokenClaimService.GetTokenAsync` adds signed ID and email for Web-only registrations in isolated in-memory hosts; shared SQL Identity requires a matching local account. `MaxioGateway.CreateCustomerAsync` uses display labels because Identity lacks first/last names.
- `SubscriptionService.RunAsync` and `ShopperFilter.InvokeAsync` — Translate failures at the adapter boundary: 401 for unauthenticated requests, 400 for invalid selection, sanitized 422 for confirmed signup refusal, 502 for invalid upstream responses, 503 for upstream auth or availability problems, 504 for read deadlines. Never turn provider auth failure into shopper logout. After possible dispatch, §5 recovery takes precedence over these mappings.
- `SubscribeEndpoint.HandleAsync` and `SubscriptionService.SubscribeAsync` — Accept only `productHandle` as business input; reject missing, malformed, unknown, archived, ambiguous or out-of-family selections before **either** write. Use the same eligibility predicate in browse and enroll: exact configured family, unarchived family/product, usable handle/name, nonnegative cents, positive known cadence, no required payment profile. No implicit selection on POST. Use Pro as the primary walkthrough choice and Basic as alternate, not runtime defaults tied to seed data.
- `SubscriptionService.CustomerReference` and `SubscribeAsync` — Deterministic opaque references: namespace and hash a canonical user ID for the customer; separately namespace and hash the unambiguous tuple (user ID, family handle, product handle) for enrollment. Scope local keys to the configured site. One enrollment per user/plan; a different eligible plan is a distinct intent. Never use a click ID, email or cached provider ID as identity. Validate reference and customer ID on reads; reject mismatches, ambiguous matches and unresolved prior claims rather than creating again.

## 2. CONTRACT SHEET

Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Sources relative to plugin `sdk/dotnet/`; source-file shorthand starts at `src/MaxioAdvancedBilling/`. Method cells retain map spelling; `RequestOptions` there is `MaxioAdvancedBilling.Core.RequestOptions`. Return cells give the awaited body. `!` required; `?` nullable/optional; defaults optional. Field keys P/C/S expand immediately below the invariants. All calls use Basic, Production, throwing form.

| Controller | Method signature | Request record · members | JSON body | Response envelope / fields | Error case · accessors / payload | Pagination | Source |
|---|---|---|---|---|---|---|---|
| `client.Products` | `ListProducts(ListProductsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Products.ListProductsRequest` — `Page: int=1`, `PerPage: int=20` (max 200), `IncludeArchived: bool?` set false; omit optional filters below | — | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → P | B · raw | Manual `page`, `per_page`; no helper. Advance by one to empty page. | `map/operations/Products.md` · `Requests/Products/ListProductsRequest.cs` · `Models/ProductResponse.cs` |
| `client.Customers` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest` — `Reference: string!` → `reference` | — | `MaxioAdvancedBilling.Models.CustomerResponse` → C | B · raw; no typed miss | None | `map/operations/Customers.md` · `Requests/Customers/ReadCustomerByReferenceRequest.cs` · `Api/Customers.cs` |
| `client.Customers` | `CreateCustomer(CreateCustomerOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest` — `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (supply) | `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer!` → `FirstName (first_name): string!`, `LastName (last_name): string!`, `Email (email): string!`, `Reference (reference): string?` (supply unique) | `MaxioAdvancedBilling.Models.CustomerResponse` → C | A · `MaxioAdvancedBilling.Errors.CreateCustomerError` 422 `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` + raw fallback | None | `map/operations/Customers.md` · `Requests/Customers/CreateCustomerOperationRequest.cs` · `Models/CreateCustomerRequest.cs` · `Models/CreateCustomer.cs` · `Api/Customers.cs` |
| `client.Customers` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest` — `CustomerId: int!` | — | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → S | B · raw | None; customer-scoped list, no page inputs | `map/operations/Customers.md` · `Requests/Customers/ListCustomerSubscriptionsRequest.cs` · `Api/Customers.cs` |
| `client.Subscriptions` | `FindSubscription(FindSubscriptionRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest` — `Reference: string?` → `reference` (always supply) | — | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A · `MaxioAdvancedBilling.Errors.FindSubscriptionError` 404 `TryGetNoContent(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` + raw fallback | None | `map/operations/Subscriptions.md` · `Requests/Subscriptions/FindSubscriptionRequest.cs` · `Api/Subscriptions.cs` |
| `client.Subscriptions` | `CreateSubscription(CreateSubscriptionOperationRequest request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest` — `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (supply) | `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription!` → `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`, `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (supply all four; default caused a payment 422) | `MaxioAdvancedBilling.Models.SubscriptionResponse` → S | A · `MaxioAdvancedBilling.Errors.CreateSubscriptionError` 422 `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` + raw fallback | None | `map/operations/Subscriptions.md` · `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs` · `Models/CreateSubscriptionRequest.cs` · `Models/CreateSubscription.cs` · `Api/Subscriptions.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| The submitted handle must match exactly one eligible product returned for the configured family, not merely a product that exists on the site. | `CreateSubscription` ← `ListProducts` | `SubscriptionService.SubscribeAsync` calls `MaxioGateway.ListEligibleAsync` afresh and checks exact membership before customer creation or enrollment; incomplete list blocks writes. |
| Customer ID is server-only and must belong to the validated caller's customer reference. | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | `MaxioGateway.VerifiedCustomer` verifies C before returning the ID; never bind it from a shopper. |

| Key | Contract and consequence | Source |
|---|---|---|
| P | `Product (product): MaxioAdvancedBilling.Models.Product!` → `Handle (handle): string?`, `Name (name): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?`, `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?` → `Handle (handle): string?`, `ArchivedAt (archived_at): DateTimeOffset?`. Preserve integer cents; format with decimal arithmetic, site currency label when code unavailable. | `Models/ProductResponse.cs` · `Models/Product.cs` · `Models/ProductFamily.cs` |
| C | `Customer (customer): MaxioAdvancedBilling.Models.Customer!` → `Id (id): int?`, `Reference (reference): string?`. Verify positive ID and exact reference. Supplied customer references must be unique; omit country/state, locale, VAT and entity identifiers. | `Models/CustomerResponse.cs` · `Models/Customer.cs` · `Api/Customers.cs` |
| S | `Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?` → `Id (id): int?`, `Reference (reference): string?`, `Customer (customer): MaxioAdvancedBilling.Models.Customer?` → C fields, `Product (product): MaxioAdvancedBilling.Models.Product?` → P fields, `Currency (currency): string?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (next attempt, including retry), `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` (scheduled period end). Prefer next assessment; label period-end fallback distinctly, else unavailable. No invented active state or dates. Product may be null for component-only subscriptions. | `Models/SubscriptionResponse.cs` · `Models/Subscription.cs` · `Api/Customers.cs` |
| Signup | Handle replaces `product_id`; existing customer ID replaces `customer_reference`/`customer_attributes`. No explicit price point ID/handle, custom/list pricing, components, trial overrides, `payment_profile_id` or payment data. Payment can depend on product settings; 422 can indicate authentication action, not necessarily a simple refusal. | `Api/Subscriptions.cs` · `Models/CreateSubscription.cs` |
| Unused list inputs | `DateField: MaxioAdvancedBilling.Models.Enums.BasicDateField?`, `Filter: MaxioAdvancedBilling.Models.ListProductsFilter?`, `StartDate/EndDate/StartDatetime/EndDatetime: DateTimeOffset?`, `Include: MaxioAdvancedBilling.Models.Enums.ListProductsInclude?`, `IncludeFeatures: bool=false`. Family eligibility evaluated on P. | `Requests/Products/ListProductsRequest.cs` |
| A/B | A = `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` with `.Error` and `TryGetRawError(out MaxioAdvancedBilling.Core.ErrorResponse.RawError? error)` fallback. B = `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `.Error.StatusCode: HttpStatusCode`, `ReadAsBytes(): ReadOnlyMemory<byte>`, `ReadAsString(): string`, `ReadAsJson<T>(): T?`. Do not echo bodies. | `sdk-map.md` · `Errors/CreateCustomerError.cs` · `Errors/CreateSubscriptionError.cs` · `Errors/FindSubscriptionError.cs` |
| 422 | Customer `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` → `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError? value)` with `Customer (customer): string?`, `TryGetListOfString(out IReadOnlyList<string>? value)` or `TryGetUnknown(out JsonElement value)`. Subscription `Errors (errors): IReadOnlyList<string>!`. No declared correlation ID in these payloads. | `Models/CustomerErrorResponseModel.cs` · `Models/AnyOf/ErrorsCustomerErrorResponse.cs` · `Models/CustomerError.cs` · `Models/ErrorListResponseModel.cs` |
| Lookup miss | A known-absent sandbox reference returned 404. `LookupCustomerAsync` only recognizes this status on this raw lookup. No auth, decoding or transport error permits creation. | `Api/Customers.cs` (sandbox verified) |
| Reconciliation | No documented subscription reference uniqueness or visibility delay. Validate exact reference, owner and handle; re-read sparse signup responses. Missing or conflicting evidence after dispatch stays unresolved, never authorizes another POST. | UNVERIFIED |

| Open enum | Members → wire (preserve unknown state; do not offer unknown cadence) | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | Day → day; Month → month | `Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | Automatic → automatic; Remittance → remittance (selected for no-card invoicing); Prepaid → prepaid; Invoice → invoice (legacy) | `Models/Enums/CollectionMethod.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | Pending → pending; FailedToCreate → failed_to_create; Trialing → trialing; Assessing → assessing; Active → active; SoftFailure → soft_failure; PastDue → past_due; Suspended → suspended; Canceled → canceled; Expired → expired; Paused → paused; Unpaid → unpaid; TrialEnded → trial_ended; OnHold → on_hold; AwaitingSignup → awaiting_signup | `Models/Enums/SubscriptionState.cs` |

| Client fact | Contract | Source |
|---|---|---|
| Construction | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions options)`; singleton with factory-managed named HTTP client, infinite transport timeout. SDK targets `net10.0` and `netstandard2.0`; use compatible target for this `net8.0` app. | `sdk-map.md` · `ServiceCollectionExtensions.cs` · `MaxioAdvancedBilling.csproj` |
| Basic | `options.BasicAuth: MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials?` with required `Username: string` from `Maxio:ApiKey`, required `Password: string` from the fixed Basic protocol marker specified in **Servers & auth**, not another user secret. No credential literals in this document. | `sdk-map.md` § Servers & auth · `Core/Authentication/Basic/BasicAuthCredentials.cs` |
| Nodes | `options.Environment: MaxioAdvancedBilling.Servers.ServerEnvironment` defaults to `Us`. `options.Server.Production.Us.Site` from `Maxio:Subdomain` (SDK placeholder default `subdomain`); `options.Server.Production.Us.BaseUrl` takes the optional override verbatim instead. Groups and templates in §5. | `sdk-map.md` § Servers & auth |

## 3. Trap notes

- Step 1: SDK install location and target mismatch can break downstream builds. `MUST load maxio-advanced-billing:dotnet-getting-started`
- Step 1: HTTP ownership and options capture can exhaust connections or retain stale settings. `MUST load maxio-advanced-billing:dotnet-client-initialization`
- Step 1: Credential precedence and blank parts can defer failure to first use. `MUST load maxio-advanced-billing:dotnet-authentication`
- Steps 1–5: Server selection, timeout scope, automatic resends, paging and logging can misroute, duplicate, truncate or disclose requests. `MUST load maxio-advanced-billing:dotnet-configuration-resilience`
- Steps 3–5: Operation versus body records and cancellation placement can break calls or strand writes. `MUST load maxio-advanced-billing:dotnet-calling-endpoints`
- Steps 3–5: Nullable wrappers, open values and wire names can turn missing billing data into false confirmations. `MUST load maxio-advanced-billing:dotnet-models`
- Steps 3–5: Status and decoding failures can bypass error translation or be mistaken for absence. `MUST load maxio-advanced-billing:dotnet-error-handling`
- Step 7: A mock at the wrong boundary hides serialization and lost responses. `MUST load maxio-advanced-billing:dotnet-testing`

## 4. REQUIRED READING

Load all before implementation; use only this plugin and its bundled SDK for Maxio work.

| Skill | Step governed |
|---|---|
| `maxio-advanced-billing:dotnet-integrate-maxio-advanced-billing` | Workflow, gates and sheet maintenance |
| `maxio-advanced-billing:dotnet-getting-started` | 1–7 · source and map |
| `maxio-advanced-billing:dotnet-client-initialization` | 1 · DI and lifetime |
| `maxio-advanced-billing:dotnet-authentication` | 1 · Basic |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 1–5 · servers, budgets, paging and diagnostics |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 3–5 · calls |
| `maxio-advanced-billing:dotnet-models` | 3–5 · request and response mapping |
| `maxio-advanced-billing:dotnet-error-handling` | 3–5 · translation and recovery |
| `maxio-advanced-billing:dotnet-testing` | 7 · fault injection and assertions |
| Hazard | a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
|---|---|---|
| 1 | Credential fail-fast | PublicApi startup validates `IConfiguration` keys `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` nonblank, both constructed Basic parts nonblank, site a single DNS label. Only `Maxio:BaseUrl` optional; if supplied validate trusted absolute HTTPS sandbox URL (HTTP only for loopback testing) without embedded credentials, query or fragment; pass unchanged. Fail without printing values. |
| 2 | Secret sourcing & rotation | Operator supplies PublicApi user-secrets. No additional Maxio binding, config literals, command-line values or browser secrets. DI builds options once on first resolution, captured by singleton; restart to rotate. |
| 3 | Total timeout budget | Linked request-abort/deadline token through EF, every SDK call and page: 10 s total GET, 25 s POST including immediate recovery, plus at most 2 s for local release after non-dispatch or refusal. SDK `Timeout` 5 s per attempt (default 100 s); expired/disconnected writes retain pending claim for independent bounded recovery. |
| 4 | Write-retry ownership | SDK default retry verbs GET/HEAD/PUT/DELETE/OPTIONS exclude both POSTs. Set `MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled()`; no outer send retries. Only recovery reads may recur. |
| 5 | Idempotency & ambiguous writes | Neither create record has a caller idempotency key. Both require an EF claim and deterministic reference. Recheck provider after winning claim before dispatch; reuse matching records, never blindly resend. |
| 6 | Observability | Information: operation, elapsed time, safe status, outcome and app correlation ID. Warning: cap, duplicate, validation, pending. Error: auth, drift, conflicting ownership or unresolved recovery. No modeled provider correlation ID; do not invent one or log raw exceptions. |
| 7 | Sensitive data | Names, email, references, URLs, tokens and response bodies stay out of logs. Explicit non-null `Logging.LoggerFactory` using a null logger factory, `LogRequestBody=false`, header logging off; suppress named HTTP client URL logs. JSON only, no form keys to deny-list. |
| 8 | Environment selection | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) / `.Eu`: Production `https://{site}.chargify.com` / `https://{site}.ebilling.maxio.com`; Ebb `https://events.chargify.com/{site}` for both (unused). No sandbox enum. Only Production group, Us node with sandbox site or approved verbatim override. Operator confirms sandbox-only credentials and destination before launch; no live deployment. Tests use stub transport. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. One PublicApi process for this sandbox, no Web-side claims or writes. Use the existing EF store with explicit PKs, not a read check or unique index alone. |
| 10 | Partial results | `IsTruncated` propagated to API and Web, never enroll from incomplete data. Failed pages return unavailable, not an empty catalog. See PAGED READS. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Preserve claim through transport errors, ambiguous status, cancellation after dispatch, malformed success or failed local completion. Safe pending response, not definitive failure. |

### DUPLICATE CLAIMS

Claim → SDK call → record result. Commit a pending row before sending in a fresh context, no transaction across HTTP. Record verified provider IDs on success. Release only on proven non-dispatch or definitive refusal after checking for existing matches; a lost response is not refusal. Loser discards failed context, reloads winner and returns verified replay or pending. Keep confirmed customer if enrollment fails.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `CreateCustomer` | PublicApi `CatalogContext` billing claim, PK (site, customer kind, user reference) | Duplicate PK at insert/save, including EF InMemory | `BillingClaimStore.TryClaimAsync`: catch InMemory `ArgumentException` or duplicate-PK `DbUpdateException` at save; verify exact conflicting row, rethrow unrelated errors | `BillingClaimStore.TryClaimAsync` → `MaxioGateway.CreateCustomerAsync` via `SubscriptionService.EnsureAsync` |
| `CreateSubscription` | Same store, PK (site, subscription kind, enrollment reference) | Duplicate PK at insert/save, including EF InMemory | `BillingClaimStore.TryClaimAsync`: catch InMemory `ArgumentException` or duplicate-PK `DbUpdateException` at save; verify exact conflicting row, rethrow unrelated errors | `BillingClaimStore.TryClaimAsync` → `MaxioGateway.CreateSubscriptionAsync` via `SubscriptionService.EnsureAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ListProducts` | 200 per page; stop on empty raw page, otherwise cap at 20 pages or repeated page. Never stop because a filtered page is empty. | `IsTruncated=true` if exhaustion not established; Web warns and disables enrollment, POST returns 503 with incomplete-catalog code. | `MaxioGateway.ListEligibleAsync` |

### UNKNOWN OUTCOMES

In each write catch, reconcile immediately within remaining budget. A pending claim survives even if the catch cannot save. An in-process bounded recovery loop scans unresolved claims in fresh scopes at one-minute intervals, reads only, and records verified matches. On inconclusive reads retain pending and alert, never expire into a second create. Account reads also refresh pending status. No new infrastructure.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `CreateCustomer` | `ReadCustomerByReference` | Original user reference; require C match before continuing | `SubscriptionService.EnsureAsync` catch; `ReconcileAsync` via `RecoverAsync` | `LostCustomerAndSubscriptionResponsesReconcileWithoutResend` |
| `CreateSubscription` | `FindSubscription`, then `ListCustomerSubscriptions` on verified customer | Original enrollment reference plus owner and handle; ambiguous or missing reference cannot establish success | `SubscriptionService.EnsureAsync` catch; `ReconcileAsync` via `RecoverAsync` | `LostCustomerAndSubscriptionResponsesReconcileWithoutResend`, `DelayedVisibilityStaysPendingUntilSweep` |

### Verification & concise guide — implementation phase only

- Baseline untouched solution, then restore/build/test with .NET 10 SDK, SDK roll-forward `latestMajor`, `DOTNET_ROLL_FORWARD=Major`. Document plugin installation and re-pointing the local project reference for teammates/CI. Build after changes.
- Stub the SDK HTTP boundary. Assert serialization, fresh catalog gating including later pages, cap signal, unknown enums, nulls, 401/403/422, malformed 2xx/non-2xx, ownership isolation and no write on invalid input. Race separate EF contexts for both claims; assert one outbound POST each. Drop each create response **after acceptance**, simulate delayed visibility, prove automatic resolution and no resend. Test definite rejection/release, missing configuration and checkout regression.
- Guide: PublicApi reads three required settings from user-secrets and an optional URL override; verify sandbox without displaying values. Use `UseOnlyInMemoryDatabase=true` on both hosts, trusted HTTPS dev cert, distinct assigned ports within `APP_PORT_BLOCK_BASE` through `APP_PORT_BLOCK_BASE + APP_PORT_BLOCK_SIZE - 1`, matching `baseUrls:WebBase`/`baseUrls:ApiBase`, no launch-profile port leakage. Stop only the identified old service. No LocalDB or extra infrastructure.
- Authenticate first: Web cookie login; for direct PublicApi tests `POST /api/authenticate`, require successful result and use returned bearer token privately. Verify all three routes reject anonymous requests. Browse Pro ($299/month) and Basic ($29/month), exclude metered component; enroll Pro by returned handle, double-click and replay, confirm one customer and one subscription, matching price/state/next billing on account refresh. Exercise Basic with a separate shopper, check isolation and unchanged checkout. Record sanitized outcomes only.

## 6. Assumptions & Blockers

- Sandbox products use default recurring prices and require no payment, trial, setup, expiration or tax handling. Seeded names and amounts are acceptance checks only.
- Duplicate protection covers one running PublicApi instance with the requested in-memory database. Restart loses local claims and may regenerate Identity IDs. Durable cross-restart or multi-instance guarantees require persistent shared Identity and claim storage; those guarantees are blocked in this sandbox, not required for the requested run.
- Sandbox verified through PublicApi and Web: remittance returned active subscriptions with currency and next assessment. Concurrent Pro enrollment returned created and pending, then replay returned the same subscription. Basic belonged only to the other account.
