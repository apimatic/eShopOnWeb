# Maxio Advanced Billing: subscription billing for eShopOnWeb (PublicApi)

SDK: `MaxioAdvancedBilling` (.NET), source at `<plugin-root>/sdk/dotnet/`. All `Source` paths below are relative to that SDK root unless prefixed `repo:`.

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | `repo:global.json` `rollForward` -> `latestMajor` (the SDK is `LangVersion 14`, needs the .NET 10 SDK). Add a `ProjectReference` to `<plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` from the project that calls Maxio. Restore and build the WHOLE solution (see trap T1). | none |
| 2 | `Maxio:` settings binding + startup validation + DI registration of the client; load user-secrets for `repo:src/PublicApi` from the env vars (never echo values). | none |
| 3 | Claim store: new entity in `CatalogContext` (string primary key) + EF migration for SQL Server. | none |
| 4 | Billing service + one Maxio gateway: list plans for the configured family. | `ProductFamilies.ListProductsForProductFamily` |
| 5 | Subscribe: validate plan -> ensure customer -> return existing live subscription -> claim -> create -> record. | step 4, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` |
| 6 | My subscriptions (provider is the source of truth). | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 7 | Endpoints `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`; caller-safe error translation. | none |
| 8 | Tests (HttpClient stub seam), placeholder `Maxio` config for the existing PublicApi test hosts, then live verification against the sandbox. | all of the above |

The metered component `api-call` is not needed by any of the three endpoints: no component or usage operation is in scope.

### Repo conventions (pattern + exemplar to imitate)

| Convention | Exemplar |
| --- | --- |
| Endpoint = `IEndpoint<IResult, ...>` class in a `<Capability>Endpoints` folder; scoped services come in as route-lambda parameters, not constructor | `repo:src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Request/response classes in sibling files, deriving `BaseRequest` / `BaseResponse` | `repo:src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemResponse.cs` |
| JWT: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]` MUST be stated (Identity registers its cookie scheme too). Token carries only name + roles: identity is `User.Identity.Name` (the username) | `repo:src/Infrastructure/Identity/IdentityTokenClaimService.cs` |
| Error middleware writes `exception.Message` on a 500, `DuplicateException` -> 409: SDK exceptions must never reach it untranslated | `repo:src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Store: EF `CatalogContext` + `IEntityTypeConfiguration`; in-memory switch in `repo:src/Infrastructure/Dependencies.cs` | `repo:src/Infrastructure/Data/Config/CatalogBrandConfiguration.cs` |
| Test hosts that boot PublicApi (no real Maxio config): `PublicApiIntegrationTests` (`appsettings.test.json`) and `FunctionalTests` (environment `Testing`, no user-secrets) | `repo:tests/FunctionalTests/PublicApi/ApiTestFixture.cs` |

## 2. CONTRACT SHEET

WARNING: Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter, built with an object initializer whose property names are the record's own, never flat arguments.

WARNING: Write every SDK type fully-qualified (or with the matching `using`), using the namespace its source path implies, taken from the path given for THAT type, never from where a neighbouring type sits.

Namespaces: `MaxioAdvancedBilling` · `.Models` · `.Models.Enums` · `.Models.AnyOf` · `.Errors` · `.Requests.Customers` · `.Requests.Subscriptions` · `.Requests.ProductFamilies` · `.Servers` · `.Core` (`RequestOptions`) · `.Core.Configuration` (`RetryOptions`, `LoggingOptions`) · `.Core.Exceptions` · `.Core.ErrorResponse` (`RawError`) · `.Core.Authentication.Basic`. SDK `Models.Product` / `Customer` / `Subscription` will collide with same-named application types.

