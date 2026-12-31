# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK: `MaxioAdvancedBilling` .NET, source at plugin-relative `sdk/dotnet/`. All "source" paths below are relative to that root unless they start with `src/PublicApi`, `src/Infrastructure` or `tests/` (this repo).

Endpoints (all JWT-authenticated): `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`.

## 1. Scope & sequence

| # | Step | Operations | Notes |
| --- | --- | --- | --- |
| 1 | Build setup: `global.json` `rollForward: latestMajor`; `dotnet add src/PublicApi/PublicApi.csproj reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` | none | Referenced from `PublicApi` only, so `Web` does not depend on the machine-local path. |
| 2 | Settings bound from section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated at startup; put real values in PublicApi **user-secrets** (UserSecretsId already exists); register client | none | `AddMaxioAdvancedBillingClient` |
| 3 | Billing interface + DTOs + claim entity in `ApplicationCore`; claim EF config in `src/Infrastructure/Data/Config`, `DbSet` in `CatalogContext`, a migration under `Data/Migrations` for SQL Server | none | DUPLICATE CLAIMS below |
| 4 | Plan catalog service | `ProductFamilies.ListProductsForProductFamily` (fallback `ListProductFamilies`) | |
| 5 | Subscribe service: validate plan, ensure customer, check existing, claim, create, record, settle unknowns | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` | |
| 6 | My-subscriptions service (always read from Maxio) | `ReadCustomerByReference`, `ListCustomerSubscriptions` | |
| 7 | Three endpoints in `src/PublicApi/SubscriptionEndpoints/`, plus error translation | none | Imitate `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (scoped services as route-lambda parameters, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, request/response classes derived from `BaseRequest`/`BaseResponse`) and `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| 8 | Tests (stubbed `HttpClient`), build, then live sandbox walk-through: authenticate, list plans, subscribe twice, my-subscriptions, restart and subscribe again | all above | |

Application facts read from the code (they drive the design):

- The JWT carries `ClaimTypes.Name` = the username **as typed at login** (`AuthenticateEndpoint` passes `request.Username` to `IdentityTokenClaimService`). Resolve it with `UserManager<ApplicationUser>.FindByNameAsync` and use the stored `UserName`, never the raw claim.
- `ApplicationUser.Id` is a GUID regenerated on every run under `UseOnlyInMemoryDatabase=true`. The stored `UserName` is stable.
- `ExceptionMiddleware` writes `exception.Message` into the 500 body.
- `tests/PublicApiIntegrationTests` boots this host; `Program.cs` adds `appsettings.test.json` after user-secrets. Startup validation requires placeholder (non-secret) `Maxio` values in that test file, so tests never reach the sandbox.

## 2. CONTRACT SHEET

> WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.

Every signature ends `, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`, abbreviated `...)`. `RequestOptions` is `MaxioAdvancedBilling.Core.RequestOptions` (`Timeout: TimeSpan?`, `MaxRetries: int?`). Prefixes: `Req.` = `MaxioAdvancedBilling.Requests.`, `M.` = `MaxioAdvancedBilling.Models.`, `E.` = `MaxioAdvancedBilling.Errors.`; `ApiException<T>` is `MaxioAdvancedBilling.Core.Exceptions`; `RawError` is `MaxioAdvancedBilling.Core.ErrorResponse`.

| Controller + signature | Request record / body (`Name (wire): type, required?`) | Response and fields read | Errors | Paging | Source |
| --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(Req.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ProductFamilyId: string` **required** (id, or handle prefixed `handle:`); `Page: int` = 1; `PerPage: int` = 20, max 200; `IncludeArchived: bool?` (leave unset) | `IReadOnlyList<M.ProductResponse>`; `.Product` (required `M.Product`): `Id int?`, `Handle string?`, `Name string?`, `Description string?`, `PriceInCents (price_in_cents) long?`, `Interval int?`, `IntervalUnit (interval_unit) M.Enums.IntervalUnit?`, `ArchivedAt (archived_at) DateTimeOffset?`, `RequireCreditCard (require_credit_card) bool?` | A: `ApiException<E.ListProductsForProductFamilyError>`; `TryGetString(out string?)` [404], `TryGetRawError(out RawError?)` | `page`/`per_page`, no SDK helper; loop until a page has fewer than `PerPage` items | map/operations/ProductFamilies.md; Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs; Models/Product.cs |
| `client.ProductFamilies.ListProductFamilies(Req.ProductFamilies.ListProductFamiliesRequest request, ...)` (fallback only) | no required members (date filters only) | `IReadOnlyList<M.ProductFamilyResponse>`; `.ProductFamily?` (`M.ProductFamily?`): `Id int?`, `Handle string?` | B: `ApiException<RawError>` | none | map/operations/ProductFamilies.md; Models/ProductFamilyResponse.cs |
| `client.Customers.ReadCustomerByReference(Req.Customers.ReadCustomerByReferenceRequest request, ...)` | `Reference: string` **required** | `M.CustomerResponse.Customer` (required `M.Customer`): `Id int?`, `Reference string?`, `Email string?` | B: `ApiException<RawError>`; `ex.Error.StatusCode` | none | map/operations/Customers.md; Models/Customer.cs |
| `client.Customers.CreateCustomer(Req.Customers.CreateCustomerOperationRequest request, ...)` | `Body: M.CreateCustomerRequest?` (set it). `M.CreateCustomerRequest`: `Customer (customer): M.CreateCustomer` **required**. `M.CreateCustomer`: `FirstName (first_name): string` **req**, `LastName (last_name): string` **req**, `Email (email): string` **req**, `Reference (reference): string?` (send it: unique per customer). All other fields left unset | `M.CustomerResponse.Customer.Id` | A: `ApiException<E.CreateCustomerError>`; `TryGetCustomerErrorResponseModel(out M.CustomerErrorResponseModel?)` [422] whose `Errors` is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` (`TryGetListOfString`, `TryGetCustomerError`, `TryGetUnknown`); `TryGetRawError` | none | map/operations/Customers.md; Models/CreateCustomer.cs; Errors/CreateCustomerError.cs |
| `client.Customers.ListCustomerSubscriptions(Req.Customers.ListCustomerSubscriptionsRequest request, ...)` | `CustomerId: int` **required** | `IReadOnlyList<M.SubscriptionResponse>`; fields as in the Subscription row below | B: `ApiException<RawError>` | none (no page members) | map/operations/Customers.md; Requests/Customers/ListCustomerSubscriptionsRequest.cs |
| `client.Subscriptions.CreateSubscription(Req.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `Body: M.CreateSubscriptionRequest?` (set it). `M.CreateSubscriptionRequest`: `Subscription (subscription): M.CreateSubscription` **required**. `M.CreateSubscription` (nothing marked required): `ProductHandle (product_handle): string?` (required unless `product_id`), `CustomerId (customer_id): int?` (required unless `customer_reference`/`customer_attributes`), `Reference (reference): string?` (our id for the subscription), `PaymentCollectionMethod (payment_collection_method): M.Enums.CollectionMethod?`. Left unset: price point, payment profile and card/bank attributes, components, coupons, billing dates, `CustomerReference`, `CustomerAttributes` | `M.SubscriptionResponse.Subscription` (**nullable** `M.Subscription?`) | A: `ApiException<E.CreateSubscriptionError>`; `TryGetErrorListResponseModel(out M.ErrorListResponseModel?)` [422], `Errors: IReadOnlyList<string>`; `TryGetRawError` | none | map/operations/Subscriptions.md; Models/CreateSubscription.cs; Errors/CreateSubscriptionError.cs |
| `client.Subscriptions.FindSubscription(Req.Subscriptions.FindSubscriptionRequest request, ...)` | `Reference: string?` (always set) | `M.SubscriptionResponse.Subscription?` | A: `ApiException<E.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404], `TryGetRawError` | none | map/operations/Subscriptions.md; Api/Subscriptions.cs |
| (shape) `M.Subscription` | n/a | `Id int?`; `State M.Enums.SubscriptionState?` (wire string: `.Value`); `Reference string?`; `ProductPriceInCents (product_price_in_cents) long?` (recurring price of the subscribed version); `NextAssessmentAt (next_assessment_at) DateTimeOffset?` (next charge attempt); `CurrentPeriodEndsAt (current_period_ends_at) DateTimeOffset?`; `CreatedAt DateTimeOffset?`; `Currency string?`; `Product M.Product?` (`Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`); `Customer M.Customer?` (`Id`) | n/a | n/a | Models/Subscription.cs |

Response mapping to the user (plan / price / state / next billing date): `Product.Name` + `Product.Handle` / `ProductPriceInCents ?? Product.PriceInCents` / `State.Value` / `NextAssessmentAt ?? CurrentPeriodEndsAt`. Every one is nullable: keep the DTO fields nullable, never default to 0 or now.

`UNVERIFIED` directives (only live traffic settles them):

| Fact | Defensive directive | Source |
| --- | --- | --- |
| The SDK URL-escapes the path parameter, so `handle:x` goes out as `handle%3Ax` | Verified live: Maxio accepts it (200). The numeric-id fallback stays in `MaxioBillingGateway.ListPlansAsync` | verified on the sandbox |
| Status of `ReadCustomerByReference` for an unknown reference | Treat `RawError.StatusCode == 404` as "no customer"; any other status is an error, never "no customer" | UNVERIFIED |
| Whether a signup with no payment method is accepted with the site's default collection method | `CollectionMethod.Remittance` is sent (`MaxioBillingGateway.CreateSubscriptionAsync`). Verified live: accepted, state `active` | verified on the sandbox |
| Whether subscription `reference` must be unique, and whether `FindSubscription` returns ended ones | A new reference `eshop-{guid}` per claim, stored on the claim (`SubscriptionService.SubscribeAsync`); a reusable one is never derived | UNVERIFIED |
| 404 body of the family list being a JSON string | A non-string 404 body surfaces as `ResponseDeserializationException`; catch it too | UNVERIFIED (Errors/ListProductsForProductFamilyError.cs) |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle in `POST /api/subscriptions` must be a non-archived product returned for `Maxio:ProductFamilyHandle` | `CreateSubscription` <- `ListProductsForProductFamily` | Subscribe service, via the same plan-catalog method the list endpoint uses, before any claim or write; unknown handle = 4xx, no Maxio write |
| `CustomerId` sent to create/list is the one Maxio returned for the token user's reference; no caller-supplied customer id, reference or subscription id is accepted | `CreateSubscription`, `ListCustomerSubscriptions` <- `ReadCustomerByReference` / `CreateCustomer` | Ensure-customer member, derived only from the authenticated user |

### Enum values needed (all `MaxioAdvancedBilling.Models.Enums`, open string enums, not C# enums)

| Enum | Static member = wire value | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`=pending, `FailedToCreate`=failed_to_create, `Trialing`=trialing, `Assessing`=assessing, `Active`=active, `SoftFailure`=soft_failure, `PastDue`=past_due, `Suspended`=suspended, `Canceled`=canceled, `Expired`=expired, `Paused`=paused, `Unpaid`=unpaid, `TrialEnded`=trial_ended, `OnHold`=on_hold, `AwaitingSignup`=awaiting_signup | Models/Enums/SubscriptionState.cs |
| `CollectionMethod` | `Automatic`=automatic, `Remittance`=remittance, `Prepaid`=prepaid, `Invoice`=invoice | Models/Enums/CollectionMethod.cs |
| `IntervalUnit` | `Day`=day, `Month`=month | Models/Enums/IntervalUnit.cs |

"Already subscribed" rule (as implemented in `MaxioBillingGateway.Map` / `SubscriptionService.SubscribeAsync`): an existing subscription for the same product handle blocks a new one unless its state is `Canceled`, `Expired`, `FailedToCreate` or `TrialEnded` (unknown or null state blocks). A different plan is not blocked.

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| DI | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>)`, namespace `MaxioAdvancedBilling`; returns `IHttpClientBuilder` (named client `ServiceCollectionExtensions.HttpClientName`); registers `MaxioAdvancedBillingClient` as singleton, options built once at first resolve; supplies the container's `ILoggerFactory`. The callback has no `IServiceProvider`: capture the settings from `IConfiguration` at registration, or register the singleton yourself | ServiceCollectionExtensions.cs |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | sdk-map.md Servers & auth |
| Environment | `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | Servers/ServerEnvironment.cs |
| Site | `options.Server.Production.Us.Site` (or `.Eu.Site`) = `Maxio:Subdomain`; SDK default is the literal `"subdomain"` | Servers/ProductionOptions.cs |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl` (or `.Eu.BaseUrl`) = that value, unmodified (SDK only substitutes `{site}` if present and trims a trailing `/`) | Servers/ProductionOptions.cs; Core/Models/UrlTemplate.cs |
| Server groups | All operations in scope are on `Production`; `Ebb` is untouched | map/operations pages |
| Retry/timeout | `options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = ... }` (default 3); `options.Timeout` (default 100 s) | sdk-map.md |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 2 | An unset site or base URL silently targets the SDK's placeholder host; the override lives on one environment node, so setting the wrong node is silently ignored | **MUST load maxio-advanced-billing:dotnet-client-initialization** |
| 2 | A blank key or blank subdomain does not fail at registration; also the SDK can fill a null credential from its own environment variables, which is not this app's `Maxio:` section | **MUST load maxio-advanced-billing:dotnet-authentication** |
| 4-6 | Request records and body models mark almost nothing required: a forgotten `Body` or field compiles | **MUST load maxio-advanced-billing:dotnet-calling-endpoints** |
| 4-7 | SDK names collide with likely app names (`CreateSubscriptionRequest`, `Subscription`, `Customer`, `Product`); state and interval are not C# enums (no `switch` on constants) and their JSON serialization into your DTOs is not what an enum's would be | **MUST load maxio-advanced-billing:dotnet-models** |
| 5-7 | Not every failure is an `ApiException<TError>`; the existing middleware would leak SDK exception text and turn provider refusals into 500s; a provider 401/403 must not reach the shopper as their own auth failure | **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 5 | A write can fail after Maxio acted (dropped connection, timeout, caller cancellation, unreadable 2xx); what each surfaces as, and what `Timeout`/`MaxRetries` cover, decides whether you duplicate or misreport | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 5 | A cancelled request token also cancels any settlement re-read that reuses it | **MUST load maxio-advanced-billing:dotnet-error-handling** |
| 2, 7 | What gets logged by the SDK and by the named `HttpClient` differs; the customer reference (an email) travels in a query string | **MUST load maxio-advanced-billing:dotnet-configuration-resilience** |
| 8 | Stubbing the client needs the right seam, and connection failures must be simulated at it | **MUST load maxio-advanced-billing:dotnet-testing** |
| 3, 5 | (EF, not SDK) After a rejected insert the `DbContext` still tracks the failed claim, and the next save in that scope replays it; the in-memory and SQL Server providers raise different exception types for a duplicate key (in-memory: expect `ArgumentException`; relational: `DbUpdateException`). Prove the refusal with a test | n/a (application) |

## 4. REQUIRED READING (load all before implementing)

| Skill | Step governed |
| --- | --- |
| maxio-advanced-billing:dotnet-client-initialization | 2 (client and DI) |
| maxio-advanced-billing:dotnet-authentication | 2 (credentials, fail-fast) |
| maxio-advanced-billing:dotnet-calling-endpoints | 4-6 (calls) |
| maxio-advanced-billing:dotnet-models | 4-7 (payloads, enum/DTO mapping) |
| maxio-advanced-billing:dotnet-error-handling | 5-7 (error boundary) |
| maxio-advanced-billing:dotnet-configuration-resilience | 2, 4, 5 (retries, timeouts, base URL, paging, logging) |
| maxio-advanced-billing:dotnet-testing | 8 (tests) |

Hazard row (always applies): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Options class bound from `Maxio`, `ValidateOnStart`: `ApiKey` and `ProductFamilyHandle` non-blank; `Subdomain` non-blank unless `BaseUrl` is set; `BaseUrl`, if set, an absolute http(s) URI. Host refuses to start otherwise, naming the key, never the value. `Password` is the constant `"x"`. Test host gets placeholders in `tests/PublicApiIntegrationTests/appsettings.test.json`. |
| 2 | Secret sourcing & rotation | `IConfiguration` only: user-secrets in Development (loaded only when `ASPNETCORE_ENVIRONMENT=Development`), env vars `Maxio__*` or a vault elsewhere. No values in the repo. Options are built once; rotation requires a restart (accepted). |
| 3 | Total timeout budget | 30 s per inbound request for all Maxio work (`SubscriptionService.WithinBudgetAsync`; numbers in `SubscriptionTimings`); per attempt `options.Timeout` = 10 s; settlement re-reads get their own 10 s token; a claimed write gets its own 30 s token and is not cancelled by the caller. |
| 4 | Retries | Reads: `MaxRetries = 2`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call. |
| 5 | Idempotency & ambiguous writes | Neither write's request record has a key member. `CreateCustomer`: keyed by `reference` (Maxio allows one customer per reference); reconcile with `ReadCustomerByReference`. `CreateSubscription`: own generated `reference` stored in the claim before the call; reconcile with `FindSubscription`. The injected `Idempotency-Key` header is not relied on. |
| 6 | Observability | Info: subscribe outcome with app `CorrelationId()`, Maxio customer id, subscription id, plan handle, state. Warning: Maxio 4xx (operation, status, 422 message list), stale/unknown claims. Error: auth failures, unknown outcomes. The declared error models carry no correlation id; log our own, plus a request-id response header from `ApiException.Headers` if one is present (UNVERIFIED). |
| 7 | Sensitive data | Name and email are PII; no payment data. `LogRequestBody` stays off; `LoggerFactory` comes from DI. Raise the log level filter for `System.Net.Http.HttpClient.MaxioAdvancedBillingClient` to Warning so the .NET client logger does not print `reference=<email>` URLs. Never log the key, bodies or email; return sanitized error messages (no SDK exception text). |
| 8 | Environment selection | Scope uses `Production` group only. Optional extra key `Maxio:Environment` (`EU` selects `Eu`, `US`/blank selects `Us`, anything else stops the host): `MaxioOptions`, `SubscriptionBillingServiceCollectionExtensions.Configure`. Sandbox isolation is by site: `Maxio:Subdomain` (or `BaseUrl`) points at the sandbox site; the SDK declares no sandbox environment. |
| 9 | Duplicate prevention | DUPLICATE CLAIMS below, plus a `ListCustomerSubscriptions` check before create (covers claims lost on restart and subscriptions made elsewhere). |
| 10 | Partial results | Plan paging capped at 10 pages of 200; `truncated: bool` on the plans response. |
| 11 | Unknown outcomes | UNKNOWN OUTCOMES below; unsettled writes are kept as `Unknown` claims that the next subscribe request settles first; the caller gets a "pending, not confirmed" error (503/504), never "failed". |
| 12 | Missing local records | No read depends on a local record. My-subscriptions: `ReadCustomerByReference` (404 = empty list, 200; no customer is created by a read), then `ListCustomerSubscriptions`. Subscribe with no claim: the provider check in row 9. A claim naming a subscription Maxio no longer has is released and retried once. |

### DUPLICATE CLAIMS

Claim entity: string primary key `Key`, `State` (Pending / Completed / Unknown), `ProviderReference`, `ProviderId int?`, `CreatedAt`, and a version column configured as a concurrency token (so a stale release cannot delete another caller's fresh claim). `{ref}` = the stored `UserName`, lower-cased (`Shopper.CustomerReference`). `{n}` = count of this customer's **ended** subscriptions for the plan per `ListCustomerSubscriptions` (0 when no customer), so a resubscribe after cancellation gets a new key while concurrent double-clicks compute the same one.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext`, key `customer:{ref}` | Primary-key violation on insert | `SubscriptionClaimStore.TryAddAsync` `catch (DbUpdateException or ArgumentException)`; `SubscriptionService.ExecuteOnceAsync` then waits up to 10 s for the holder (409 after that), or settles an Unknown/stale claim | `SubscriptionClaimStore.TryAddAsync` (claim), then `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | `CatalogContext`, key `subscription:{ref}:{planHandle}:{n}` | Primary-key violation on insert | Same `catch` and loop; a Completed claim returns that subscription (200, `alreadySubscribed`) | `SubscriptionClaimStore.TryAddAsync` (claim), then `MaxioBillingGateway.CreateSubscriptionAsync` |

Order for each: claim, SDK call, record result. Release the claim when Maxio refuses (422 and other definite 4xx). Keep it as `Unknown` on any ambiguous failure.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 10 pages x `PerPage` 200 | `truncated` on the `GET /api/subscription-plans` response | `MaxioBillingGateway.ReadPlansAsync` sets `PlanCatalog.Truncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it |

