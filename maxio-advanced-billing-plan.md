# Maxio Advanced Billing — subscription billing for eShopOnWeb (plan and contract sheet)

SDK: `MaxioAdvancedBilling` .NET source at plugin-relative `sdk/dotnet/`. All source paths below are relative to it.
Server groups used: `Production` only (`Ebb` not touched).

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | Prerequisites: let `global.json` roll forward (`latestMajor`); add a `ProjectReference` to `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Recommended home: `src/PublicApi` (Web does not then depend on the SDK). `net8.0` consumes the SDK's `netstandard2.0` asset, which asks for `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.x, while `Directory.Packages.props` pins `System.Text.Json` 8.0.3 (referenced by ApplicationCore). If restore reports a downgrade or version conflict, raise the pin there. | none |
| 2 | Settings bound from `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated at startup; load secrets into user-secrets for `src/PublicApi` (suppress the command's output, it echoes what it stores). Give `tests/PublicApiIntegrationTests/appsettings.test.json` obviously fake, non-secret `Maxio:` values, or the new startup check breaks the existing test host. | none |
| 3 | Register the SDK client (`AddMaxioAdvancedBillingClient`) and one gateway/service class that fronts every SDK call (budget, error translation, logging). | none |
| 4 | `GET /api/subscription-plans` (JWT): products of the configured family, archived excluded. | `ProductFamilies.ListProductsForProductFamily` |
| 5 | Local claim entity in `CatalogContext` (string primary key) plus an EF migration for the SQL Server path (`src/Infrastructure/Data/Migrations`). | none |
| 6 | `POST /api/subscriptions` (JWT), body carries the plan handle: validate handle, claim, ensure customer, look for an existing subscription, create, release claim. Returns plan, price, state, next billing date. | `ProductFamilies.ListProductsForProductFamily`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription` |
| 7 | `GET /api/my-subscriptions` (JWT): customer by reference (no customer means empty list, never create on a read), then its subscriptions. | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 8 | Error mapping to HTTP, tests with a stubbed `HttpClient`, then live sandbox run (subscribe twice and concurrently; restart and re-read). | all |

Application facts read from the code (they drive the design):

- Endpoint pattern exemplar: `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (`IEndpoint<IResult, TRequest, ...>`, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the route lambda; services arrive as lambda parameters).
- The token carries only `ClaimTypes.Name` (the username **as typed at login**) and roles; there is no user-id claim (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`).
- Identity users are seeded without fixed ids (`AppIdentityDbContextSeed.cs`), so under the in-memory database the user id changes on every restart. It must not be the Maxio customer reference.
- `ApplicationUser` has no first or last name; it has `UserName` and `Email`.
- `src/PublicApi/Middleware/ExceptionMiddleware.cs` maps `DuplicateException` to 409 and everything else to 500 **with `exception.Message` on the wire**.
- Persistence: EF Core `CatalogContext`; `IRepository<T>` needs `IAggregateRoot`; `BaseEntity.Id` is a generated `int`.

## 2. CONTRACT SHEET

**Signatures are generated code, verbatim — each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
**Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every operation also takes `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default` (omitted from the signatures below).

