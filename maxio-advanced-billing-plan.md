# Maxio Advanced Billing: integration plan and contract sheet (eShopOnWeb, PublicApi)

SDK: `sdk/dotnet/` inside the maxio-advanced-billing plugin (`<plugin-root>`). Root namespace `MaxioAdvancedBilling`. All paths in "source" cells are relative to that SDK root.

## 1. Scope & sequence

| # | Step | Operations | Notes |
| --- | --- | --- | --- |
| 1 | Build prerequisites | none | `global.json` `rollForward: latestMajor`; `DOTNET_ROLL_FORWARD=Major`. Add `<ProjectReference>` to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from `src/PublicApi` only (so `Web` builds without the plugin); the path is overridable with the `MaxioSdkProject` property. The build raised no NuGet conflict and `global.json` needed no change. The app is net8.0, so the `netstandard2.0` asset is used; it requires `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8, while `Directory.Packages.props` pins `System.Text.Json` 8.0.3. Restore and build right after adding the reference; if NU1605/NU1109 appears, raise the central versions. |
| 2 | Configuration and client registration | none | `MaxioOptions` bound from section `Maxio` (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), `ValidateOnStart`; `AddMaxioAdvancedBillingClient`. Call it from `src/PublicApi/Program.cs` AFTER the existing `builder.Configuration.AddEnvironmentVariables()` line. Load secrets with `dotnet user-secrets` into `src/PublicApi` (UserSecretsId already present) with output redirected to `/dev/null`, because `user-secrets set` echoes the value. |
| 3 | Billing abstraction | none | Interface and app DTOs in `ApplicationCore` (no SDK types); SDK implementation in `PublicApi/Billing`; claim store in `Infrastructure/Billing`. All SDK calls go through one class that owns the time budget and the exception ladder. |
| 4 | Claim store | none | Entity `BillingClaim` (string primary key `Key`; `State` Pending/Unknown/Completed; `Reference`; `ProviderId` int?; `UpdatedAt`), `DbSet` on `CatalogContext`, config under `Infrastructure/Data/Config` (imitate `BasketConfiguration.cs`), plus an EF migration for SQL Server (in-memory ignores it). |
| 5 | `GET /api/subscription-plans` | `ListProductsForProductFamily` | Paged, capped; archived plans excluded. |
| 6 | `POST /api/subscriptions` body `{ "planHandle": "..." }` | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` | Flow: validate plan, then claim customer and ensure it, then claim subscription, check provider for a live one on that plan, create, record. |
| 7 | `GET /api/my-subscriptions` | `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription` (settles Unknown claims of this user) | No customer at provider returns an empty list; reads never create a customer. |
| 8 | Endpoint and error wiring | none | Exemplars: `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (POST, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, `BaseRequest`/`BaseResponse`), `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs` (GET). Add a billing-exception branch in `src/PublicApi/Middleware/ExceptionMiddleware.cs`: today it writes `exception.Message` on 500. The scheme must be named explicitly, since `AddIdentity` makes cookies the default challenge. |
| 9 | Tests and verification | none | `tests/FunctionalTests` runs in environment `Testing` (no user secrets) and `tests/PublicApiIntegrationTests` boots the real `Program`; both need placeholder (non-secret) `Maxio:` values or fail-fast breaks them. Add stubbed-HTTP tests for duplicate claim and unknown outcome, then verify live. |

Identity (app fact): the JWT carries only `ClaimTypes.Name` = the username exactly as typed at login (`IdentityTokenClaimService.GetTokenAsync`) plus roles. In-memory Identity user ids change every restart. Customer `reference` = username trimmed and lower-cased (invariant culture).

## 2. CONTRACT SHEET

**WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**

**WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every signature below ends `(request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`.

| Controller · method · returns | Request record and members | Body model and fields | Response: envelope and fields read | Error case | Pagination | source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(...)` returns `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (id, or handle prefixed `handle:`; pass `"handle:" + Maxio:ProductFamilyHandle`); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` (leave unset) | none | `ProductResponse.Product` (required) of `Models.Product`: `Handle string?` (`handle`), `Name string?`, `Description string?`, `PriceInCents long?` (`price_in_cents`), `Interval int?`, `IntervalUnit Models.Enums.IntervalUnit?` (`interval_unit`), `ArchivedAt DateTimeOffset?` (`archived_at`), `RequireCreditCard bool?` (`require_credit_card`) | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404], `TryGetRawError` | `Page`/`PerPage` on the request; no SDK pager | `map/operations/ProductFamilies.md`, `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`, `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(...)` returns `Models.CustomerResponse` | `Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `CustomerResponse.Customer` (required) of `Models.Customer`: `Id int?` (`id`), `Reference string?` | **B** `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` | none | `map/operations/Customers.md`, `Models/Customer.cs` |
| `client.Customers.CreateCustomer(...)` returns `Models.CustomerResponse` | `Requests.Customers.CreateCustomerOperationRequest`: `Body: Models.CreateCustomerRequest?` (always set) | `CreateCustomerRequest.Customer (customer): Models.CreateCustomer, required`, with `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; `Reference (reference): string?` (always set). Nothing else sent. | same as above | **A** `ApiException<Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out Models.CustomerErrorResponseModel?)` [422], `TryGetRawError`. `.Errors` is a union `Models.AnyOf.ErrorsCustomerErrorResponse?`; do not depend on its content. | none | `map/operations/Customers.md`, `Models/CreateCustomer.cs` |
| `client.Customers.ListCustomerSubscriptions(...)` returns `IReadOnlyList<Models.SubscriptionResponse>` | `Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | `SubscriptionResponse.Subscription` (**optional**, null-check) of `Models.Subscription` (fields below) | **B** `ApiException<RawError>` | none: the record has no page members. Completeness of the list is `UNVERIFIED` (treat it as the whole set) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(...)` returns `Models.SubscriptionResponse` | `Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: Models.CreateSubscriptionRequest?` (always set) | `CreateSubscriptionRequest.Subscription (subscription): Models.CreateSubscription, required`. Send `ProductHandle (product_handle): string?`; `CustomerId (customer_id): int?`; `Reference (reference): string?`. **Left out** (doc-named, not needed): `product_id`, price point fields, `customer_reference`, `customer_attributes`, `payment_profile_id`, `payment_profile_attributes`/`credit_card_attributes`/`bank_account_attributes`, `coupon_codes`, `components`, `next_billing_at`. **Also sent:** `PaymentCollectionMethod (payment_collection_method)` = `Models.Enums.CollectionMethod.Remittance`. `DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and are sent as such. | `SubscriptionResponse.Subscription` (optional) | **A** `ApiException<Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out Models.ErrorListResponseModel?)` [422] (`Errors (errors): IReadOnlyList<string>, required`), `TryGetRawError` | none | `map/operations/Subscriptions.md`, `Models/CreateSubscription.cs`, `Api/Subscriptions.cs` |
| `client.Subscriptions.FindSubscription(...)` returns `Models.SubscriptionResponse` | `Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set) | none | `SubscriptionResponse.Subscription` (optional) | **A** `ApiException<Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404], `TryGetRawError` | none | `map/operations/Subscriptions.md` |

`Models.Subscription` fields read (all nullable): `Id int?` (`id`); `State Models.Enums.SubscriptionState?` (`state`); `ProductPriceInCents long?` (`product_price_in_cents`, the recurring amount actually subscribed, preferred over `Product.PriceInCents`); `Currency string?`; `NextAssessmentAt DateTimeOffset?` (`next_assessment_at`, report as next billing date, falling back to `CurrentPeriodEndsAt` `current_period_ends_at`); `ActivatedAt`, `CreatedAt DateTimeOffset?`; `Reference string?`; `Product Models.Product?` (`Handle`, `Name`, `Interval`, `IntervalUnit`). Source: `Models/Subscription.cs`.

`Subscriptions.CreateSubscription` remarks: payment information "may be required ... depending on the options for the Product". VERIFIED live: a card-less paid signup under the default (automatic) collection is refused with 422 "No payment method was on file for the $29.00 balance"; with `PaymentCollectionMethod = Models.Enums.CollectionMethod.Remittance` it is accepted (201, `active`). The gateway always sends `remittance`. A site on the legacy Statements architecture names this `invoice` instead (`Models/Enums/CollectionMethod.cs` doc); not handled.

`ReadCustomerByReference` miss: treat only `StatusCode == HttpStatusCode.NotFound` as absent (verified live: a miss is 404). Every other failure, including an unreadable body, is a failure, never "absent".

### Enums (`MaxioAdvancedBilling.Models.Enums`; open string enums, `.Value` is the wire string)

| Enum | Values needed | source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`. Ended (resubscribe allowed): `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`. Every other value, unknown or null included, counts as an existing subscription. | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day`, `Month` | `Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Remittance` (always sent) | `Models/Enums/CollectionMethod.cs` |

### Client construction, auth, server

| Fact | Value | source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions> configure)` (namespace `MaxioAdvancedBilling`); returns `IHttpClientBuilder`; singleton client; supplies `ILoggerFactory`; `HttpClient.Timeout` infinite | `ServiceCollectionExtensions.cs` |
| Auth | HTTP Basic: `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (SDK default; `Eu` is the only other) | `Servers/ServerEnvironment.cs` |
| Site | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (default is the literal `"subdomain"`); URL template `https://{site}.chargify.com` | `Servers/ProductionOptions.cs` |
| Base URL override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. A literal URL is used as given (only a trailing `/` is trimmed). | `Core/Models/UrlTemplate.cs` |
| Server groups | all six operations are on `Production`; `Ebb` is not touched | `sdk-map.md` |
| Options types | `MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries`, `Delay`, ...), `.LoggingOptions`; `options.Timeout`; `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout }` | `sdk-map.md`, `dotnet-configuration-resilience` |
| Exceptions | `MaxioAdvancedBilling.Core.Exceptions`: `ApiException`, `ApiException<T>`, `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException`, `AuthSchemeException`, `SdkException` | `sdk-map.md` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` accepted by `CreateSubscription` must be the `Handle` of a non-archived product that the configured family lists (ordinal match) | `CreateSubscription` from `ListProductsForProductFamily` | `SubscriptionService.EnsurePlanIsOnOfferAsync`, before any claim or write; it runs the same capped listing method (`ListPlansAsync`) that `GET /api/subscription-plans` uses. Unknown handle gives 404; if the listing was truncated and the handle is not found, give 503, not 404. |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 2 | When the options delegate runs, what the client captures once, and who owns `HttpClient`: getting it wrong gives a client silently pointed at the default site or one that ignores configuration | **MUST load `dotnet-client-initialization`** |
| 2 | A blank or unset credential does not fail where you expect, and the SDK has its own environment-variable fallback that can mask a missing `Maxio:ApiKey` | **MUST load `dotnet-authentication`** |
| 5-7 | How request records, the optional `Body`, `RequestOptions` and the cancellation token are passed; response envelopes nest the payload one level down | **MUST load `dotnet-calling-endpoints`** |
| 5-7 | Nearly every response member is nullable, enums are open, timestamps are `DateTimeOffset`; reading them as non-null or closed breaks on real data | **MUST load `dotnet-models`** |
| 5-7 | Which exception types reach a catch ladder; a ladder of typed catches only lets several escape, and Case A and Case B are not interchangeable | **MUST load `dotnet-error-handling`** |
| 5 | The 404 body of `ListProductsForProductFamily` is typed as a bare string: a different body shape on that status changes which exception type arrives. Branch on status, not on accessor alone | **MUST load `dotnet-error-handling`** |
| 2, 6 | What `Timeout` actually bounds, which writes the SDK resends by itself, and what an interrupted write leaves behind | **MUST load `dotnet-configuration-resilience`** |
| 6 | Our own budget token expiring mid-write does not surface as the same exception as an SDK timeout, and a client disconnect during a write is also an unknown outcome | **MUST load `dotnet-configuration-resilience`** |
| 2 | What the SDK logs on its own once registered through DI, and what body logging would expose (name, email) | **MUST load `dotnet-configuration-resilience`** |
| 9 | Where the stub seam is, how retries behave under test, and how to make a connection fail | **MUST load `dotnet-testing`** |
| 4 | App, not SDK: the in-memory EF provider may raise a different exception type than SQL Server on a duplicate primary key, and a failed `SaveChanges` leaves the entity tracked (detach or use a fresh context). Prove the refusal with a test | n/a |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2 registration |
| `maxio-advanced-billing:dotnet-authentication` | step 2 credentials and fail-fast |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 5-7 calls |
| `maxio-advanced-billing:dotnet-models` | steps 5-7 payloads and mapping |
| `maxio-advanced-billing:dotnet-error-handling` | steps 5-8 error boundary |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 5-7 retries, timeouts, base URL, logging, paging |
| `maxio-advanced-billing:dotnet-testing` | step 9 |

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `IConfiguration` section `Maxio`. `ValidateOnStart`: host refuses to start if `ApiKey` or `ProductFamilyHandle` is blank, if both `Subdomain` and `BaseUrl` are blank, or if a non-blank `BaseUrl` is not an absolute http(s) URI. The constant Basic password `x` needs no check. Values are never logged. |
| 2 | Secret sourcing and rotation | .NET user-secrets in Development, environment/secret store (`Maxio__ApiKey`) elsewhere. Options are built once at first client resolve; rotation needs a restart. No hot rotation required. |
| 3 | Total timeout budget | 30 s for all provider work in one HTTP request, enforced by a `CancellationTokenSource` in the billing service; per-attempt `options.Timeout` 10 s. Reads link the request's abort token. Writes and claim bookkeeping use a budget token NOT linked to the caller's abort. The re-read after a failed write gets its own fresh 10 s token. |
| 4 | Retries | Client `Retry.MaxRetries = 2`, `Delay` 500 ms (reads retried). `CreateCustomer` and `CreateSubscription` pass `new RequestOptions { MaxRetries = 0 }`. |
| 5 | Idempotency and ambiguous writes | Neither request record has an idempotency member. `CreateCustomer`: real key is `customer.reference`, which the operation docs say allows one customer per value; reconcile with `ReadCustomerByReference`. `CreateSubscription`: no documented key (uniqueness of subscription `reference` is `UNVERIFIED`, not relied on); local claim plus a per-attempt GUID `reference` stored in the claim before the call; reconcile with `FindSubscription`. The injected `Idempotency-Key` header is not a key. |
| 6 | Observability | Information: customer created, subscription created (Maxio ids, plan handle). Warning: provider 422 (with its `errors` strings) and 429, unconfirmed write, claim bookkeeping failure, paging cap hit, and each failed billing request with its `TraceIdentifier` (`ExceptionMiddleware`). Error: 401/403, 5xx, no response, deserialization failure. The declared error bodies carry no correlation id. Request bodies and the API key are never logged; claim keys hash the customer reference so EF error logs carry no email. |
| 7 | Sensitive data | Customer first/last name and email go in the create body; no card data. `LogRequestBody` and header logging off (set explicitly); `LoggerFactory` comes from the DI extension. Do not echo names or email in own logs. |
| 8 | Environment selection | `Production` group only, `ServerEnvironment.Us` default. Dev/test: sandbox site chosen by `Maxio:Subdomain` and its API key. Another site or host (including a mock): `Maxio:Subdomain` or `Maxio:BaseUrl`. The SDK declares no sandbox environment; test traffic stays off live by using only sandbox-site credentials, and automated tests stub HTTP. |
| 9 | Duplicate prevention | See DUPLICATE CLAIMS. Verified live: three concurrent subscribes by a new shopper sent one customer POST and one subscription POST. |
| 10 | Partial results | Plan listing: `PerPage = 200`, stop on a short page, cap 5 pages; response carries `truncated: true` when the cap is hit. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Unknown means timeout, connection failure, our budget cancelling mid-write, HTTP 408 or 5xx, or an unreadable 2xx. Other 4xx is a definite refusal and releases the claim. |
| 12 | Missing local records | Provider is the source of truth. `my-subscriptions` looks the customer up by reference (no local record needed). A request that finds a fresh Pending claim waits up to 15 s for it, then answers 409. Otherwise a claim is checked against the provider (live subscription on the plan, then `FindSubscription`): found is returned and the claim marked Completed; a recent Unknown answers 202; anything else is taken over (compare-and-swap on the claim reference) and created. Restarting the in-memory store loses claims, so the live-subscription check also runs before every create. |

Caller-facing mapping: 201 created; 200 already subscribed; 202 subscription outcome pending; 400 missing `planHandle` or unreadable body; 401 no token or unknown account; 409 in progress; 404 unknown plan; 422 provider validation (with its `errors` strings); 502 provider 401/403, other unexpected status or unreadable body; 503 provider 429, 408, 5xx or unreachable, or an unconfirmed customer create.

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `BillingClaims` table in `CatalogContext`, key `customer:{SHA-256 of reference}` | primary key on `Key` | `EfBillingClaimStore.TryAddAsync` catches `DbUpdateException` (SQL Server) / `ArgumentException` (in-memory) and returns false; the loser polls, then reads the customer by reference | `SubscriptionService.EnsureCustomerAsync` → `EfBillingClaimStore.TryAddAsync`; then `SubscriptionService.CreateCustomerHoldingClaimAsync` → `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | `BillingClaims`, key `subscription:{SHA-256 of reference}:{planHandle}` | primary key on `Key` | same `catch`; the loser waits for the holder, then returns its subscription (row 12) | `SubscriptionService.EnsureSubscriptionAsync` → `EfBillingClaimStore.TryAddAsync`; then `SubscriptionService.CreateSubscriptionHoldingClaimAsync` → `MaxioBillingGateway.CreateSubscriptionAsync` |