Every method below also takes `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Call | Request record (members) | Body model (wire names) | Response and fields read | Errors | Paging | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(request)` | `ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` (id, or handle prefixed `handle:`), `Page: int = 1`, `PerPage: int = 20` (max 200), `IncludeArchived: bool?` (leave unset) | none | `IReadOnlyList<ProductResponse>`; `ProductResponse.Product` (required) -> `Id int?`, `Handle (handle) string?`, `Name string?`, `Description string?`, `PriceInCents (price_in_cents) long?`, `Interval int?`, `IntervalUnit (interval_unit) IntervalUnit?`, `TrialInterval int?`, `InitialChargeInCents long?`, `RequireCreditCard (require_credit_card) bool?`, `ArchivedAt DateTimeOffset?` | Case A `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string)` [404], `TryGetRawError(out RawError)` | `Page`/`PerPage`, you loop; no SDK pager | `map/operations/ProductFamilies.md`; `Models/Product.cs` |
| `client.Customers.ReadCustomerByReference(request)` | `ReadCustomerByReferenceRequest`: `Reference: string, required` | none | `CustomerResponse.Customer` (required) -> `Id int?`, `Reference string?`, `Email string?` | Case B `ApiException<RawError>`; "no such customer" = `StatusCode == NotFound` (UNVERIFIED: treat only 404 as absent, propagate every other status) | none | `map/operations/Customers.md` |
| `client.Customers.CreateCustomer(request)` | `CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (always set it) | `CreateCustomerRequest.Customer (customer): CreateCustomer, required` -> `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (set it; unique per customer). All other fields optional, not sent | `CustomerResponse.Customer.Id int?` | Case A `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel)` [422], `TryGetRawError`. `.Errors` is `ErrorsCustomerErrorResponse?` (AnyOf): `TryGetCustomerError(out CustomerError)` (`.Customer (customer) string?`), `TryGetListOfString(out IReadOnlyList<string>)`, `TryGetUnknown(out JsonElement)`; handle all three | none | `map/operations/Customers.md`; `Models/CreateCustomer.cs`; `Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions(request)` | `ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | none | `IReadOnlyList<SubscriptionResponse>`; each `.Subscription` is **nullable** -> fields below | Case B `ApiException<RawError>` | none declared (single call) | `map/operations/Customers.md` |
| `client.Subscriptions.CreateSubscription(request)` | `CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (always set it) | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required` -> `ProductHandle (product_handle): string?` (required unless `product_id`), `CustomerId (customer_id): int?` (required unless `customer_reference`/`customer_attributes`), `Reference (reference): string?` (set it: the reconciliation key), `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` (send `CollectionMethod.Remittance`, see note N1). No payment profile, card, bank, component or coupon fields | `SubscriptionResponse.Subscription?` -> fields below | Case A `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel)` [422] (`.Errors (errors): IReadOnlyList<string>, required`), `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Models/CreateSubscription.cs`; `Api/Subscriptions.cs` remarks |
| `client.Subscriptions.FindSubscription(request)` | `FindSubscriptionRequest`: `Reference: string?` | none | `SubscriptionResponse.Subscription?` | Case A `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError)` [404], `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Errors/FindSubscriptionError.cs` |
| `client.ProductFamilies.ListProductFamilies(request)` (contingency only, note N2) | `ListProductFamiliesRequest`: all optional date filters, leave unset | none | `IReadOnlyList<ProductFamilyResponse>`; `.ProductFamily?` -> `Id int?`, `Handle string?` | Case B | none | `map/operations/ProductFamilies.md`; `Models/ProductFamily.cs` |

**`Subscription` fields read** (`Models/Subscription.cs`, every one nullable): `Id (id) int?` · `State (state) SubscriptionState?` · `Reference (reference) string?` · `ProductPriceInCents (product_price_in_cents) long?` (recurring price actually subscribed; prefer over `Product.PriceInCents`) · `Currency (currency) string?` · `NextAssessmentAt (next_assessment_at) DateTimeOffset?` (next charge attempt: report as next billing date, fall back to `CurrentPeriodEndsAt`) · `CurrentPeriodEndsAt (current_period_ends_at) DateTimeOffset?` · `CreatedAt (created_at)` · `CancelAtEndOfPeriod (cancel_at_end_of_period) bool?` · `Product (product) Product?` (`Handle`, `Name`, `Interval`, `IntervalUnit`, `PriceInCents`) · `Customer (customer) Customer?`. Do not read `CurrentBillingAmountInCents` (returned only by ReadSubscription).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| the caller's `planHandle` must equal the `Handle` of a non-archived product of the configured family | `CreateSubscription` <- `ListProductsForProductFamily` | billing service subscribe method, against the plan-catalog read, before `CreateCustomer` and `CreateSubscription` (unknown handle -> 404, no write happens) |

The three endpoints accept no customer id, subscription id or reference from the caller: all are derived from the token or read from the provider.

### Enum values needed

| Type (`MaxioAdvancedBilling.Models.Enums`) | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending`, `FailedToCreate` (`failed_to_create`), `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue` (`past_due`), `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded` (`trial_ended`), `OnHold`, `AwaitingSignup` | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day`, `Month` | `Models/Enums/IntervalUnit.cs` |

These are open string enums, not C# enums; the wire string is `.Value`. "Ended" for duplicate detection = `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`; every other value, including unknown or null, counts as an existing subscription (application decision).

### Client construction, auth, server

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(o => { ... })` (namespace `MaxioAdvancedBilling`), returns `IHttpClientBuilder`; singleton client; supplies `LoggerFactory` from DI; the callback gets no `IServiceProvider`, so capture the bound settings | `ServiceCollectionExtensions.cs` |
| Auth | `o.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` | `sdk-map.md` Servers & auth |
| Environment | `o.Environment = ServerEnvironment.Us` (default; other member `Eu`) | `Servers/ServerEnvironment.cs` |
| Subdomain | `o.Server.Production.Us.Site = <Maxio:Subdomain>` (SDK default is the literal `"subdomain"`) | `Servers/ProductionOptions.cs` |
| `Maxio:BaseUrl` set | `o.Server.Production.Us.BaseUrl = <value>` (default `https://{site}.chargify.com`; a URL without `{site}` is used as is; a trailing slash is trimmed) | `Servers/ProductionOptions.cs`, `Core/Models/UrlTemplate.cs` |
| Per-call overrides | `new RequestOptions { MaxRetries = 0, Timeout = ... }` | `Core/RequestOptions.cs` |
| Exceptions | `SdkException` > `ApiException` > `ApiException<TError>`, `ResponseDeserializationException`; `SdkException` > `SdkConnectionException` > `SdkTimeoutException`; `AuthSchemeException` | `Core/Exceptions/` |