| Controller / signature | Request record and members | Body model and fields | Response and fields read | Error case · accessors · payload | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(request)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` **required** (id, or `handle:` + family handle); `Page: int` = 1; `PerPage: int` = 20, max 200; `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `.Product` (`product`, required) is `MaxioAdvancedBilling.Models.Product`: `Id` (`id`): `int?`, `Name` (`name`): `string?`, `Handle` (`handle`): `string?`, `Description` (`description`): `string?`, `PriceInCents` (`price_in_cents`): `long?`, `Interval` (`interval`): `int?`, `IntervalUnit` (`interval_unit`): `MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt` (`archived_at`): `DateTimeOffset?` | **A**: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>` · `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` [other] | page-number (`Page`/`PerPage`), no SDK pager: loop yourself | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(request)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` **required** | none | `MaxioAdvancedBilling.Models.CustomerResponse`; `.Customer` (`customer`, required) is `MaxioAdvancedBilling.Models.Customer`: `Id` (`id`): `int?`, `Reference` (`reference`): `string?`, `Email` (`email`): `string?` | **B**: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` · `StatusCode`, `ReadAsString()` | none | `map/operations/Customers.md`; `Models/Customer.cs` |
| (same) miss behaviour | The map declares no status for "no such reference". Treat **only** HTTP 404 as absent; every other failure, including an unreadable body, is an error and never leads to a create. **Confirmed on the sandbox: an unknown reference answers 404.** | | | | | live call |
| `client.Customers.CreateCustomer(request)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` | `CreateCustomerRequest.Customer` (`customer`, **required**) is `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName` (`first_name`) **required**, `LastName` (`last_name`) **required**, `Email` (`email`) **required**, `Reference` (`reference`): `string?` (**always set**; Maxio allows one customer per reference) | `CustomerResponse` as above | **A**: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>` · `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422] · `TryGetRawError` [other]. Payload `.Errors` (`errors`) is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`: `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)` (`.Customer: string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Models/CustomerErrorResponseModel.cs`; `Models/AnyOf/ErrorsCustomerErrorResponse.cs`; `Api/Customers.cs` remarks |
| `client.Customers.ListCustomerSubscriptions(request)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` **required** | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; fields in the Subscription row below | **B**: `ApiException<RawError>` | none (no page parameters) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(request)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription` (`subscription`, **required**) is `MaxioAdvancedBilling.Models.CreateSubscription` (marks nothing required). Send: `ProductHandle` (`product_handle`): `string?`; `CustomerId` (`customer_id`): `int?`; `PaymentCollectionMethod` (`payment_collection_method`): `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` = `Remittance`. Deliberately left out: `product_id`, price-point fields, `customer_reference`, `customer_attributes`, `payment_profile_id` / `*_attributes`, `components`, `coupon_codes`, `reference`, `next_billing_at`, `currency` | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` (`subscription`, **nullable**: null on a success is an unknown outcome) | **A**: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>` · `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] (`Errors` (`errors`): `IReadOnlyList<string>` required) · `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Errors/CreateSubscriptionError.cs` |
| (same) collection method | No card is captured, and a remittance subscription's invoices are left open with no payment attempted (`Api/Invoices.cs` remarks). `CreateSubscription.cs` lists `remittance` for Relationship Invoicing sites and `invoice` for legacy Statements sites. Whether this sandbox accepts it, or would also accept the field omitted, only a live call settles: on the first run, confirm the create succeeds; if a 422 names the collection method, omit the field (site default) and record that here. **Confirmed on the sandbox: `remittance` is accepted (201, state `active`).** | | | | | live call |
| `MaxioAdvancedBilling.Models.Subscription` (read shape) | | | `Id` (`id`): `int?`; `State` (`state`): `MaxioAdvancedBilling.Models.Enums.SubscriptionState?`; `Product` (`product`): `MaxioAdvancedBilling.Models.Product?` (can be null); `ProductPriceInCents` (`product_price_in_cents`): `long?` (the subscribed price, may differ from the catalog); `Currency` (`currency`): `string?`; `NextAssessmentAt` (`next_assessment_at`): `DateTimeOffset?` (use as next billing date; fall back to `CurrentPeriodEndsAt`); `CurrentPeriodEndsAt` (`current_period_ends_at`): `DateTimeOffset?`; `ActivatedAt`, `CreatedAt`, `CanceledAt`: `DateTimeOffset?`; `CancelAtEndOfPeriod` (`cancel_at_end_of_period`): `bool?` | | | `Models/Subscription.cs` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be the handle of a non-archived product that the configured family's plan list returns (a successful lookup by handle would not prove that) | `Subscriptions.CreateSubscription` ← `ProductFamilies.ListProductsForProductFamily` | In the subscribe service method, before the claim and before any write: read the same plan list `GET /api/subscription-plans` serves and reject an absent handle (no SDK write). If the list was truncated, do not report the handle as nonexistent. |

The customer id is never caller-supplied: it comes only from `ReadCustomerByReference` / `CreateCustomer` for the token's own user.

### Enum values needed

Enums are SDK classes, not C# enums; the wire string is `.Value` (`Core/Enum/TypedEnum.cs`).

