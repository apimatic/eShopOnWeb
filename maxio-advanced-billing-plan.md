# Maxio Advanced Billing: subscription billing for eShopOnWeb (plan and contract sheet)

SDK: `MaxioAdvancedBilling` .NET source shipped in the plugin at `sdk/dotnet/` (all source paths below are relative to it).

## 1. Scope and sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | `global.json` `rollForward: latestMajor` (task). Add a `ProjectReference` from **`src/PublicApi` only** to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. The SDK has its own `Directory.Packages.props`, so add no `PackageVersion` for it. Load `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` into PublicApi user-secrets from the env vars (`UserSecretsId` already exists in `PublicApi.csproj`; launch profile is Development). | none |
| 2 | Settings class bound from section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, SDK client registration | client construction |
| 3 | Claim store: entity, EF configuration, `DbSet` on `CatalogContext`, **plus a migration** (the seeder calls `Migrate()` on SQL Server) | none |
| 4 | Billing service in PublicApi (the one place that calls the SDK): list plans, ensure customer, subscribe, list mine, translate errors, reconcile unknown outcomes | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 5 | Endpoints `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions` | via step 4 |
| 6 | Tests (stubbed HTTP), keep existing integration tests booting, live sandbox verification, short README note | all |

Subscribe flow (step 4): read plans, check `productHandle` is in them; `ReadCustomerByReference`; if 404, claim then `CreateCustomer`; claim (user, plan); `ListCustomerSubscriptions` and return an existing live subscription to that plan if any; else `CreateSubscription`; release the claim; return plan, price, state, next billing date.

`GET /api/my-subscriptions`: `ReadCustomerByReference` (404 means empty list; never create on a read), then `ListCustomerSubscriptions`. Maxio is the record; do not serve this from the local store.

### Application facts read from the codebase

| Fact | Exemplar |
| --- | --- |
| Endpoints implement `MinimalApi.Endpoint` `IEndpoint<IResult, ...>`; `AddRoute` maps the route; scoped services arrive as lambda parameters; `.Produces<T>().WithTags(...)` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| JWT must be named: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` (`AddIdentity` is also registered) | same file; `src/PublicApi/Program.cs` |
| The token carries `ClaimTypes.Name` = user name, plus role claims; no user id or email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| `ApplicationUser` adds nothing to `IdentityUser` (no first or last name) | `src/Infrastructure/Identity/ApplicationUser.cs` |
| `ExceptionMiddleware` writes `exception.Message` for unhandled errors (SDK messages carry the request URL, so translate before it) | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Records are EF Core in `CatalogContext`; configurations are picked up from the Infrastructure assembly; in-memory when `UseOnlyInMemoryDatabase` | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Dependencies.cs` |
| Existing MSTest integration tests boot `Program` through `WebApplicationFactory` | `tests/PublicApiIntegrationTests/ProgramTest.cs` |

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer whose property names are the record's own, never flat arguments.**
**WARNING: every SDK type is written fully qualified with the namespace its source path implies (the path for THAT type, not a neighbour's).**

All six operations: auth `BasicAuth`, server group `Production`, trailing parameters `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`, and an `...AsResult` sibling. None is SDK-paged. Errors are thrown as `MaxioAdvancedBilling.Core.Exceptions.ApiException<TError>` (`StatusCode`, `Headers`, `Error`).

| Controller . method (returns) | Request record and members | Body model and fields used (`wire`) | Response fields read | Error case | Source |
| --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(...)` returns `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (id, or handle prefixed `handle:`, so pass `"handle:" + Maxio:ProductFamilyHandle`); `Page: int = 1`; `PerPage: int = 20, max 200`; `IncludeArchived: bool?` (leave unset) | none | `ProductResponse.Product` (required) of `MaxioAdvancedBilling.Models.Product`, all optional: `Id int?` (`id`), `Name` (`name`), `Handle` (`handle`), `Description` (`description`), `PriceInCents long?` (`price_in_cents`), `Interval int?` (`interval`), `IntervalUnit MaxioAdvancedBilling.Models.Enums.IntervalUnit?` (`interval_unit`), `ArchivedAt` (`archived_at`), `RequireCreditCard bool?` (`require_credit_card`) | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(...)` returns `MaxioAdvancedBilling.Models.CustomerResponse` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `Customer` (required) of `MaxioAdvancedBilling.Models.Customer`: `Id int?`, `Reference string?`, `Email string?` | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. "No such customer" = `StatusCode == HttpStatusCode.NotFound` (confirmed live: a missing customer is 404; `FindSubscription` by reference was also confirmed live, 404 when unknown. Any other status or an unreadable body is a failure) | `map/operations/Customers.md`; `Models/Customer.cs` |
| `client.Customers.CreateCustomer(...)` returns `MaxioAdvancedBilling.Models.CustomerResponse` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (send it). No idempotency member | `CreateCustomerRequest.Customer` (`customer`, required) of `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName` (`first_name`, **required**), `LastName` (`last_name`, **required**), `Email` (`email`, **required**), `Reference` (`reference`, optional in type, always send) | `Customer.Id` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422], `TryGetRawError`. `CustomerErrorResponseModel.Errors` (`errors`) is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`: `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)` (field `Customer string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Models/CustomerErrorResponseModel.cs`; `Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions(...)` returns `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required`. No paging inputs | none | `SubscriptionResponse.Subscription` is **nullable** (`MaxioAdvancedBilling.Models.Subscription?`); fields in the row below. Whether the server ever truncates this list is **UNVERIFIED**; the API offers no page input | B: `ApiException<RawError>` | `map/operations/Customers.md`; `Models/SubscriptionResponse.cs` |
| `client.Subscriptions.CreateSubscription(...)` returns `MaxioAdvancedBilling.Models.SubscriptionResponse` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (send it). No idempotency member | `CreateSubscriptionRequest.Subscription` (`subscription`, required) of `MaxioAdvancedBilling.Models.CreateSubscription`, all optional in type, send: `ProductHandle` (`product_handle`), `CustomerId int?` (`customer_id`), `Reference` (`reference`, our per-attempt value). Not sent: price points, coupons, components, any payment profile or card or bank attributes. `PaymentCollectionMethod MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (`payment_collection_method`) omitted; RESOLVED live: the default is refused with 422 `No payment method was on file for the $299.00 balance`, so `CollectionMethod.Remittance` is sent (`MaxioBillingGateway.CreateSubscriptionAsync`) | `Subscription?`: `Id int?`, `State MaxioAdvancedBilling.Models.Enums.SubscriptionState?` (`state`), `Reference` (`reference`), `Product MaxioAdvancedBilling.Models.Product?` (`product`: `Name`, `Handle`, `Interval`, `IntervalUnit`), `ProductPriceInCents long?` (`product_price_in_cents`), `Currency string?` (`currency`), `NextAssessmentAt DateTimeOffset?` (`next_assessment_at`), `CurrentPeriodEndsAt DateTimeOffset?` (`current_period_ends_at`), `CreatedAt` | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] (`Errors IReadOnlyList<string>`, `errors`), `TryGetRawError` | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Models/Subscription.cs`; `Api/Subscriptions.cs` |
| `client.Subscriptions.FindSubscription(...)` returns `MaxioAdvancedBilling.Models.SubscriptionResponse` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set) | none | as above | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], `TryGetRawError` | `map/operations/Subscriptions.md` |