### Notes on contract facts

- **N1 (UNVERIFIED).** No card is captured, so the create sends `payment_collection_method = remittance` (documented for Relationship Invoicing sites; legacy Statements sites use `invoice`). Live verification must show a created subscription with its `State`; if the sandbox answers 422 naming the collection method, stop sending the field and re-verify.
- **N2 (UNVERIFIED).** The SDK percent-encodes path parameters, so `handle:<family>` goes out as `handle%3A<family>`. If live `ListProductsForProductFamily` answers 404 for the seeded family, resolve the numeric id with `ListProductFamilies` (match `Handle`) and pass `Id.ToString()`. Never hard-code the id.
- **N3.** `CreateSubscription` and `CreateCustomer` have no idempotency member on their request records. The injected `Idempotency-Key` header is not a key.
- **N4.** `CreateCustomer` remarks: only one customer per `reference` value. Nothing read says a subscription `reference` is unique: do not rely on it to reject duplicates.

### Application decisions the SDK facts force

Source of every row: `YOUR CALL — not in the map`. Each is a recommended default; once the code is written, overwrite the marker with the member that implements the decision.

| Topic | Decision |
| --- | --- |
| Customer reference | `eshop:<username lower-invariant>`, from the token. Stable across restarts; the Identity user `Id` is regenerated on every in-memory run and would create a second customer. |
| Customer fields | `Email` = user's email (fall back to username); `FirstName` = local part of the email; `LastName` = a fixed non-blank placeholder such as `Shopper` (the app stores no names). |
| Subscription reference | `<customer reference>:<planHandle>:<new attempt GUID>`, stored on the claim row BEFORE the create call. New per attempt so a resubscribe after cancel cannot clash; contains PII, so log only the attempt GUID. |
| Subscribe algorithm | (a) optional per-user in-process `SemaphoreSlim` so a double-click on one host waits and then gets the existing result (convenience, NOT the guard); (b) validate plan; (c) read customer by reference, create if absent (claim); (d) `ListCustomerSubscriptions`; a non-ended one with `Product.Handle == planHandle` -> return it (200, `created=false`); (e) claim; (f) create with `MaxRetries = 0`; (g) record id and state on the claim; return 201. |
| Rejected claim | Load the row, THEN re-read the provider. Fresh read shows a live subscription -> return it. Row pending/unknown and younger than 2 minutes -> 409 "in progress". Row completed but provider shows ended/none, or stale pending/unknown that the provider cannot find -> conditionally delete (concurrency token on the attempt GUID) and claim again. Never delete unconditionally. |
| HTTP results | 201 created · 200 already subscribed · 400 missing `planHandle` · 401 no token · 404 unknown plan · 409 in progress · 422 provider refused (safe error strings) · 502 provider unusable (incl. our 401/403) · 503 throttled/timeout · 202 outcome unknown (claim kept). |
| Response shape | plans: `handle, name, description, priceInCents, price, interval, intervalUnit` + list-level `truncated`; subscription: `subscriptionId, planHandle, planName, priceInCents, price, currency, state, nextBillingDate, created`. `POST` body: `{ "planHandle": "..." }`. |

