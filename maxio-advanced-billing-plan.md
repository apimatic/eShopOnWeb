# Maxio Advanced Billing: subscription billing for eShopOnWeb (.NET SDK plan)

SDK root (read-only, ships in the plugin): `sdk/dotnet/`. Project to reference: `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`. All `source` cells are relative to the SDK root.

## 1. Scope & sequence

Names of application types below are proposals (`YOUR CALL — not in the map`).

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Environment: `global.json` `rollForward: latestMajor`; `dotnet add` a `<ProjectReference>` from `src/Infrastructure` to the SDK project; restore and build before writing code | none |
| 2 | Settings and client: bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; validate at startup; register the client from **PublicApi only** (an extension method in Infrastructure that `Web` never calls). Load secrets into user-secrets of `src/PublicApi` (it already has a `UserSecretsId`) from the `MAXIO_*` variables, without echoing values | none |
| 3 | ApplicationCore: billing service interface, DTOs, billing exception (status + caller-safe message), claim and link entities. Infrastructure: Maxio implementation, claim store, `DbSet`s on `CatalogContext`, `Data/Config/*Configuration.cs` | none |
| 4 | `GET /api/subscription-plans` (JWT) | `ListProductsForProductFamily` |
| 5 | `POST /api/subscriptions` (JWT), body `{ "planHandle": "..." }`: resolve user, validate plan, claim, ensure customer, find existing, create, record | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription` |
| 6 | `GET /api/my-subscriptions` (JWT); no customer yet means an empty list and no write | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 7 | `ExceptionMiddleware` branch for the billing exception (today it writes `exception.Message` with status 500 for everything) | none |
| 8 | Tests (stubbed SDK transport), give the existing PublicApi test hosts placeholder `Maxio:` settings, build, test, live sandbox verification, user guide | all |

Repo conventions (pattern, then the one exemplar to imitate):

| Pattern | Exemplar |
| --- | --- |
| Authorized minimal endpoint (`IEndpoint<...>`, `AddRoute`, `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` on the lambda, scoped services as **lambda parameters**, not constructor ones) | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Response DTO deriving `BaseResponse`, one file per type, `Endpoint.TypeName.cs` naming | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemResponse.cs` |
| Exception to HTTP status mapping | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Caller identity: the JWT carries `ClaimTypes.Name` = the user name **as typed at login**, plus roles; no id or email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Persistence: `IRepository<T>` over `CatalogContext`, `T : IAggregateRoot` (`BaseEntity` has an `int Id`; a string-keyed entity need not derive from it) | `src/Infrastructure/Data/EfRepository.cs` |
| Central package versions | `Directory.Packages.props` |

## 2. CONTRACT SHEET

⚠ Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Every method below also takes `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`. Each has an `…AsResult` sibling.