### UNKNOWN OUTCOMES

Ambiguous = connection failure, SDK timeout, cancellation after send, 5xx, `ResponseDeserializationException` on a 2xx, or a 2xx with a null `Subscription`/`Id`.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` (also on 422: if found, another caller created it) | customer `reference` = `{ref}` | `SubscriptionService.CreateUnderClaimAsync` `catch` for `OutcomeUnknown` / `Rejected` | `ADroppedConnectionAfterMaxioActedIsSettledByReReading`, `AnUnconfirmedCustomerIsNotSentAgainWhileItIsRecent` |
| `CreateSubscription` | `FindSubscription`; if 404, `ListCustomerSubscriptions` matching `Reference` or a non-ended `Product.Handle`; still absent = leave `Unknown` | generated subscription reference stored in the claim | `SubscriptionService.CreateUnderClaimAsync` `catch` for `OutcomeUnknown`, using `FindSubscriptionAsync` | `ADroppedConnectionAfterMaxioActedIsSettledByReReading`, `AnUnconfirmedSubscriptionIsNotSentAgainWhileItIsRecent` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. Hero flow only. The metered component `api-call`, usage reporting, plan change, cancellation, webhooks and any Web/Blazor UI are out of scope.
2. `POST /api/subscriptions` takes a required `planHandle` in the body; no default is hard-coded or configured (`CreateSubscriptionRequest.PlanHandle`, `CreateSubscriptionEndpoint`).
3. eShopOnWeb users have no first/last name: `Email` = user's email (else username), `FirstName` = the part before `@`, `LastName` = "Shopper" (`SubscriptionService.NewCustomerFor`). Customer reference = stored `UserName` lower-cased (`Shopper.CustomerReference`); all environments sharing one Maxio site share customers.
4. `MAXIO_ENVIRONMENT` has no key among the four mandated ones; its value was not inspected. The optional `Maxio:Environment` (readiness row 8) is an addition, not a replacement.
5. Claims live in the app's database. On this machine that is the in-memory provider, so they do not survive a restart; the pre-create provider check covers that case. With SQL Server they persist (migration needed).
6. No payment method is captured; plans that set `require_credit_card` cannot be subscribed through this API and surface Maxio's 422.
7. The SDK is a `ProjectReference` into the plugin directory: the solution (including its Docker build and CI) builds only where the plugin is installed at that path. Tell the user at hand-over.
8. SDK placement: `PublicApi/Billing` (not `Infrastructure`), so only `PublicApi` depends on the plugin path; the claim store stays in `Infrastructure` (`SubscriptionClaimStore`). `Web` builds.