## 3. Trap notes

- T1 (step 1): the SDK resolves 10.x `System.Text.Json` / `Microsoft.Extensions.*` packages into a net8.0 solution that pins 8.x centrally; a downgrade or binding surprise shows only in a full-solution restore/test, including Web and the test projects. Where the reference sits decides how far it spreads. MUST load `maxio-advanced-billing:dotnet-getting-started`
- T2 (step 2): client lifetime, `HttpClient` ownership and what the DI callback captures. MUST load `maxio-advanced-billing:dotnet-client-initialization`
- T3 (step 2): a blank credential is not a missing one, and a code-set credential versus the SDK's environment fallback behaves differently. MUST load `maxio-advanced-billing:dotnet-authentication`
- T4 (step 2): what `Timeout` actually bounds, and which statuses resend a `POST`. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- T5 (steps 4-6): response envelopes, nullable nested objects, and the method shape per operation. MUST load `maxio-advanced-billing:dotnet-calling-endpoints`
- T6 (steps 4-6): open enums, union error bodies, `required` members and wire names. MUST load `maxio-advanced-billing:dotnet-models`
- T7 (step 5): a create whose connection drops or times out is not a failed create; a cancelled browser request must not decide the write's fate. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- T8 (step 5): a list loop with no independent bound, and a capped result that looks complete. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`
- T9 (step 7): a body that does not match its declared type - a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape - surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`). MUST load `maxio-advanced-billing:dotnet-error-handling`
- T10 (step 7): Case A and Case B operations are mixed in this scope, and some failures are not `ApiException` at all. MUST load `maxio-advanced-billing:dotnet-error-handling`
- T11 (step 8): where the SDK is stubbed, how to fail a connection and how to assert the outgoing request. MUST load `maxio-advanced-billing:dotnet-testing`
- T12 (step 3, application, not SDK): the claim must be refused by the primary key on save. SQL Server surfaces `DbUpdateException`; the EF in-memory provider may surface `ArgumentException` instead; a failed `Added` entity left tracked poisons the next save on that context. Prove the second claim is refused with a test using two separate contexts. MUST load `maxio-advanced-billing:dotnet-configuration-resilience`

## 4. REQUIRED READING (load ALL before implementing)

| Skill | Step it governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-getting-started` | 1 (reference, map) |
| `maxio-advanced-billing:dotnet-client-initialization` | 2 |
| `maxio-advanced-billing:dotnet-authentication` | 2 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | 2, 4, 5 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | 4-6 |
| `maxio-advanced-billing:dotnet-models` | 4-6 |
| `maxio-advanced-billing:dotnet-error-handling` | 5, 7 |
| `maxio-advanced-billing:dotnet-testing` | 8 |

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind section `Maxio` (keys `ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`) from `IConfiguration` only; `ValidateOnStart` in PublicApi refuses to boot when `ApiKey` or `ProductFamilyHandle` is blank/whitespace, when `Subdomain` is blank and `BaseUrl` is blank, or when a set `BaseUrl` is not an absolute http(s) URI. Error names the key, never the value. The two existing PublicApi test hosts get obviously fake placeholder values (with `BaseUrl` pointing nowhere real) so they still boot without reaching Maxio. |
| 2 | Secret sourcing & rotation | Local: .NET user-secrets on PublicApi (loaded from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`; loaded by the host only in `Development`). Production: any `IConfiguration` provider (e.g. `Maxio__ApiKey`). Options are built once at first resolution and captured by the singleton; rotating a key requires a restart (accepted, documented). |
| 3 | Total timeout budget | `o.Timeout` = 10 s per attempt (reads). Reads in one request share a linked `CancellationTokenSource` (request-aborted + 30 s). Each write is a single 20 s attempt with a token NOT linked to request-aborted; settlement re-reads get their own 15 s. Enforced in the single billing gateway. Worst case for subscribe is about 100 s (both writes hang); normal is a few seconds. |
| 4 | Retry decision | Reads: `o.Retry = new RetryOptions { MaxRetries = 2 }`. Writes (`CreateCustomer`, `CreateSubscription`): `new RequestOptions { MaxRetries = 0, Timeout = TimeSpan.FromSeconds(20) }`. |
| 5 | Idempotency & ambiguous writes | No provider key for either create (N3). Customer: reference (provider-unique) + claim; reconcile by `ReadCustomerByReference`. Subscription: claim + stored attempt reference; reconcile by `FindSubscription`. |
| 6 | Observability | Information: plan list count; subscribe outcome with Maxio customer id, subscription id, plan handle, state, attempt GUID. Warning: provider refusal (operation, HTTP status, provider `errors` strings), claim conflict, truncated plan list. Error: unknown outcome, deserialization failure, auth failure (401/403 = our configuration). The typed error bodies read carry no correlation id, so log the app's own `HttpContext.TraceIdentifier` with each entry. No usernames, emails or customer/subscription references in app logs. |
| 7 | Sensitive data | Request bodies carry name and email (no card data is sent). `LogRequestBody` stays `false`; `LoggerFactory` comes from the host's factory through the DI extension (which disables the SDK env-var logging switch). No form bodies in scope. Provider error strings returned to clients only for 422. |
| 8 | Environment selection | Only the `Production` server group is used (`Ebb` untouched). Default: `ServerEnvironment.Us` + `Site` = `Maxio:Subdomain`. `Maxio:BaseUrl`, when set, is assigned verbatim to `Server.Production.Us.BaseUrl` (also how an EU site is targeted). The SDK has no sandbox environment: test traffic stays off live by configuring the sandbox site's subdomain and key. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. Primary key in the app's `CatalogContext`. In-memory runs keep claims only for the process lifetime; provider reads (customer by reference, its subscriptions) cover restarts. |
| 10 | Partial results | Plan list capped at 10 pages of 200; hitting the cap sets `truncated = true` on the plans response. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Unsettled -> claim stays in `Unknown` state, caller gets 202 (never "failed"), the next `POST` for that plan settles it. |
| 12 | Missing local records | No read depends on local rows: my-subscriptions looks the customer up at Maxio by the derived reference (404 -> empty list) and lists from Maxio. A missing claim row never blocks: subscribe checks Maxio first. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` billing-claim table, key `customer:<username>` | primary key on insert (`SaveChangesAsync`) | `catch` of the store's duplicate exception in the claim-store insert; then re-read by reference (found -> use it, else 409) | TBD |
| `CreateSubscription` | same table, key `subscription:<username>:<planHandle>` | primary key on insert | same claim-store `catch`; then the "Rejected claim" row above | TBD |

Each row: claim -> SDK call -> record the result. A definite refusal (422 or other 4xx except 408/425/429, or a `ResponseDeserializationException` with such a status) releases the claim. Timeouts, connection failures, 408/425/429/5xx and unreadable 2xx bodies do NOT release it until reconciled.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop on a short page) | 10 pages | `truncated` boolean on the plan-list result and on the `GET /api/subscription-plans` response | TBD |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | customer reference `eshop:<username>` | TBD | TBD |
| `CreateSubscription` | `Subscriptions.FindSubscription`; on 404 also `Customers.ListCustomerSubscriptions` (match plan handle) before declaring unknown | stored subscription reference | TBD | TBD |