Release the claim when the provider refuses (definite 4xx). Keep it as Unknown when the outcome is unknown. The customer claim is released as soon as the customer is settled.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | 5 pages of 200 | `truncated` boolean on the plan-list result and on the `GET /api/subscription-plans` response | `MaxioBillingGateway.ListPlansAsync` sets `PlanCatalog.Truncated`; `SubscriptionPlanListEndpoint.HandleAsync` copies it to `ListSubscriptionPlansResponse.Truncated` |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | lower-cased username (`customer.reference`) | `catch (BillingException) when OutcomeUnknown` in `SubscriptionService.CreateCustomerHoldingClaimAsync`; a claim left Unknown is taken over by `TryTakeOverCustomerClaimAsync` on the next request | `SubscriptionEndpointsTest.RecoversWhenTheConnectionDropsAfterTheCustomerWasCreated`; `Subscribe.RecordsAnUnconfirmedCustomerAsUnknownAndSettlesItNextTime` |
| `CreateSubscription` | `FindSubscription` | GUID `reference` stored in the claim before the call | `catch` in `SubscriptionService.CreateSubscriptionHoldingClaimAsync`; an Unknown claim is settled by `EnsureSubscriptionAsync` or `SettleUnknownClaimsAsync` | `SubscriptionEndpointsTest.RecoversWhenTheConnectionDropsAfterTheSubscriptionWasCreated`, `ReportsPendingRatherThanResendingWhenTheResultIsUnknown` |