| Controller · signature | Request record and members | Body model and fields (`CSharp` (wire): type, required?) | Response and fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …)` | `ProductFamilyId: string`, required: "the product family's id or its handle prefixed with `handle:`" · `Page: int = 1` · `PerPage: int = 20` (max 200) · `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → `.Product` (required, `MaxioAdvancedBilling.Models.Product`): `Id` int?, `Name` string?, `Handle` string?, `Description` string?, `PriceInCents` long?, `Interval` int?, `IntervalUnit` (`Models.Enums.IntervalUnit?`), `ArchivedAt` DateTimeOffset?, `RequireCreditCard` bool? | A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` | `page`/`per_page`, no SDK pager: loop yourself | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs` |
| `client.Customers` · `ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …)` | `Reference: string`, required | none | `MaxioAdvancedBilling.Models.CustomerResponse` → `.Customer` (required): `Id` int?, `Reference` string?, `Email` string? | B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; "not found" is `ex.StatusCode == HttpStatusCode.NotFound` (`UNVERIFIED` that a miss is 404: treat only 404 as absent, everything else is a failure) | none | `map/operations/Customers.md`; `Api/Customers.cs` |
| `client.Customers` · `CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …)` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (always set it) | `CreateCustomerRequest.Customer` (customer): required `MaxioAdvancedBilling.Models.CreateCustomer` with `FirstName` (first_name): string, required · `LastName` (last_name): string, required · `Email` (email): string, required · `Reference` (reference): string?, optional in the model, **always send**. Provider docs: only one customer per reference value | `CustomerResponse` → `.Customer.Id` int? | A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError`. `CustomerErrorResponseModel.Errors` is `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` with `TryGetCustomerError`, `TryGetListOfString`, `TryGetUnknown` | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Api/Customers.cs` |
| `client.Customers` · `ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …)` | `CustomerId: int`, required (the Maxio id) | none | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each `.Subscription` is **nullable** (fields listed below the table) | B: `ApiException<RawError>` | none (the record has no page member) | `map/operations/Customers.md` |
| `client.Subscriptions` · `CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …)` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set it). No idempotency-key member | `CreateSubscriptionRequest.Subscription` (subscription): required `MaxioAdvancedBilling.Models.CreateSubscription`, all members optional. Send `ProductHandle` (product_handle): string? · `CustomerId` (customer_id): int? · `Reference` (reference): string? (your app's value for the subscription). Left out on purpose: `ProductId`, `ProductPricePointHandle/Id`, `CustomerReference`, `CustomerAttributes`, every payment-profile/card/bank member, coupons, components, billing dates, `PaymentCollectionMethod` (see the `UNVERIFIED` row below) | `SubscriptionResponse` → `.Subscription?`; a null here after a 2xx is an unknown outcome | A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422], `ErrorListResponseModel.Errors` (errors): `IReadOnlyList<string>`, required · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Api/Subscriptions.cs` |
| `client.ProductFamilies` · `ListProductFamilies(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductFamiliesRequest request, …)` (**only if** the `handle:` form fails live) | all members optional; send an empty record | none | `IReadOnlyList<ProductFamilyResponse>` → `.ProductFamily?`: `Id` int?, `Handle` string? | B: `ApiException<RawError>` | none | `map/operations/ProductFamilies.md`; `Models/ProductFamily.cs` |

`MaxioAdvancedBilling.Models.Subscription` fields read (all nullable): `Id` (id) int · `State` (state) `Models.Enums.SubscriptionState` · `Reference` (reference) string · `ProductPriceInCents` (product_price_in_cents) long · `Currency` (currency) string · `NextAssessmentAt` (next_assessment_at) DateTimeOffset · `CurrentPeriodEndsAt` (current_period_ends_at) DateTimeOffset · `ActivatedAt`, `CreatedAt` DateTimeOffset · `CancelAtEndOfPeriod` bool · `Customer` · `Product` (`Models.Product`: `Handle`, `Name`, `PriceInCents`, `Interval`, `IntervalUnit`). `Product` can be null (provider docs: subscriptions built without a product). Source: `Models/Subscription.cs`, `Api/Customers.cs`.

"Next billing date" = `NextAssessmentAt`, falling back to `CurrentPeriodEndsAt` (`YOUR CALL — not in the map`). "Price" = `Subscription.ProductPriceInCents`, falling back to `Product.PriceInCents`; values are cents.

### Behaviour facts that need live confirmation

| Fact | Defensive directive | Source |
| --- | --- | --- |
| The `handle:` family id is percent-encoded into the path (`handle%3A…`) | Use `"handle:" + Maxio:ProductFamilyHandle`; if the live call 404s for a family that exists, resolve the numeric id with `ListProductFamilies` matching `Handle` | `UNVERIFIED`; `Core/TemplateParamsFactory.cs` |
| Whether a no-card signup is accepted with the collection method left unset | Leave it unset. The task says these plans need no payment method. If live signup returns 422 naming payment details, send `PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance` and tell the user | `UNVERIFIED`; `Models/Enums/CollectionMethod.cs` |
| Whether the provider rejects a duplicate subscription `reference` | Do not rely on it as a guard; the claim in section 5 is the guard | `UNVERIFIED` |
| Whether `Subscription.Product` is populated in list results | Null-safe mapping; match the plan by `Product?.Handle`, and by `Reference` for your own writes | `UNVERIFIED` |
| Package resolution: a `net8.0` app consumes the SDK's `netstandard2.0` build, which pins `System.Text.Json` 10.0.x, `System.Net.Http.Json` and `Microsoft.Extensions.*` 10.0.x, above this repo's 8.0.x pins | Restore right after adding the reference. On `NU1605`, raise only the named `PackageVersion` in `Directory.Packages.props`; then build the whole solution, `Web` included | `UNVERIFIED` (restore settles it); `Directory.Packages.props` in the SDK root |

### Enum values

| Type (`MaxioAdvancedBilling.Models.Enums`) | Members (wire value) | Source |
| --- | --- | --- |
| `SubscriptionState` (open string enum; `.Value` gives the wire string) | `Pending` pending · `Trialing` trialing · `Assessing` assessing · `Active` active · `SoftFailure` soft_failure · `PastDue` past_due · `Suspended` suspended · `Unpaid` unpaid · `Paused` paused · `OnHold` on_hold · `AwaitingSignup` awaiting_signup · ended: `Canceled` canceled, `Expired` expired, `FailedToCreate` failed_to_create, `TrialEnded` trial_ended | `Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` day · `Month` month | `Models/Enums/IntervalUnit.cs` |

"Already subscribed" = a subscription to the same plan handle in any state other than the four ended ones; an unknown or null state counts as existing (`YOUR CALL — not in the map`).

### Client construction, auth, servers

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(options => …)` (namespace `MaxioAdvancedBilling`); registers a **singleton** `MaxioAdvancedBillingClient`, returns `IHttpClientBuilder` | `ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (`x` is the literal the provider expects, not a secret) | `sdk-map.md` Servers & auth |
| Environment | `options.Environment` = `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu`; no sandbox member. There is no `Maxio:` environment key, so leave `Us` | `Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>` (SDK default is the literal `subdomain`) | `Servers/ProductionOptions.cs` |
| Base URL override | When `Maxio:BaseUrl` is set: `options.Server.Production.Us.BaseUrl = <value>` (only a trailing `/` is trimmed; paths are appended) | `Core/Models/UrlTemplate.cs` |
| Server group | every operation above is on `Production`; `Ebb` is not touched | `sdk-map.md` |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `planHandle` sent as `product_handle` must be the handle of a non-archived product that the configured family returns | `CreateSubscription` ← `ListProductsForProductFamily` | In the billing service's subscribe method (proposed `SubscribeAsync`), by calling the same plan-list method that backs `GET /api/subscription-plans`, before the claim and before `CreateSubscription`. Unknown handle → 400 |
| `customer_id` must be the id of the customer whose reference is the authenticated user's; never taken from the request | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | Same service: the id comes only from the ensure-customer step keyed on the token's user |

## 3. Trap notes

| Step | Hazard (cost if missed) | Load |
| --- | --- | --- |
| 2 | How long the registered client and its handler live, and when the `configure` callback runs, affects DNS failover and when a bad setting surfaces | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| 2 | Credentials have an environment-variable fallback inside the SDK, so a missing `Maxio:ApiKey` may not fail where you expect | MUST load `maxio-advanced-billing:dotnet-authentication` |
| 2 | The default `Timeout` and retry set give a very long worst case, and `Timeout` does not bound what its name suggests | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 2 | Logging is on once registered through DI; what gets redacted differs between URL, headers and body | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4 | A list call returns one page only; an unbounded or silently capped loop gives wrong plan lists and wrong plan validation | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 4-6 | Call shape (request record, `requestOptions`, token) is easy to get wrong from memory | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| 4-6 | Nullable members, unions, open enums and `DateTimeOffset?` mapping onto your DTOs can throw or mislabel | MUST load `maxio-advanced-billing:dotnet-models` |
| 5 | Some statuses resend a `POST`; a duplicate subscription or customer is a billing defect | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 5 | A failed or cancelled write may already have been applied; reporting "failed" invites a second subscription. The caller's request token (double-click, navigation away) can cancel a write or its re-read | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 5-7 | Typed and raw error cases, undecodable bodies, transport and auth failures are different exception types; `ex.Message` contains the request URL and the existing middleware would echo it to the client. Here `ListProductsForProductFamily`'s 404 body is declared as a bare string | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 8 | What to stub to test SDK-calling code without live traffic, and how retries and delays behave under test | MUST load `maxio-advanced-billing:dotnet-testing` |

Application-side hazards (not SDK; `YOUR CALL — not in the map`):
- The in-memory identity store regenerates `ApplicationUser.Id` on every restart while the sandbox keeps customers, so the id is unusable as the Maxio reference. Use the stored `UserName` (look it up with `UserManager.FindByNameAsync`, then lower-invariant); the token's name claim keeps whatever casing was typed.
- The in-memory provider enforces primary keys, not unique indexes. It is expected to raise `ArgumentException` for a duplicate key, while a relational provider raises `DbUpdateException`: catch both and prove it with a test. A failed `Added` entity stays tracked in that `DbContext`, so detach it or use a separate scope.
- `IEndpoint` instances are built at route-mapping time: a scoped dependency in an endpoint constructor is the wrong lifetime.
- `FunctionalTests` and `PublicApiIntegrationTests` boot `PublicApi` without Maxio settings; startup validation will fail them unless the test hosts supply placeholder values. Validate at host start (`ValidateOnStart`), so test configuration added by `WebApplicationFactory` is seen.
- `CatalogContext` has SQL Server migrations; new entities need one for the non-in-memory path.
- user-secrets load only in the `Development` environment (the `PublicApi` launch profile sets it).

## 4. REQUIRED READING (load all before implementing)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2: registration, handler, lifetime |
| `maxio-advanced-billing:dotnet-authentication` | step 2: credentials and startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 4, 5: timeouts, retries, base URL, paging, logging, unknown outcomes |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4-6: operation calls |
| `maxio-advanced-billing:dotnet-models` | steps 4-6: request building and response mapping |
| `maxio-advanced-billing:dotnet-error-handling` | steps 5-7: error boundary |
| `maxio-advanced-billing:dotnet-testing` | step 8: tests |

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

All decisions here are about the application (`YOUR CALL — not in the map`) unless a source is given.

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Source is `IConfiguration` section `Maxio`. `PublicApi` refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, when both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank, or when `Maxio:BaseUrl` is set but not an absolute http(s) URI. Set `BasicAuth` in code so the SDK's `MAXIO_ADVANCED_BILLING_*` variables are never the source. The password is a constant. `Web` needs none of this |
| 2 | Secret sourcing and rotation | .NET user-secrets in development (loaded from the `MAXIO_*` variables), configuration provider of choice in deployment. Nothing in the repo. Options are built once when the singleton client is first resolved, so a rotated key needs a restart. No hot rotation required |
| 3 | Total timeout budget | Per attempt `options.Timeout` = 10 s. Per HTTP request a single linked `CancellationTokenSource` of 30 s in the billing service covers all SDK calls in it (one home, not per call site). Once `CreateCustomer` or `CreateSubscription` is about to be sent, the write and its settle re-read use their own bounded tokens (15 s each), not the request-abort token, so worst case for subscribe is about 60 s |
| 4 | Write-retry ownership | GETs keep SDK retries with `Retry.MaxRetries` = 2. Both writes (`CreateCustomer`, `CreateSubscription`) pass `new MaxioAdvancedBilling.Core.RequestOptions { MaxRetries = 0 }`: sent once, then reconciled. Do not add `POST` to `IdempotentMethods` |
| 5 | Idempotency and ambiguous writes | `CreateCustomer`: no key member; natural key is `reference` (documented unique); reconcile with `ReadCustomerByReference`. `CreateSubscription`: no key member; reconcile with `ListCustomerSubscriptions` by our `reference`. Reference format: `{userRef}:{planHandle}:{n}` where `n` = count of the customer's existing subscriptions, so concurrent attempts compute the same value and a resubscribe after cancellation gets a new one. The injected `Idempotency-Key` header is not a key |
| 6 | Observability | Information: operation, plan handle, Maxio customer and subscription ids, outcome (created / already existed). Warning: provider 4xx with status and `Errors` strings, claim rejections. Error: transport failures, 5xx, 401/403, unknown outcomes. The declared error bodies carry no correlation id, so log `HttpContext.TraceIdentifier` / `CorrelationId()` with the status. Never log email or name |
| 7 | Sensitive data | Yes: customer first name, last name, email (and the reference, which is an email-shaped user name). No card data. Keep `LogRequestBody` = false, assign `options.Logging.LoggerFactory` explicitly from DI, never put provider error bodies that may echo the email into caller responses verbatim for `CreateCustomer`. Bodies are JSON, so there is no form deny-list to extend |
| 8 | Environment selection | Only the `Production` group. `ServerEnvironment.Us`; development and test use the sandbox **site** (subdomain + key from user-secrets), since the SDK has no sandbox environment. Another site is a config change; another host (EU, mock, proxy) is `Maxio:BaseUrl`. Automated tests use a stubbed `HttpMessageHandler` and reach no live host |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. One claim per user (`subscribe:{userRef}`) covers both writes. Link/claim tables live in `CatalogContext`; with `UseOnlyInMemoryDatabase=true` they do not outlive the process (accepted by the task), and the provider reads inside the claim (customer by reference, subscriptions by customer) keep a restart from duplicating |
| 10 | Partial results | See PAGED READS |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Unsettled outcome: keep the claim row in state Unknown with plan handle and reference, answer 503 with a "pending, check my-subscriptions" message (never "failed"); the next subscribe for that user settles it first |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | New claim entity in `CatalogContext`, string **primary key** `subscribe:{userRef}` | Primary-key violation on insert, made before `ReadCustomerByReference`/`CreateCustomer` | In the claim store's try-claim method (`catch` of `ArgumentException` for in-memory, `DbUpdateException` for relational), returning "not claimed" | TBD |
| `CreateSubscription` | Same row, held across customer ensure, existing-subscription read and create | Same primary-key violation | Same claim store method | TBD |

Claim lifecycle: claim → provider reads → SDK write → record link (user, plan, customer id, subscription id) → delete claim. A second caller rejected while the row is Pending gets 409 "subscription request already in progress" (throw/map like `DuplicateException`). Delete the claim in `finally` when the outcome is known (success, or provider refusal). Keep it only for Unknown. A Pending row older than 2 minutes, or an Unknown one, may be taken over: settle from the provider first; give the row a concurrency token so two takeovers cannot both succeed. After claiming, always check `ListCustomerSubscriptions` for a live subscription to the plan and return it (200) instead of creating (201 when created).

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage` = 200, stop on a page shorter than 200, hard cap 10 pages | Plan-list result carries `Truncated`; `GET /api/subscription-plans` returns `"truncated": true`. In subscribe validation, a handle not found in a truncated list is a 503, not a 400 | TBD |

`ListCustomerSubscriptions` has no paging members and no pagination in the map, so it is not a paged read.

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer `reference` = `{userRef}` | TBD | TBD |
| `CreateSubscription` | `ListCustomerSubscriptions(customerId)` | `Subscription.Reference` equal to the sent value; failing that, a non-ended subscription with the same `Product.Handle` | TBD | TBD |

Treat as unknown: `SdkConnectionException` (includes `SdkTimeoutException`), cancellation by the write's own token, 5xx, an undecodable 2xx, and a 2xx with a null `Subscription`/`Id`. A 4xx is a refusal (release the claim), except that a 422 from either create is re-read once, since another process may have created the record first.

Caller-facing status mapping (proposal): plan unknown → 400 · provider 422 on subscription → 422 with the provider's `Errors` strings · provider 401/403/429, 5xx, transport, undecodable body → 502/503 with a generic message · claim held → 409 · no token or unknown user → 401.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions** (no one is available to answer):
1. `POST /api/subscriptions` requires `planHandle` in the body. No plan handle is hard-coded, since the build must run against a different catalog; the task's "Pro is the default target" is treated as the demo choice (used in the verification guide), not an in-code default.
2. A user may hold one live subscription per plan; a repeat request for the same plan returns the existing one. Plan change and cancel are out of scope.
3. Scope is the three `PublicApi` endpoints; no storefront (`Web`/Blazor) UI and no webhooks.
4. eShop users have no first/last name, so the Maxio customer uses the email's local part as first name and a fixed last name such as `Shopper`; email is `ApplicationUser.Email`, falling back to `UserName`.
5. The customer reference is the lower-cased stored user name. Environments sharing one Maxio site therefore share customers for equal user names.
6. `GET /api/my-subscriptions` returns all of the customer's subscriptions, including ended ones, with their state.
7. The SDK is referenced by project path into the plugin directory: the build works only where the plugin is installed at that path (the Dockerfile and CI cannot build it). Say so at hand-over. A verification run against the shared sandbox may find subscriptions left by earlier runs and report "already subscribed".