Next billing date: `NextAssessmentAt ?? CurrentPeriodEndsAt` (the model docs say the two diverge after a failed renewal; `next_assessment_at` is when capture is next tried). Source: `Models/Subscription.cs`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `productHandle` a caller sends must be the `Handle` of a non-archived product returned for the configured family (send Maxio's own handle value on) | `CreateSubscription` ← `ListProductsForProductFamily` | The billing service's subscribe method, before any claim or write. Customer ids and references are never caller-supplied; they come from the token |

### Enum values needed

| Type (`MaxioAdvancedBilling.Models.Enums`) | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup` (snake_case of each) | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | `Models/Enums/CollectionMethod.cs` |

These are open string enums, not C# enums. Decision: a subscription is **ended** (a new one may be created) when its state is `Canceled`, `Expired`, `FailedToCreate` or `TrialEnded`; every other value, including unknown or null, blocks a second one.

### Client construction, auth, server

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(o => ...)` (namespace `MaxioAdvancedBilling`); registers `MaxioAdvancedBilling.MaxioAdvancedBillingClient` as a singleton over a named `HttpClient`; returns `IHttpClientBuilder` | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Auth | `o.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` *Servers & auth* |
| Environment | `o.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default; `Eu` is the only other member) | `Servers/ServerEnvironment.cs` |
| Subdomain | `o.Server.Production.Us.Site = <Maxio:Subdomain>` (SDK default is the literal `"subdomain"`) | `Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `o.Server.Production.Us.BaseUrl = <value>`; a literal URL is used as-is (only a trailing `/` is trimmed) | `Servers/ProductionOptions.cs`, `Core/Models/UrlTemplate.cs` |
| Name collisions | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`, `.CreateCustomerRequest`, `.Customer`, `.Subscription`, `.Product` collide with likely app DTO names; name app types differently or alias | source paths above |
| Target | project is `net8.0`, so it consumes the SDK's `netstandard2.0` build, which depends on `System.Text.Json` 10.x and `Microsoft.Extensions.*` 10.x. `ApplicationCore` pins `System.Text.Json` 8.0.3 directly, so referencing the SDK from there would be a package downgrade: keep the reference in PublicApi and build the whole solution | `Directory.Packages.props` (SDK and repo) |

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| 2 | Handler and client lifetime, and when the options callback runs, decide whether later config or secret changes are ever seen | **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | A blank key is not the same as a missing one, and an unset credential can be filled from a source you did not intend | **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 4 | Passing inputs or the cancellation token in the wrong position compiles in some shapes and misbehaves | **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 4 | Response envelopes, optional members and open enums: what can be null, and how an unrecognised state reads | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 4 | Which failures are NOT `ApiException<TError>`, which are not SDK exceptions at all (your own cancelled token), and what leaks if they reach the existing middleware | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 2, 4 | Which POST failures the SDK resends by itself, what `Timeout` actually bounds, how page loops end, and what the default logger writes | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3 | A failed claim insert leaves the entity tracked in that `DbContext`, and the exception type differs by EF provider; a test must prove the refusal on the in-memory store | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** (*The same operation arriving twice*) |
| 6 | Where to stub the SDK, and how retries and backoff make a fake-transport test slow or count extra sends | **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Step |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 2 |
| `maxio-advanced-billing:dotnet-authentication` | 2 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4 |
| `maxio-advanced-billing:dotnet-models` | 4 |
| `maxio-advanced-billing:dotnet-error-handling` | 4, 5 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 2, 3, 4 |
| `maxio-advanced-billing:dotnet-testing` | 6 |

Hazard (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `IConfiguration` section `Maxio`. Host refuses to start if `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is null or whitespace, or if `Maxio:Subdomain` is blank while `Maxio:BaseUrl` is blank. The message names keys, never values. Password is the constant `"x"`. Existing integration tests boot `Program`, so the test project supplies obviously fake placeholder `Maxio:*` values (never real ones) |
| 2 | Secret sourcing and rotation | Development: .NET user-secrets; elsewhere: environment/secret provider using the same keys (`Maxio__ApiKey` form). Read once when the singleton client is first resolved; rotation needs a restart (not required here) |
| 3 | Total timeout budget | `options.Timeout` = 10 s per attempt, `Retry.MaxRetries` = 2; one 30 s `CancellationTokenSource` per inbound request, owned by the billing service and passed to every call. Reads link `RequestAborted`. From the claim onward in subscribe, do not link `RequestAborted` (a disconnect must not abandon a write mid-flight). Reconciliation re-reads get a fresh 10 s token, not the spent one |
| 4 | Write-retry ownership | `CreateSubscription`: the SDK may not resend it; pass `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }`. `CreateCustomer`: same setting, for one rule on writes. GETs keep SDK retries |
| 5 | Idempotency and ambiguous writes | Neither request record has a key member. `CreateCustomer`: real guard is `reference`, documented unique per customer (`Api/Customers.cs` remarks); reconcile with `ReadCustomerByReference`. `CreateSubscription`: no provider key (uniqueness of subscription `reference` is **UNVERIFIED**; do not rely on it); local claim plus a per-attempt `reference` stored on the claim before the call, reconciled with `FindSubscription` |
| 6 | Observability | Information: subscribe outcome (user name, plan handle, subscription id, created or existing). Warning: provider 4xx, claim conflicts, reconciliations. Error: 5xx, transport failures, unsettled outcomes, 401/403. Log operation, HTTP status, Maxio `errors` strings, our subscription reference and `HttpContext.TraceIdentifier`. The error body models carry no correlation id |
| 7 | Sensitive data | `CreateCustomer` carries name and email. `LogRequestBody` stays off; the DI extension assigns `LoggerFactory` from the container, keep it so. No card or bank data is in scope. Never log request bodies, emails or the API key in application logs |
| 8 | Environment selection | Group `Production` only (`Ebb` unused). Default `ServerEnvironment.Us` + `Maxio:Subdomain`; any other host (EU, stub) through `Maxio:BaseUrl`. The SDK declares no sandbox member: sandbox versus live is decided by the site and key, so development uses only the sandbox site's secrets, and tests use a stubbed `HttpClient` |
| 9 | Duplicate prevention | See DUPLICATE CLAIMS. Store: `CatalogContext` |
| 10 | Partial results | `GET /api/subscription-plans` response carries `isTruncated: true` when the page cap is hit; a plan not found in a truncated list is answered as a provider-side failure, not "unknown plan" |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Unknown means: `SdkConnectionException` (incl. `SdkTimeoutException`), `OperationCanceledException` from our own budget, `ResponseDeserializationException` with 2xx, or any 5xx/408. A definite 4xx releases the claim |

Caller-facing mapping (decision): unknown `productHandle` 400; in-progress claim 409; Maxio 422 on create 422 with its `errors`; Maxio 429 503; 401/403/404-on-family/5xx/transport/unreadable body 502; budget exhausted 504; unsettled subscribe outcome 503 with "status unknown, check My Subscriptions". No SDK message or URL reaches the response. New subscription 201; already subscribed 200.

### DUPLICATE CLAIMS

One claim table (`BillingClaims`) with a **string primary key**. Fields (`BillingClaim`): key, token (concurrency token; for a subscription it is the reference sent to Maxio), status (Pending, Unknown), created-at. A claim is released once its outcome is known, so there is no Completed state: the next request finds the subscription in Maxio. A claim older than 2 minutes is abandoned; a duplicate request waits up to 10 s for a Pending claim before answering 409.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `BillingClaims` in `CatalogContext`, key `customer:{customerReference}` | primary key | `BillingClaimStore.TryAddAsync`: `DbUpdateException` (relational) and `ArgumentException` (EF in-memory, confirmed by test). The waiting caller takes the claim once released, then finds the customer by reference | `SubscriptionBillingService.EnsureCustomerAsync` → `AcquireClaimAsync`, then `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | `BillingClaims` in `CatalogContext`, key `subscription:{customerReference}:{productHandle}` | primary key | same `catch`. Pending: wait, then 409. Unknown or expired: `SettleAbandonedSubscriptionAsync`. After release the next holder lists subscriptions and returns the live one (200) | `SubscriptionBillingService.SubscribeCustomerAsync` → `AcquireClaimAsync`, then `MaxioBillingGateway.CreateSubscriptionAsync` |

Order for both: claim, SDK call, record result; delete the claim when Maxio definitively refuses.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop on a page shorter than 200) | 10 pages | `isTruncated` boolean on the plans result and on `GET /api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync` (`PlanCatalog.IsTruncated`), copied in `SubscriptionPlanListEndpoint.HandleAsync` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer `reference` derived from the user name. Found: use it. Not found: release the claim (provider refuses a second customer with that reference) and answer 503 | `SubscriptionBillingService.EnsureCustomerAsync` catch → `ReconcileAsync` | `AConnectionLostAfterTheCustomerWasCreatedDoesNotCreateAnother`, `AConnectionLostWhileCreatingTheCustomerIsSettledByReference` |
| `CreateSubscription` | `FindSubscription` (also `ListCustomerSubscriptions` matching plan handle and non-ended state) | the per-attempt subscription `reference` stored on the claim. Found: return it. Not found or re-read fails: mark the claim Unknown; the next subscribe for that key and `GET /api/my-subscriptions` re-read and settle it; release only after 2 minutes with nothing found | `SubscriptionBillingService.SubscribeCustomerAsync` catch → `ReconcileAsync`; later `SettleAbandonedSubscriptionAsync`, `SettleUnknownClaimsAsync` | `AConnectionLostAfterTheCreateWasAppliedStillReportsTheSubscription`, `AnUnconfirmedCreateIsNotRepeatedUntilTheClaimExpires` |

## 6. Assumptions and Blockers

**Blockers:** none.

**Assumptions** (headless run; decided, not asked):

1. `POST /api/subscriptions` takes `{ "productHandle": "..." }`, required. No plan handle is hard-coded and no extra `Maxio:` key is added, so the task's "default subscribe target" is what a caller passes in verification, not a code default.
2. At most one live subscription per user **per plan**; subscribing to a second, different plan is allowed (`my-subscriptions` is plural; plan switching is out of scope).
3. Customer `reference` is derived from the token's user name (for example `eshop:{lowercased user name}`), not the Identity id, because the in-memory Identity store regenerates ids on restart and would create duplicate Maxio customers.
4. `Email` = the Identity user's email (fallback: user name); `FirstName` = the part before `@`; `LastName` = `eShopOnWeb`, because the app stores no names and both are required.
5. `MAXIO_ENVIRONMENT` resolves to `us` on this machine; it is not bound (the task fixes the four `Maxio:` keys). Non-US hosts use `Maxio:BaseUrl`.
6. Card-less signup for a paid plan: RESOLVED live. It is accepted with `payment_collection_method = remittance` and refused with the default.
7. With `UseOnlyInMemoryDatabase=true`, claims last one run only and do not span instances; after a restart the Maxio-side lookups (customer by reference, subscription list) still prevent duplicates for sequential requests. Cross-instance protection needs the SQL Server store.
8. The SDK `ProjectReference` path is local to this machine's plugin install; say so at hand-over. The SDK uses C# 14, so building needs the .NET 10 SDK (present).