| Enum (`MaxioAdvancedBilling.Models.Enums`) | Members → wire | Source |
| --- | --- | --- |
| `SubscriptionState` | Live: `Active` active, `Assessing` assessing, `Pending` pending, `Trialing` trialing, `Paused` paused. Problem: `PastDue` past_due, `SoftFailure` soft_failure, `Unpaid` unpaid. End of life: `Canceled` canceled, `Expired` expired, `FailedToCreate` failed_to_create, `OnHold` on_hold, `Suspended` suspended, `TrialEnded` trial_ended. Also `AwaitingSignup` awaiting_signup | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` day, `Month` month | `Models/Enums/IntervalUnit.cs` |

Which states count as "already subscribed": every state except `canceled`, `expired`, `failed_to_create`, `trial_ended` (a null or unknown state counts as subscribed). `OnHold` and `Suspended` can resume, hence still counted. Decided in `CustomerSubscription.IsLive`.

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(o => ...)` (`MaxioAdvancedBilling.ServiceCollectionExtensions`) returns `IHttpClientBuilder`; client is a singleton, callback runs once at first resolution, `LoggerFactory` filled from the container | `ServiceCollectionExtensions.cs` |
| Options | `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions`: `BasicAuth`, `Environment`, `Server`, `Timeout`, `Retry` (`MaxioAdvancedBilling.Core.Configuration.RetryOptions`), `Logging` | `sdk-map.md` |
| Auth | `new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (`x` is the documented fixed literal). The SDK does **not** read `MAXIO_API_KEY`; its own variables are `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*`, so set `BasicAuth` in code | `sdk-map.md` Servers & auth |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) | `sdk-map.md` |
| Base URL | `Maxio:BaseUrl` set: `o.Server.Production.Us.BaseUrl = <value>` (verbatim). Unset: `o.Server.Production.Us.Site = <Maxio:Subdomain>` (template `https://{site}.chargify.com`; the default `Site` is the literal `subdomain`) | `Servers/ProductionOptions.cs` |

## 3. Trap notes

- Step 1: app DTOs named like SDK models (`CreateSubscriptionRequest`, `CustomerResponse`, `SubscriptionResponse`) collide or silently bind the wrong type. **MUST load `maxio-advanced-billing:dotnet-models`**
- Step 2: a missing or blank setting otherwise shows up only on the first live call, and the existing test host boots the same `Program`. **MUST load `maxio-advanced-billing:dotnet-authentication`**
- Step 3: what the singleton client's underlying connection does when the provider's DNS moves. **MUST load `maxio-advanced-billing:dotnet-client-initialization`**
- Step 3: which environment's server options are actually read, and when. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Step 3: what `Timeout` actually bounds, and what a caller really waits on default settings. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Step 4: nothing stops a hand-written page loop unless you do, and a capped list can look complete. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Steps 4 to 7: request record versus body wrapper versus response envelope; reads go one level down. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`**
- Steps 4 to 7: nearly every response member is nullable and states are not C# enums. **MUST load `maxio-advanced-billing:dotnet-models`**
- Step 5/6: a claim on a generated `int` key is never refused; a refused insert can stay tracked in the request's `DbContext` and break the next save; the store you run against decides which exception a duplicate raises (verify with a test on the in-memory provider, do not assume the relational type); a claim with no release or expiry locks a user out, and taking over an expired one must not let two callers through. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Step 6: which statuses resend a POST even though it is a write. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Step 6: a write can fail after Maxio acted, and a write cut off by your own whole-call budget or a disconnected caller does not reach the same catch as an SDK timeout; the follow-up read has its own requirements. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`**
- Step 8: Case A and Case B operations need different catches, and the existing middleware would put SDK type names and URLs on the wire and turn every provider fault into a 500. **MUST load `maxio-advanced-billing:dotnet-error-handling`**
- Step 8: where to fake the SDK so retries, timeouts and error bodies are exercised. **MUST load `maxio-advanced-billing:dotnet-testing`**

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 3 |
| `maxio-advanced-billing:dotnet-authentication` | 2, 3 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4, 6, 7 |
| `maxio-advanced-billing:dotnet-models` | 1, 4, 6, 7 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 3, 4, 5, 6 |
| `maxio-advanced-billing:dotnet-error-handling` | 6, 7, 8 |
| `maxio-advanced-billing:dotnet-testing` | 8 |

