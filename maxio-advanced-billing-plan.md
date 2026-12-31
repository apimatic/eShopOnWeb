# Maxio Advanced Billing — integration plan (eShopOnWeb PublicApi)

SDK root (plugin-relative): `sdk/dotnet/` of the `maxio-advanced-billing` plugin. All `source` cells are relative to it.

## 1. Scope & sequence

Three JWT-authenticated endpoints on `src/PublicApi`: `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`. Additive; basket/order flow untouched.

| # | Step | Operations | Where / exemplar |
| --- | --- | --- | --- |
| 0 | `global.json` `rollForward: latestMajor` (run with `DOTNET_ROLL_FORWARD=Major`). Add a `ProjectReference` from **`src/PublicApi` only** to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. Restore. Load `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle` into user-secrets from the environment variables | none | `src/PublicApi/PublicApi.csproj` (already has a `UserSecretsId`) |
| 1 | Options class bound to `Maxio:` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), startup validation, SDK client registration | none | `src/PublicApi/Program.cs` |
| 2 | Claim entity + store interface (ApplicationCore), EF configuration, `DbSet`, store implementation (Infrastructure, on `CatalogContext`), SQL Server migration | none | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Data/Config/OrderConfiguration.cs` |
| 3 | Billing service in PublicApi (the one class that calls the SDK; owns the time budget and failure translation). Plan list | `ListProductsForProductFamily` | new folder `src/PublicApi/Subscriptions/` (suggested) |
| 4 | Subscribe flow (algorithm below) | `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` | same service |
| 5 | My subscriptions (read only; never creates a customer) | `ReadCustomerByReference`, `ListCustomerSubscriptions` | same service |
| 6 | Map the billing exception to a status and safe message | none | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| 7 | Endpoints, DTOs, Swagger tags | none | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (authorize attribute, DI through lambda parameters) |
| 8 | Tests with a stubbed SDK transport; placeholder `Maxio:` values for the test hosts | none | `tests/PublicApiIntegrationTests/`, `tests/FunctionalTests/PublicApi/ApiTestFixture.cs` |
| 9 | Build, test, live sandbox run of all three endpoints (including a double POST), stop processes, write the verification guide | all | ports from `launchSettings.json` |

**Subscribe algorithm** (`POST /api/subscriptions`, body `{ "productHandle": "..." }`):

1. Resolve the user: JWT name, then `UserManager.FindByNameAsync`; missing user gives 401. `userRef` = stored `user.UserName`, lower-cased.
2. Reject `productHandle` unless it is in the plan list (step 3 read).
3. Acquire the claim for `userRef` (see DUPLICATE CLAIMS). If the previous claim is `Unknown`, settle it first: `FindSubscription` with its stored reference.
4. `ReadCustomerByReference(userRef)`; on a miss, `CreateCustomer`.
5. `ListCustomerSubscriptions(customerId)`. A live subscription on the same product handle means: settle the claim, return it with 200 and `alreadySubscribed: true`.
6. Build subscription reference `{userRef}:{productHandle}:{count of this customer's earlier subscriptions to that product}`, save it on the claim, then `CreateSubscription`.
7. Record the Maxio customer and subscription ids on the claim, mark it `Settled`, return 201.

"Live" = any state except `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` (an unrecognised state counts as live).

**Response fields** (subscribe and my-subscriptions): `subscriptionId`, `productHandle`, `planName`, `priceInCents`, `currency`, `interval`, `intervalUnit`, `state`, `nextBillingAt`. Plans: `productHandle`, `name`, `description`, `priceInCents`, `interval`, `intervalUnit`, plus `isTruncated` on the list.

**Codebase facts that bite** (read from the repo):

- `IdentityTokenClaimService.GetTokenAsync` puts the user name **as typed at login** into the only identity claim (`ClaimTypes.Name`). There is no user-id claim. In-memory Identity regenerates user ids on every restart, so the id is not a usable provider reference.
- `ExceptionMiddleware` writes `exception.Message` into 500 responses; SDK messages carry the call URL. It already turns `DuplicateException` into 409.
- App DTO names such as `CreateSubscriptionRequest` collide with `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`; `CreateCustomerRequest` likewise.
- `ApplicationCore` pins `System.Text.Json` 8.0.3 centrally while the SDK needs 10.x packages (`System.Text.Json`, `Microsoft.Extensions.Http`, `Microsoft.Extensions.Logging.Abstractions`). Restore may raise NU1605; if so, raise the pins in the repo's `Directory.Packages.props` (`UNVERIFIED`, not run).
- `EfRepository<T>` saves on every add. A refused insert stays tracked in that `DbContext`; the claim store needs its own scope or must detach.
- `FunctionalTests` boots PublicApi in environment `Testing` (user-secrets not loaded), and `PublicApiIntegrationTests` reads `appsettings.test.json`, added after user-secrets. Both need placeholder `Maxio:` values or startup validation fails them.
- `src/PublicApi/Program.cs` calls `AddEnvironmentVariables()` late in the file; validate after `builder.Build()`.

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

All operations also take `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default`, and use server group `Production` with `BasicAuth`. A short type name repeated below means the fully-qualified one first given for it: responses and body models are in `MaxioAdvancedBilling.Models`, `RawError` in `MaxioAdvancedBilling.Core.ErrorResponse`, `ApiException<T>` in `MaxioAdvancedBilling.Core.Exceptions`.

| Controller · signature | Request record (members) | Body model (fields) | Response and fields read | Error case · accessors | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(request)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (id, or `handle:` + handle); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`; `.Product` (`product`, required) of `MaxioAdvancedBilling.Models.Product`: `Handle` (`handle`) `string?`, `Name` (`name`) `string?`, `Description` (`description`) `string?`, `PriceInCents` (`price_in_cents`) `long?`, `Interval` (`interval`) `int?`, `IntervalUnit` (`interval_unit`) `MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt` (`archived_at`) `DateTimeOffset?` | A: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>` · `TryGetString(out string?)` [404] · `TryGetRawError` | page/per_page, no SDK pager | `map/operations/ProductFamilies.md`; request record; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(request)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `MaxioAdvancedBilling.Models.CustomerResponse`; `.Customer` (`customer`, required) `MaxioAdvancedBilling.Models.Customer`: `Id` (`id`) `int?`, `Reference` (`reference`) `string?` | B: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; miss = `StatusCode` 404 (`UNVERIFIED`: treat only 404 as a miss; any other status is a failure) | none | `map/operations/Customers.md`; `Models/Customer.cs` |
| `client.Customers.CreateCustomer(request)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (set it) | `CreateCustomerRequest.Customer` (`customer`, required): `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName` (`first_name`) required, `LastName` (`last_name`) required, `Email` (`email`) required, `Reference` (`reference`) `string?` (set; unique per site). Other optional fields not sent | `CustomerResponse` as above | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>` · `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422] · `TryGetRawError`. `.Errors` (`errors`) is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` (`TryGetListOfString`, `TryGetCustomerError`, `TryGetUnknown`) | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Api/Customers.cs` remarks |
| `client.Customers.ListCustomerSubscriptions(request)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; `.Subscription` (`subscription`) **nullable** `MaxioAdvancedBilling.Models.Subscription` (fields below) | B: `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none declared | `map/operations/Customers.md`; `Models/Subscription.cs` |
| `client.Subscriptions.CreateSubscription(request)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (set it) | `CreateSubscriptionRequest.Subscription` (`subscription`, required): `MaxioAdvancedBilling.Models.CreateSubscription`: nothing marked required. Send `ProductHandle` (`product_handle`) `string?`, `CustomerId` (`customer_id`) `int?`, `Reference` (`reference`) `string?`, `PaymentCollectionMethod` (`payment_collection_method`) `MaxioAdvancedBilling.Models.Enums.CollectionMethod?` = `Remittance` (no payment profile is captured; `UNVERIFIED` on this site: confirm with one live call, and if a 422 rejects the value, omit the field). Not sent: `product_id`, price point fields, `customer_reference`, `customer_attributes`, payment profile and card fields, `next_billing_at`, coupons, components | `SubscriptionResponse`; `.Subscription` nullable (null on success = unknown outcome) | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>` · `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422], `.Errors` (`errors`) `IReadOnlyList<string>` required · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Api/Subscriptions.cs` remarks |
| `client.Subscriptions.FindSubscription(request)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set) | none | `SubscriptionResponse` as above | A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>` · `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Errors/FindSubscriptionError.cs` |

`MaxioAdvancedBilling.Models.Subscription` fields read: `Id` (`id`) `int?` · `State` (`state`) `MaxioAdvancedBilling.Models.Enums.SubscriptionState?` · `ProductPriceInCents` (`product_price_in_cents`) `long?` (fall back to `Product.PriceInCents`) · `NextAssessmentAt` (`next_assessment_at`) `DateTimeOffset?` (next billing date; fall back to `CurrentPeriodEndsAt`, `current_period_ends_at`) · `Currency` (`currency`) `string?` · `Reference` (`reference`) `string?` · `Product` (`product`) `MaxioAdvancedBilling.Models.Product?` (`Handle`, `Name`, `Interval`, `IntervalUnit`) · `CreatedAt` (`created_at`). Every one is optional: null-check before use. Whether list responses embed `Product` is `UNVERIFIED`; map a missing product to null fields.

`ListProductsForProductFamily` handle form: the SDK URL-escapes the path value, so whether the live API accepts the escaped `handle:` form is `UNVERIFIED`. If it 404s for a family that exists, resolve the id via `client.ProductFamilies.ListProductFamilies(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest())` (returns `IReadOnlyList<MaxioAdvancedBilling.Models.ProductFamilyResponse>`; match `.ProductFamily?.Handle`, use `.ProductFamily?.Id`; Case B). Source: `map/operations/ProductFamilies.md`, `Models/ProductFamily.cs`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `productHandle` a caller sends must be a non-archived product that the configured product family's list returned; send the handle as listed | `CreateSubscription` ← `ListProductsForProductFamily` | billing service subscribe method, before the claim and before `CreateSubscription` (unknown handle: 404; unknown handle on a truncated list: 502) |

No customer or subscription id is ever accepted from the caller: `CustomerId` comes only from `ReadCustomerByReference` / `CreateCustomer` for the token's user.

### Enum values needed

Open string enums: compare with the static members; the wire string is `.Value`. Namespace `MaxioAdvancedBilling.Models.Enums`.

| Type | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` pending, `FailedToCreate` failed_to_create, `Trialing`, `Assessing`, `Active` active, `SoftFailure` soft_failure, `PastDue` past_due, `Suspended`, `Canceled` canceled, `Expired` expired, `Paused`, `Unpaid`, `TrialEnded` trial_ended, `OnHold` on_hold, `AwaitingSignup` awaiting_signup | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` (wire = lower-case name) | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` day, `Month` month | `Models/Enums/IntervalUnit.cs` |