If the re-read finds nothing or also fails, the claim stays Unknown. For a subscription the response is 202 and the next `POST /api/subscriptions` or `GET /api/my-subscriptions` of that user settles it (release only when not found and older than 2 min). For a customer the response is 503 and the next POST takes the claim over at once, because Maxio keeps customer references unique.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**
- One live subscription per user per plan. A second subscribe to the same plan returns the existing one; a different plan creates a second subscription (plan change is out of scope). Decided: `SubscriptionService.FindLiveSubscriptionAsync` / `IsLiveOnPlan`.
- Customer `reference` is the lower-cased username. The shared sandbox already holds subscriptions under the seeded demo users, so their first subscribe to `eshop-pro` answers 200 "already subscribed". Decided: `Subscriber.CustomerReference`.
- eShopOnWeb has no first/last name: `FirstName` = local part of the email, `LastName` = `"eShopOnWeb"`; `Email` from Identity, else the username; a token for an account that no longer exists gets 401. Decided: `SubscriptionService.ToNewCustomer`, `SubscriberResolver.GetSubscriberAsync`.
- `planHandle` is required in the POST body; no default plan is configured or hard-coded, because no `Maxio:` key exists for one and the catalog must be swappable. Decided: `CreateSubscriptionEndpoint.HandleAsync`.
- `MAXIO_ENVIRONMENT` is not bound: it is not among the four required keys. The planner checked it and the SDK default environment is compatible with it; a differently hosted site is reached with `Maxio:BaseUrl`.
- The metered component `api-call` is not needed by the subscribe flow; no usage reporting is built.
- Card-less signup needs `payment_collection_method = remittance` (verified live, section 2). Shoppers are invoiced rather than charged.
- The SDK `ProjectReference` path is local to this machine; `src/PublicApi/Dockerfile` cannot build it elsewhere. `Web` does not reference it.