Hazard (always): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Source is `IConfiguration` (`Maxio:`), filled from user-secrets / environment. Options validation with `ValidateOnStart`: `Maxio:ApiKey` and `Maxio:ProductFamilyHandle` non-blank; `Maxio:Subdomain` non-blank unless `Maxio:BaseUrl` is set; `BaseUrl`, when set, an absolute http(s) URI. Messages name the key, never a value. `Password` is the constant `x`. |
| 2 | Secret sourcing & rotation | User-secrets (Development) or `Maxio__ApiKey` environment variable; nothing secret in any repo file. Read once when the singleton client is first resolved; rotation needs a restart (accepted). |
| 3 | Total timeout budget | 30 s per inbound request across all its Maxio calls, enforced by a linked `CancellationTokenSource` (request abort + deadline) in the gateway; per attempt `options.Timeout` = 10 s. A reconciliation read after a failed write gets its own fresh 10 s. |
| 4 | Retry decision | Client `Retry.MaxRetries` = 2 (reads). `CreateCustomer` and `CreateSubscription` pass `new RequestOptions { MaxRetries = 0 }`. |
| 5 | Idempotency & ambiguous writes | Neither request record has an idempotency member. `CreateCustomer`: the unique customer `reference` is the real key; reconcile by `ReadCustomerByReference`. `CreateSubscription`: no key; local claim plus reconcile by `ListCustomerSubscriptions`. The injected `Idempotency-Key` header is not relied on. |
| 6 | Observability | `ILogger`: Information for subscribe outcomes (subscription id, customer id, plan handle); Warning for provider rejections (operation, HTTP status, provider error strings); Error for unknown outcomes and auth/config faults. The declared error models carry no correlation id; if a failed response carries an `X-Request-Id` header it is logged (its presence was not observed, so it may log empty). Implemented in `MaxioBillingGateway.Failure`. No usernames or emails in our log lines. |
| 7 | Sensitive data | No card or bank data. `CreateCustomer` body carries name and email: `LogRequestBody` stays off (default), no per-call `Trace`; `LoggerFactory` is assigned by the DI extension from the container. No form bodies, so no deny-list additions. |
| 8 | Environment selection | `Production` group, `Us` environment; per deployment either `Maxio:Subdomain` or `Maxio:BaseUrl`. The SDK declares no sandbox environment: test traffic is kept off live data by pointing dev/test at the sandbox site's subdomain and API key; automated tests use a stubbed `HttpClient` or fake values. `Ebb` unused. |
| 9 | Duplicate prevention | DUPLICATE CLAIMS below; store is `CatalogContext` (durable on SQL Server; per process with the in-memory provider, see §6). |
| 10 | Partial results | PAGED READS below. |
| 11 | Unknown outcomes | UNKNOWN OUTCOMES below; if the re-read also fails, keep the claim marked unknown (with expiry) and answer "outcome unknown, retry later" (503); the next attempt re-reads Maxio before writing. |
| 12 | Missing local records | No read depends on a local record: identity comes from the token and Maxio is looked up by reference. No customer at Maxio: `GET /api/my-subscriptions` returns an empty list. A missing claim row is the normal idle state. |

### DUPLICATE CLAIMS