## 6. Assumptions & Blockers

Blockers: none.

Assumptions (headless run: decided, not asked):

1. `POST /api/subscriptions` requires `planHandle`. No plan handle is hard-coded or defaulted, because the same build must run against a different catalog and the mandated `Maxio:` keys include no default plan. "Pro is the default target" is read as the plan used for verification.
2. One live subscription per user per plan. Subscribing to a different plan creates a second subscription; plan change, cancel, usage reporting and the metered `api-call` component are out of scope.
3. The customer is keyed on the username (not the Identity `Id`) so it survives in-memory restarts; a username rename would create a new Maxio customer.
4. Any authenticated user may use the three endpoints (no role restriction).
5. `MAXIO_ENVIRONMENT` is not bound: the task's mandated key list has no environment key. The build targets the US host unless `Maxio:BaseUrl` is set; an EU-hosted site must set `Maxio:BaseUrl`. The implementer should check the variable does not indicate EU hosting.
6. `payment_collection_method = remittance` (note N1, UNVERIFIED) and the `handle:` family lookup (note N2, UNVERIFIED) need confirmation by live verification.
7. The SDK is a local-path project reference into this plugin's install directory: the Dockerfile, CI and other machines cannot build without it. Say so in the final report.
8. With `UseOnlyInMemoryDatabase=true` claims are lost on restart and EF migrations are ignored; the SQL Server migration cannot be exercised on this machine.