### Client, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>)` (namespace `MaxioAdvancedBilling`); returns `IHttpClientBuilder`; registers `MaxioAdvancedBilling.MaxioAdvancedBillingClient` as singleton; callback runs on first resolve; named client = `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default; values `Us`, `Eu`) | `sdk-map.md` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (template `https://{site}.chargify.com`) | `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <value>`. The SDK trims a trailing slash and substitutes `{site}` only if present | `ProductionOptions.cs`, `Core/Models/UrlTemplate.cs` |
| Retry / timeout | `options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 }`; `options.Timeout` (per attempt); per call `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }` | `sdk-map.md`, `Core/RequestOptions.cs` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `SdkException`, `ApiException`, `ApiException<TError>`, `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException`, `AuthSchemeException`; `RawError` in `MaxioAdvancedBilling.Core.ErrorResponse` | `src/MaxioAdvancedBilling/Core/Exceptions/` |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 1 | Who owns the `HttpClient`, how long the registered client lives, and what that does to DNS and to a rotated key | **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 1 | A missing or blank credential part surfaces late and as a different exception than API errors | **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 1, 3 | What `Timeout` actually bounds, and what bounds a whole call | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 1 | Setting server values on the wrong environment node, or after construction, can be silently ignored | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3 | Paged list: stopping rule, a bound that does not rely on the provider, and what a cut-off result must tell the caller | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3-5 | Request-record versus body-model nesting; argument order of options and token; response envelopes | **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 3-5 | Open enums are not C# enums; optional members and nested nulls on a successful reply; union error bodies | **MUST load `maxio-advanced-billing:dotnet-models`** |
| 4 | A write can be resent by the SDK on some statuses regardless of verb; the injected `Idempotency-Key` header is not protection | **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | A write whose connection fails, or whose own cancellation token fires, may have landed; what reaches the `catch` differs between those two | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 3-6 | A body that does not match its declared type (drifted or malformed **2xx** response, such as a missing `required` member, or a **non-2xx** body that does not match the operation's generated `{Operation}Error` shape) surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`) | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4, 6 | Case A and Case B errors are read differently; naming the wrong error type compiles and never matches | **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 8 | Which seam to stub, how retries affect call counts, and how to simulate a dropped connection | **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementing)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | 1 |
| `maxio-advanced-billing:dotnet-authentication` | 1 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 1, 3, 4 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 3-5 |
| `maxio-advanced-billing:dotnet-models` | 3-5 |
| `maxio-advanced-billing:dotnet-error-handling` | 3-6 |
| `maxio-advanced-billing:dotnet-testing` | 8 |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `IConfiguration` section `Maxio`. After `builder.Build()` the host throws (naming the key, never the value) if `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, if both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank, or if a non-blank `BaseUrl` is not an absolute http(s) URI. Password is the constant `x` the SDK map prescribes |
| 2 | Secret sourcing & rotation | .NET user-secrets (Development) or `Maxio__*` environment variables elsewhere; nothing in the repo. Options are built once at first resolve and held by the singleton; rotation takes effect on restart. No live rotation required |
| 3 | Total timeout budget | `options.Timeout` = 10 s per attempt; a linked `CancellationTokenSource` of 30 s per endpoint request inside the billing service covers all SDK calls of that request. Reads are linked to the request-aborted token; writes use only the budget token. Post-failure reconciliation gets its own fresh 10 s token. Worst case about 40 s |
| 4 | Retry decision | Reads: `MaxRetries = 2` (client level). `CreateCustomer` and `CreateSubscription`: `RequestOptions { MaxRetries = 0 }` on the call |
| 5 | Idempotency & ambiguous writes | Neither request record has an idempotency key. `CreateCustomer`: `Reference = userRef`, unique per the endpoint's remarks; reconcile with `ReadCustomerByReference`; a 422 also re-reads by reference before failing. `CreateSubscription`: has a `reference` field whose uniqueness the SDK does not state; guarded by the app claim plus the list check; reconcile with `FindSubscription` |
| 6 | Observability | Information: subscribe outcome with Maxio customer id, subscription id, product handle, app correlation id. Warning: provider refusals with operation, status, `errors` list. Error: unknown outcomes and 401/403. The typed error bodies carry no correlation id field; log the app's `CorrelationId()`. No email or user name in app logs |
| 7 | Sensitive data | Customer e-mail and name go in the `CreateCustomer` body; no card or bank data. `LogRequestBody` stays `false`; register with `AddMaxioAdvancedBillingClient`, which supplies the container's `LoggerFactory` (so the SDK log environment variable is not read). No form bodies, so no deny-list additions |
| 8 | Environment selection | Server group `Production` only (`Ebb` untouched). `ServerEnvironment.Us` plus site from `Maxio:Subdomain`, or `Maxio:BaseUrl` verbatim. The SDK declares no sandbox environment: test traffic is kept off live data by the sandbox site's subdomain and key; automated tests stub the transport and use placeholder settings |
| 9 | Duplicate prevention under concurrency | Per-user claim in `CatalogContext` (rows below). Survives the process on SQL Server; under `UseOnlyInMemoryDatabase` it lasts one run, and after a restart the provider reads (reference lookup, subscription list) still stop a duplicate |
| 10 | Partial results | Plan list capped at 5 pages of 200; `isTruncated` on the plan list response |
| 11 | Unknown outcomes | Unknown = `SdkConnectionException` (timeout included), the budget token's `OperationCanceledException`, an unreadable 2xx, a null `Subscription` on success, or a status 408 / 5xx. Re-read in that `catch`; if found, continue as success; otherwise mark the claim `Unknown` and return 503 "outcome not confirmed". The next `POST` settles it by re-reading before any new create, and waits 60 s from the failed attempt before creating again |
| 12 | Missing local records | No read starts from a stored record: both reads derive `userRef` from the token and look it up at Maxio. A missing claim row is normal; a customer miss (404) on `my-subscriptions` returns an empty list |

**Caller-facing error mapping** (billing exception handled in `ExceptionMiddleware`; safe messages only): provider 422 → 422 with its `errors`; unknown product handle → 404; claim held → 409 (`DuplicateException`); provider 401/403, `AuthSchemeException`, other unmapped provider status → 502; 429 → 503; connection/timeout on reads and unknown write outcomes → 503.

**Claim row**: primary key `userRef` (string); `Status` (`InProgress`, `Unknown`, `Settled`); `Version` (Guid, concurrency token); `UpdatedAt`; `ProductHandle`; `SubscriptionReference`; `MaxioCustomerId`; `MaxioSubscriptionId`. Acquire = insert; if the row exists and is `Settled`, `Unknown`, or `InProgress` older than 2 minutes, compare-and-swap on `Version`; an expired `InProgress` row with a stored reference is treated as `Unknown`. A definite provider refusal sets `Settled` (released).

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` claim table, key `userRef` | primary key on first insert; `Version` concurrency token on re-acquire | `SubscriptionClaimStore.TryAcquireAsync`: `DbUpdateException` / `DbUpdateConcurrencyException`, and `ArgumentException` from the in-memory provider, turned into "not acquired"; the service waits up to 10 s, then `DuplicateException` (409) | `SubscriptionClaimStore.TryAcquireAsync` (claim write), then `MaxioGateway.CreateCustomerAsync` via `SubscriptionBillingService.CreateCustomerAsync` |
| `CreateSubscription` | same claim row (held across the whole subscribe flow) | same | same | `SubscriptionBillingService.AcquireClaimAsync` and `SubscriptionClaim.BeginSubscriptionCreate` + `SaveAsync` (claim writes), then `MaxioGateway.CreateSubscriptionAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`; stop on a page shorter than that) | 5 pages | `isTruncated = true` on the plan list result and response | `MaxioGateway.ListProductsAsync`, carried by `SubscriptionPlanList.IsTruncated` to `ListSubscriptionPlansResponse.IsTruncated` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer `Reference` = `userRef` | `catch` in `SubscriptionBillingService.CreateCustomerAsync` (`ReconcileAsync`) | `SubscriptionEndpointsTest.RecoversACustomerCreateWhoseAnswerWasLost` |
| `CreateSubscription` | `FindSubscription` | subscription `Reference` saved on the claim before the call | `catch` in `SubscriptionBillingService.SubscribeUnderClaimAsync`, else `SettlePendingCreateAsync` on the next attempt | `SubscriptionEndpointsTest.RecoversASubscriptionCreateWhoseAnswerWasLost`, `DoesNotSendASecondCreateWhileTheFirstIsUnconfirmed` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions** (nobody can answer questions; decided as below):