One claim row per user (key = customer reference) covers both writes of a subscribe. Order: claim → SDK reads/writes → release. Release on success and on a definite provider refusal; keep (marked unknown, expiring) when unsettled. A refused second caller gets the existing subscription if Maxio already shows it, otherwise 409 (`DuplicateException` convention).

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | Claim entity in `CatalogContext`, primary key = customer reference | Primary-key refusal of the second insert (backstop at Maxio: one customer per reference) | `catch` around the claim insert in `SubscriptionClaimStore.TryAcquireAsync`, for the store's duplicate-key exception | Claim: `SubscriptionClaimStore.TryAcquireAsync`, called by `SubscriptionService.SubscribeAsync`; then SDK call: `MaxioBillingGateway.CreateCustomerAsync`, reached through `SubscriptionService.EnsureCustomerAsync` |
| `Subscriptions.CreateSubscription` | Same claim entity and key | Primary-key refusal of the second insert | Same `catch`, before any SDK write | Claim: `SubscriptionClaimStore.TryAcquireAsync`, called by `SubscriptionService.SubscribeAsync`; then SDK call: `MaxioBillingGateway.CreateSubscriptionAsync`, reached through `SubscriptionService.CreateSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` (`PerPage` 200; stop on a short page) | Maximum 10 pages, plus the 30 s budget | A boolean such as `isTruncated` on the plan-list result and on the `GET /api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync` sets `SubscriptionPlanList.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to `ListSubscriptionPlansResponse.IsTruncated` |

### UNKNOWN OUTCOMES

Unknown means: connection failure or SDK timeout, budget/abort cancellation during the write, a 5xx, an unreadable 2xx body, or a null `Subscription` on success.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` (also on a 422, which a duplicate reference produces) | Customer reference derived from the username | `catch` in `SubscriptionService.EnsureCustomerAsync` (re-reads through `TryReconcileAsync`) | `SubscriptionEndpointsTest.FindsTheCustomerWhenTheConnectionDropsAfterItWasCreated` |
| `Subscriptions.CreateSubscription` | `Customers.ListCustomerSubscriptions` | Customer id, matched on `Product.Handle` and a not-ended state | `catch` in `SubscriptionService.CreateSubscriptionAsync`; if unconfirmed, `SubscribeAsync` holds the claim (`SubscriptionClaimStore.HoldAsync`) and the next attempt re-reads before writing | `SubscriptionEndpointsTest.FindsTheSubscriptionWhenTheConnectionDropsAfterItWasCreated`, `HoldsFurtherAttemptsWhenTheOutcomeCannotBeEstablished` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions** (headless run: decided by the main agent, as implemented):

1. **Customer reference** = the token's username, lower-cased (the claim carries whatever casing was typed at login), not the Identity user id (regenerated on every in-memory restart). A renamed user would get a new Maxio customer. Decided as described: `SubscriberResolver.ResolveAsync`.
2. **Customer fields**: `Email` = the user's `Email` (fall back to username); `FirstName` = local part of the email; `LastName` = a fixed placeholder such as `eShopOnWeb`. Decided as described, with `eShopOnWeb`: `SubscriberResolver.ResolveAsync`.
3. **Plan selection**: `POST /api/subscriptions` requires `productHandle`; no default handle is hard-coded, because `eshop-pro` is not one of the `Maxio:` keys and the build must run against another catalog. Decided as described: `CreateSubscriptionEndpoint.HandleAsync` (400 when missing) and `SubscriptionService.SubscribeAsync` (400 when not listed).
4. **Meaning of idempotent**: one live subscription per user and plan; repeating returns the existing one (200, versus 201 when created); subscribing to a different plan is allowed and creates a second subscription; no upgrade, downgrade or cancel. Decided as described: `SubscriptionService.SubscribeAsync`; a second request while the first is in flight gets 409.
5. **No card capture**: subscriptions are created with `payment_collection_method` = remittance (invoice-billed). Confirmed on the sandbox: accepted (201, state `active`).
6. **Metered component `api-call`** is not used; the request asks for browse, subscribe and view only.
7. **US hosting** (`MAXIO_ENVIRONMENT` is `US` on this machine). No extra `Maxio:` key is introduced for environment; an EU site is reached through `Maxio:BaseUrl`.
8. **Claim durability**: with `UseOnlyInMemoryDatabase=true` the claim lasts one process and does not coordinate multiple instances; with SQL Server it is durable and shared once the migration is applied. Reads always come from Maxio, so subscriptions survive restarts.
9. **SDK reference is machine-local** (a `ProjectReference` into the plugin directory): other machines, CI and the PublicApi Dockerfile cannot build without it. Say so at hand-over.
10. **HTTP mapping**: provider 422 → 422 with its error strings; provider 401/403 and family-not-found → 502 (our configuration); 429 → 503; connection, timeout, 5xx, unreadable body → 502/503; never SDK exception text on the wire. Decided: `MaxioBillingGateway.CallAsync`/`FromStatus` and `ExceptionMiddleware.StatusCodeFor` (422 rejected, 502 configuration, 503 rate limit, unavailable or unknown outcome).
