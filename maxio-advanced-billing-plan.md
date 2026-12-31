# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK root (all SDK paths below are relative to it): `sdk/dotnet/` in the `maxio-advanced-billing` plugin.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | `rollForward: latestMajor` in `global.json`; baseline restore/build/test of the untouched solution | none |
| 2 | Add a `ProjectReference` to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from **`src/PublicApi` only** (see build facts in 2) | none |
| 3 | Settings class bound to `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, client registration in `PublicApi/Program.cs`; load user-secrets (below) | none |
| 4 | Claim entity (ApplicationCore), EF configuration, `DbSet` in `CatalogContext`, SQL Server migration, claim store (Infrastructure, behind an ApplicationCore interface) | none |
| 5 | Billing service in PublicApi: the one place that calls the SDK, owns the deadline and translates every SDK exception | all below |
| 6 | `GET /api/subscription-plans` | `ListProductsForProductFamily` |
| 7 | `POST /api/subscriptions` body `{ "planHandle": "..." }` (flow below) | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 8 | `GET /api/my-subscriptions` | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 9 | Error mapping in `ExceptionMiddleware`; tests with a stubbed `HttpClient`; give both existing test hosts placeholder `Maxio` settings; live sandbox verification; hand-off guide | none |

**Subscribe flow** (application design, decided and implemented in `SubscriptionService.SubscribeAsync`; the flow lives in ApplicationCore, SDK calls in `PublicApi/Billing/MaxioBillingGateway`):
1. Username from the token (`ClaimTypes.Name`, the only identity claim `IdentityTokenClaimService` issues besides roles). Load the `ApplicationUser` with `UserManager.FindByNameAsync`. Customer reference = `eshop-user:{username lowercased}` (not `user.Id`: in-memory Identity regenerates ids on every restart).
2. `planHandle` must be in the listed plans, else 400.
3. Ensure customer: read by reference; on miss, claim, read again, create, release.
4. Claim `subscription:{customerReference}:{planHandle}` with a fresh subscription reference `eshop-sub:{guid}` stored in the row.
5. Under the claim, list the customer's subscriptions; if one for `planHandle` is not ended, record it on the claim and return it (200).
6. Otherwise create, record the subscription id on the claim, return 201.
7. Claim refused: row Completed and provider still shows it not ended, return it (200). Row Pending and fresh, 409. Row Unknown or stale Pending, settle by reference, then return it or take over. Row Completed but subscription ended or gone, take over and create.

**Endpoint results** (decided: `PublicApi/SubscriptionEndpoints/*` and `ExceptionMiddleware`; DTOs also carry a decimal `price`): plan DTO = handle, name, description, priceInCents, interval, intervalUnit; list carries `truncated`. Subscription DTO = id, planHandle, planName, priceInCents, currency, state, nextBillingAt. Errors: unknown plan 400; claim in progress 409; provider 422 as 422; outcome unknown 503 with "check my-subscriptions / retry" message; provider 401/403, other provider errors, transport and unreadable bodies 502; never put an SDK exception `Message` on the wire.

**Repo conventions** (pattern, then the one exemplar to imitate, under `src/`):
- MinimalApi `IEndpoint` with `AddRoute`/`HandleAsync`, scoped services passed through the route lambda, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, `.Produces<T>().WithTags(...)`: `PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`. All three new routes are authorized, no role. The scheme must be named: Identity's cookie scheme is also registered.
- Request/response classes in `{Endpoint}.{Name}.cs` files deriving `BaseRequest`/`BaseResponse`: `PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemRequest.cs`.
- Exception to status mapping: `PublicApi/Middleware/ExceptionMiddleware.cs`. It already maps `DuplicateException` to 409 and writes `exception.Message` for everything else.
- EF entity configuration: `Infrastructure/Data/Config/CatalogBrandConfiguration.cs`. `CatalogContextSeed` calls `Migrate()` on SQL Server, so the new table needs a migration there.

**User-secrets** (names only; `PublicApi.csproj` already has a `UserSecretsId`): `Maxio:ApiKey` from `$MAXIO_API_KEY`, `Maxio:Subdomain` from `$MAXIO_SITE_SUBDOMAIN`, `Maxio:ProductFamilyHandle` from `$MAXIO_DEFAULT_PRODUCT_FAMILY`; leave `Maxio:BaseUrl` unset. Do not echo the values.

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.**

Every operation ends `(..., RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`. All are on server group `Production`, Basic auth. `Req` = `MaxioAdvancedBilling.Requests`, `Mod` = `MaxioAdvancedBilling.Models`, `Err` = `MaxioAdvancedBilling.Errors`, `Raw` = `MaxioAdvancedBilling.Core.ErrorResponse.RawError`.

| Call | Signature and request members | Body fields sent | Response and fields read | Error | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` (`GET /product_families/{product_family_id}/products.json`) | `ListProductsForProductFamily(Req.ProductFamilies.ListProductsForProductFamilyRequest request, ...)`: `ProductFamilyId: string, required` (numeric id, or handle prefixed `handle:`), `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<Mod.ProductResponse>`; `.Product` (required) `Mod.Product`: `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): Mod.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?` (skip archived) | Case A `ApiException<Err.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError(out Raw?)` | `page`/`per_page` on the record; no SDK pager | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| `client.Customers.ReadCustomerByReference` (`GET /customers/lookup.json`) | `ReadCustomerByReference(Req.Customers.ReadCustomerByReferenceRequest request, ...)`: `Reference: string, required` | none | `Mod.CustomerResponse`; `.Customer` (required) `Mod.Customer`: `Id (id): int?`, `Reference (reference): string?` | Case B `ApiException<Raw>`: `ex.StatusCode`, `ex.Error.ReadAsString()` | none | map/operations/Customers.md. Missing customer = 404: UNVERIFIED (treat only 404 as absent; anything else is a failure) |
| `client.Customers.CreateCustomer` (`POST /customers.json`) | `CreateCustomer(Req.Customers.CreateCustomerOperationRequest request, ...)`: `Body: Mod.CreateCustomerRequest?` (always set) | `Mod.CreateCustomerRequest.Customer (customer): Mod.CreateCustomer, required` with `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (always set; documented unique, one customer per reference). Address, phone, tax fields left out | `Mod.CustomerResponse`; `.Customer.Id (id): int?` (treat null as failure) | Case A `ApiException<Err.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out Mod.CustomerErrorResponseModel?)` [422], `TryGetRawError(out Raw?)`. `.Errors (errors): Mod.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetCustomerError(out Mod.CustomerError?)` (`.Customer: string?`), `TryGetUnknown(out JsonElement)` | none | map/operations/Customers.md; Api/Customers.cs remarks; Models/CreateCustomer.cs; Models/CustomerErrorResponseModel.cs; Models/AnyOf/ErrorsCustomerErrorResponse.cs |
| `client.Customers.ListCustomerSubscriptions` (`GET /customers/{customer_id}/subscriptions.json`) | `ListCustomerSubscriptions(Req.Customers.ListCustomerSubscriptionsRequest request, ...)`: `CustomerId: int, required` | none | `IReadOnlyList<Mod.SubscriptionResponse>`; `.Subscription: Mod.Subscription?` (fields below) | Case B `ApiException<Raw>` | none (no page parameters) | map/operations/Customers.md |
| `client.Subscriptions.CreateSubscription` (`POST /subscriptions.json`) | `CreateSubscription(Req.Subscriptions.CreateSubscriptionOperationRequest request, ...)`: `Body: Mod.CreateSubscriptionRequest?` (always set) | `.Subscription (subscription): Mod.CreateSubscription, required`, no member of which is `required`: send `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?`. `PaymentCollectionMethod (payment_collection_method): Mod.Enums.CollectionMethod?` omitted (see note). Left out: product_id, price point, customer_reference/attributes, payment profile/card/bank, coupons, components, billing-date fields | `Mod.SubscriptionResponse`; `.Subscription?` (treat null as unknown outcome) | Case A `ApiException<Err.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out Mod.ErrorListResponseModel?)` [422] (`.Errors (errors): IReadOnlyList<string>, required`), `TryGetRawError(out Raw?)` | none | map/operations/Subscriptions.md; Api/Subscriptions.cs remarks; Models/CreateSubscription.cs; Models/ErrorListResponseModel.cs |
| `client.Subscriptions.FindSubscription` (`GET /subscriptions/lookup.json`) | `FindSubscription(Req.Subscriptions.FindSubscriptionRequest request, ...)`: `Reference: string?` (always set) | none | `Mod.SubscriptionResponse`; `.Subscription?` | Case A `ApiException<Err.FindSubscriptionError>`: `TryGetNoContent(out Raw?)` [404], `TryGetRawError(out Raw?)` | none | map/operations/Subscriptions.md; Errors/FindSubscriptionError.cs |

**`Mod.Subscription` fields read** (Models/Subscription.cs): `Id (id): int?`, `State (state): Mod.Enums.SubscriptionState?`, `Reference (reference): string?`, `ProductPriceInCents (product_price_in_cents): long?` (the price on this subscription; fall back to `Product.PriceInCents`), `Currency (currency): string?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (next charge attempt; fall back to `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`), `Product (product): Mod.Product?` (`Handle`, `Name`).

**Payment collection note.** VERIFIED live: with the collection method omitted, the $299 signup returned 422 "No payment method was on file". `MaxioBillingGateway.CreateSubscriptionAsync` sends `CollectionMethod.Remittance`, and the subscription comes back `active`.

**`handle:` prefix.** VERIFIED live: the provider accepts the escaped `handle%3A...` form, so no family id lookup is needed. A missing customer reference returns 404 (also verified).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The caller's `planHandle` must be a non-archived product handle returned for the configured product family | `CreateSubscription` (`product_handle`) is valid only for values from `ListProductsForProductFamily` | Billing service subscribe method, against the same paged plan read `GET /api/subscription-plans` uses, before any claim or write |

### Enum values

- `Mod.Enums.SubscriptionState` (open string enum; `.Value`): `pending`, `failed_to_create`, `trialing`, `assessing`, `active`, `soft_failure`, `past_due`, `suspended`, `canceled`, `expired`, `paused`, `unpaid`, `trial_ended`, `on_hold`, `awaiting_signup`. Members are PascalCase (`SubscriptionState.Canceled`). Proposal for "ended, may subscribe again": `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`; everything else, including unknown values, blocks a second subscription (decided: `CustomerSubscription.IsEnded`). Source: Models/Enums/SubscriptionState.cs
- `Mod.Enums.IntervalUnit`: `Day`, `Month` (`.Value` = `day`, `month`).
- `Mod.Enums.CollectionMethod`: `Automatic`, `Remittance`, `Prepaid`, `Invoice`.

### Client, auth and server facts

| Fact | Detail | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>)` (namespace `MaxioAdvancedBilling`), returns `IHttpClientBuilder`; client is a singleton; named `HttpClient` = `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName`; the callback gets no `IServiceProvider`, so capture configuration | ServiceCollectionExtensions.cs |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | sdk-map.md Servers & auth |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (also `Eu`) | Servers/ServerEnvironment.cs |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (default is the literal `subdomain`); template `https://{site}.chargify.com` | Servers/ProductionOptions.cs |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <value>`; the SDK only trims a trailing `/` and substitutes `{site}` if present | Core/Models/UrlTemplate.cs |
| Tuning types | `options.Timeout: TimeSpan`; `options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries, Delay }`; `options.Logging` is `...Core.Configuration.LoggingOptions` (`with { LogRequestBody = false }`); per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }` | sdk-map.md; Core/RequestOptions.cs |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException`, `ApiException`, `ApiException<T>`, `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException`, `AuthSchemeException` | Core/Exceptions/ |

**Build facts.**
- The SDK targets `net10.0;netstandard2.0` with C# 14 and has its own `Directory.Packages.props`. The app (net8.0) consumes the `netstandard2.0` build. SDK 10.0.400 is installed here.
- `ServerEnvironment.Default()` is a C# 14 static extension member and the app compiles at the net8.0 default language version: write `ServerEnvironment.Us`.
- That build needs `System.Text.Json` 10.0.16. `ApplicationCore` references `System.Text.Json` directly at the central 8.0.3, so referencing the SDK from `ApplicationCore` would be a package downgrade error. Reference it from `PublicApi` only, and keep SDK types out of ApplicationCore and Infrastructure.
- The reference path points into the plugin install directory. Dockerfile, CI and other machines cannot build PublicApi without it. Say so at hand-off.

## 3. Trap notes

- Step 3, registration: a singleton client over a factory-made `HttpClient` has a connection-lifetime hazard (stale DNS until restart). MUST load `maxio-advanced-billing:dotnet-client-initialization`
- Step 3, credentials: a blank credential and a missing one behave differently, and unset options can be filled from somewhere you did not intend. MUST load `maxio-advanced-billing:dotnet-authentication`
- Step 5, calls: request records, body envelopes and response envelopes are three different layers; passing or reading at the wrong one fails the build or yields nulls. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`
- Step 5, mapping: nearly every response field is nullable and states are open enums, not C# enums; a `switch` or `!` written on assumption breaks on live data. MUST load `maxio-advanced-billing:dotnet-models`
- Step 5, errors: operations in scope mix Case A and Case B, and catching the wrong generic compiles but never matches. MUST load `maxio-advanced-billing:dotnet-error-handling`
- Step 5, errors (required hazard): a body that does not match its declared type, whether a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape, surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). MUST load `maxio-advanced-billing:dotnet-error-handling`
- Step 7, writes: your own deadline firing and a per-attempt timeout do not reach the `catch` as the same type; missing one skips unknown-outcome settlement. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 7, writes: with default retry settings some failures still resend a `POST`. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 3, resilience: what `Timeout` bounds is not what the name suggests; a wrong reading blows the request budget. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 6, plan listing: the SDK will not fetch a second page for you, and a naive loop is either truncated or unbounded. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 3, logging: what the built-in logger writes (and an environment switch that widens it) matters because bodies here carry email and name. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- Step 9, tests: the stub seam and how transport failures must be simulated to exercise the real catch paths. MUST load `maxio-advanced-billing:dotnet-testing`
- Step 4, claim store (EF, not SDK): a refused insert leaves the entity tracked in that `DbContext`, and the in-memory and SQL Server providers may not raise the same exception type for a duplicate key. Prove the refusal with a test on the in-memory provider.
- Step 9, existing tests (not SDK): both `PublicApiIntegrationTests` and `FunctionalTests` boot `Program`; startup validation fails them without placeholder `Maxio` settings. `FunctionalTests` runs as environment `Testing`, which does not load user-secrets.

## 4. REQUIRED READING (load all before implementing)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 3 registration |
| `maxio-advanced-billing:dotnet-authentication` | step 3 credentials and fail-fast |
| `maxio-advanced-billing:dotnet-calling-endpoints` | step 5 calls |
| `maxio-advanced-billing:dotnet-models` | steps 5 to 8 payloads and mapping |
| `maxio-advanced-billing:dotnet-error-handling` | steps 5, 7, 9 error boundary |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 3, 6, 7 retries, timeouts, paging, logging |
| `maxio-advanced-billing:dotnet-testing` | step 9 |

Hazard row (verbatim): a body that does not match its declared type, whether a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape, surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `Maxio:` to a settings class and validate at startup (`ValidateOnStart`): `ApiKey` and `ProductFamilyHandle` non-blank; `Subdomain` non-blank unless `BaseUrl` is set; `BaseUrl`, if set, an absolute http(s) URI. Password is the literal `x`. Set `BasicAuth` from configuration; do not rely on the SDK's own environment fallback. |
| 2 | Secret sourcing and rotation | user-secrets in Development; environment (`Maxio__ApiKey`) or the host's secret store elsewhere. Options are built once, when the client is first resolved, so rotation needs a restart. Rotation without restart is not required. |
| 3 | Total timeout budget | 30 s per inbound request, enforced by a deadline token owned by the billing service; per-attempt `Timeout` = 10 s. Once a write starts, its deadline is not linked to `HttpContext.RequestAborted` (a disconnect must not abandon it). The post-failure re-read gets its own 10 s token, so worst case is about 40 s. |
| 4 | Retries | Reads: `MaxRetries = 2`, `Delay` = 500 ms. `CreateCustomer` and `CreateSubscription`: per-call `MaxRetries = 0`. |
| 5 | Idempotency and ambiguous writes | Neither request record has a key member; the injected `Idempotency-Key` header is not one. `CreateCustomer`: `reference` is documented unique, so reconcile with `ReadCustomerByReference` (also after any 422 before reporting it). `CreateSubscription`: send `reference`; its uniqueness is not documented (UNVERIFIED), so the app claim is the guard and `FindSubscription` the reconciliation. |
| 6 | Observability | Information: Maxio customer/subscription ids on create. Warning: provider refusals with status and error strings, unknown outcomes. Error: 401/403, 404, credentials that cannot be applied. No email or customer reference in app logs. The request `CorrelationId()` is not logged, following the existing endpoints. |
| 7 | Sensitive data | Yes: email, name and an email-bearing reference in JSON request bodies. `LogRequestBody = false` set explicitly; `LoggerFactory` is filled from DI by the registration (confirm non-null, which disables `MAXIO_ADVANCED_BILLING_LOG`). No form bodies in scope, so no deny-list additions. No card data. |
| 8 | Environment selection | `ServerEnvironment.Us`, server group `Production` only (`Ebb` unused). `Maxio:BaseUrl` overrides verbatim (an EU site sets it to `https://{subdomain}.ebilling.maxio.com`), else `Maxio:Subdomain`. The SDK declares no sandbox environment: test traffic goes to the sandbox **site** named by configuration; automated tests stub HTTP and never reach Maxio. |
| 9 | Duplicate prevention under concurrency | Claim rows in `CatalogContext`, primary key = claim key; see DUPLICATE CLAIMS. Persistent on SQL Server; in in-memory mode it lasts one process, and the provider check (flow step 5) covers restarts. |
| 10 | Partial results | Plan read capped; `truncated` flag on the response (PAGED READS). |
| 11 | Unknown outcomes | Settle in the write's own `catch` by re-reading; if still not found, mark the claim Unknown and answer 503; the next `POST` settles it from that row. See UNKNOWN OUTCOMES. |
| 12 | Missing local records | `my-subscriptions` starts from the token's username: `ReadCustomerByReference`, 404 gives an empty list. Completed claim whose subscription the provider no longer shows: check `FindSubscription` by its reference, then take over and create. No claim but a live subscription at the provider (after restart): adopt it. |

**DUPLICATE CLAIMS**

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` claim table, key `customer:{customerReference}`; released once the customer is confirmed or the provider refuses; kept as Unknown when the outcome is unknown | Primary key refuses the second insert; takeover of an Unknown or stale row is guarded by a concurrency token | `EfSubscriptionClaimStore.TryAddAsync`: `catch (ArgumentException)` (in-memory) and `catch (DbUpdateException)` naming `PK_SubscriptionClaims` | `SubscriptionService.EnsureCustomerAsync`: claim `_claims.TryAddAsync`, then `CreateCustomerAsync` calling `_billing.CreateCustomerAsync` |
| `CreateSubscription` | Same table, key `subscription:{customerReference}:{planHandle}`; kept as the user-to-subscription record on success; released when the provider refuses | Primary key refuses the second insert; takeover of an ended or stale row is guarded by a concurrency token | `EfSubscriptionClaimStore.TryAddAsync`: the same two `catch` clauses | `SubscriptionService.EnsureSubscriptionAsync`: claim `_claims.TryAddAsync`, then `CreateSubscriptionAsync` calling `_billing.CreateSubscriptionAsync` |

A stale Pending row (older than 2 minutes) is treated as Unknown, so a crash cannot block a user permanently. An Unknown row may be taken over after a re-read finds nothing and it is older than that window.

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plans endpoint and plan validation) | `PerPage = 200`, max 5 pages; stop on a short page | `Truncated` property on the plan-list result and the `GET /api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.Truncated` |

**UNKNOWN OUTCOMES**

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference | `catch` in `SubscriptionService.CreateCustomerAsync` (`SettleAsync`); unsettled: `MarkUnknownAsync` in `EnsureCustomerAsync` | `ALostCustomerResponseIsSettledByReference` |
| `CreateSubscription` | `FindSubscription`, then `ListCustomerSubscriptions` | subscription reference stored on the claim (second read: plan handle and not-ended state) | `catch` for `OutcomeUnknown` in `SubscriptionService.CreateSubscriptionAsync` | `ALostSubscriptionResponseIsSettledByReference`, `AnUnsettledWriteIsNotResentUntilTheSettleWindowHasPassed` |

"Unknown" covers connection failure, timeout, own-deadline cancellation, provider 5xx/408, and an unreadable 2xx body.

## 6. Assumptions & Blockers

No blockers. Assumptions, all taken without a user to ask (headless run):

1. Identity is the token's username (email); the Maxio customer reference derives from it. A renamed account would map to a new customer.
2. Maxio requires first and last name and `ApplicationUser` has neither: use the email local part as first name and `eShopOnWeb` as last name (decided: `SubscriptionService.CreateCustomerAsync`).
3. `planHandle` is required on `POST /api/subscriptions`. No default is hard-coded: the task's "default subscribe target" `eshop-pro` belongs to this seed, the build must run against other catalogs, and the mandated `Maxio:` keys include no default-plan key. Verification examples pass `eshop-pro`.
4. One not-ended subscription per user per plan; subscribing to a different plan creates a second subscription, with no upgrade/downgrade flow (decided: claim key and `CustomerSubscription.IsLiveFor`).
5. The metered component `api-call` needs no action: the task asks for no usage reporting. No storefront UI: "reflected in their account" means `GET /api/my-subscriptions`.
6. `MAXIO_ENVIRONMENT` (value `US` here) is not bound, because the mandated key list has no environment key; US is the default and an EU site uses `Maxio:BaseUrl`.
7. In in-memory mode claims and the mapping vanish on restart; the provider is the source of truth for reads and the pre-create check. The shared sandbox may already hold the demo user's customer or subscription from an earlier run, so a first `POST` can correctly return 200 with the existing one.
8. Environment check differs from the task text: the ASP.NET Core 8.0.31 runtime is installed (SDK is 10.0.400 only). Still set `rollForward: latestMajor` as asked. Run with `ASPNETCORE_ENVIRONMENT=Development` (required for user-secrets) and `UseOnlyInMemoryDatabase=true`, on the assigned ports from `launchSettings.json`.
9. Verified live: 404 for a missing customer reference, the escaped `handle:` prefix, and that signup needs a collection method (`Remittance`). Subscription reference uniqueness stays UNVERIFIED; nothing relies on it.