1. The Maxio customer reference is the lower-cased stored user name (stable across restarts, unlike in-memory user ids). Done in `ShopperResolver.ResolveAsync`.
2. eShop users have no first/last name: `FirstName` = the part of the e-mail before `@`, `LastName` = `eShopOnWeb`, `Email` = the user's e-mail (else user name). Done in `ShopperResolver.ResolveAsync`.
3. `productHandle` is required in the `POST` body. No default plan is hard-coded, and no extra config key is invented; `eshop-pro` is used in the verification guide. Done in `CreateSubscriptionEndpoint.HandleAsync` (400 when missing).
4. One live subscription per user **per plan**; subscribing to a second plan is allowed; plan change and cancel are out of scope. A repeat returns the existing subscription (200). A concurrent repeat waits up to 10 s for the first and then returns the same subscription (200); 409 only if the first is still running. Done in `SubscriptionBillingService.SubscribeUnderClaimAsync` and `AcquireClaimAsync`.
5. All three endpoints require a JWT, including the plan list ("a logged-in shopper"). Done in the `[Authorize]` attribute of each endpoint in `SubscriptionEndpoints/`.
6. `MAXIO_ENVIRONMENT` (currently US) is not among the required `Maxio:` keys, so it is not bound; `ServerEnvironment.Us` is used and another host is reached through `Maxio:BaseUrl`. Done in `SubscriptionBillingRegistration.Configure`.
7. `my-subscriptions` returns all of the user's Maxio subscriptions in any state (`nextBillingAt` is null for ended ones). Done in `SubscriptionBillingService.ListSubscriptionsAsync`.
8. Subscriptions are created with `Remittance` collection because no payment method is captured. Confirmed by a live sandbox create.
9. The SDK `ProjectReference` points into the plugin directory on this machine: the build (including the existing Dockerfile and any CI) only works where the plugin is installed at that path. Say so at hand-over.
10. A new user-facing 409/503 contract and a new table (with SQL Server migration) are acceptable additions.
11. Confirmed live: the `handle:` family path is accepted, a missing customer reads as 404, and list responses embed `product`. Restore raised no NU1605, so no package pins changed.
