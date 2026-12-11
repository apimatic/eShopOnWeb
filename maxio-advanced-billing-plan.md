# Maxio Advanced Billing plan — eShopOnWeb "Subscribe" flow

SDK source root (plugin-relative): `sdk/dotnet/` (map: `sdk/dotnet/sdk-map.md`, pages `sdk/dotnet/map/operations/`). Business rules: `business-rules/` (ids cited as `rule: <id>`).

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Config + client: bind `Maxio:` section (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validate at startup, register one singleton `MaxioAdvancedBillingClient`. | none |
| 2 | Local store (app's EF store, `CatalogContext`, in-memory, no migrations): two claim/link entities (see DUPLICATE CLAIMS). | none |
| 3 | `GET /api/subscription-plans`: list products of the configured family, return handle/name/price/interval. | `client.ProductFamilies.ListProductsForProductFamily` (paged by hand) |
| 4 | `POST /api/subscriptions` (body: plan handle). Order: validate handle against step-3 listing -> resolve caller (token Name claim -> `UserManager` -> user id + email) -> claim customer row -> ensure Maxio customer (`ReadCustomerByReference`, else `CreateCustomer`) -> record customer id -> claim subscription row -> `CreateSubscription` (customer_id + product_handle + reference) -> record subscription id -> return plan/price/state/next billing date. | `ProductFamilies.ListProductsForProductFamily`, `Customers.ReadCustomerByReference`, `Customers.CreateCustomer`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` (reconcile only) |
| 5 | `GET /api/my-subscriptions`: read caller's mapped rows from the EF store, `ReadSubscription` per stored subscription id, return plan/price/state/next billing date. | `Subscriptions.ReadSubscription` |

Not used: component `api-call` (metered; no subscribe-time call needed — a subscription without `components` is accepted per map; usage reporting is out of scope), `ListProductFamilies`, `ReadProductFamily`, coupons, payment profiles (plans need no payment method; see Assumptions).

## 2. CONTRACT SHEET

Signatures are generated code, verbatim: each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.

Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Common tail of every signature: `, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default` (parameter shape per map; `RequestOptions` namespace to be confirmed from `src/MaxioAdvancedBilling/Core/` when first used - UNVERIFIED namespace only, the call itself passes nothing). Controller properties hang off `MaxioAdvancedBilling.MaxioAdvancedBillingClient`.

### Per-operation rows

| Controller property · signature | Request record + members | Body model + fields | Response envelope + fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>> ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, ...)` | `ListProductsForProductFamilyRequest`: `ProductFamilyId: string, REQUIRED` (id or `"handle:" + handle`), `Page: int` (default 1, min 1), `PerPage: int` (default 20, max 200), `IncludeArchived: bool?` (leave unset = archived excluded), others optional/unused (`DateField`, `Filter`, dates, `Include`) | none | `ProductResponse.Product` (required, `MaxioAdvancedBilling.Models.Product`). Read: `Product.Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?` (`Handle (handle): string?`), `TrialInterval`, `InitialChargeInCents` (to assert no trial/setup), `RequireCreditCard (require_credit_card): bool?` | Case A: `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString(out string? value)` [404]; `TryGetRawError(out RawError?)` [fallback]; payload `string` | Map: none (returns a plain list, not a `Pageable`). Page/PerPage exist on the record: walk pages by hand (see PAGED READS) | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/ProductResponse.cs`; `Models/Product.cs`; `Models/ProductFamily.cs` |
| `client.Customers` · `Task<MaxioAdvancedBilling.Models.CustomerResponse> ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, ...)` | `ReadCustomerByReferenceRequest`: `Reference: string, REQUIRED` (wire `reference`, query) | none | `CustomerResponse.Customer` (required, `MaxioAdvancedBilling.Models.Customer`): `Id (id): int?`, `Reference (reference): string?`, `Email (email): string?` | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`; `.Error.StatusCode` (404 = not found, expected path), `ReadAsString()`; this is the "does it exist" probe — 404 is a normal outcome, not a failure. Whether a missing reference answers 404: UNVERIFIED (map lists no 404 accessor; treat any `ApiException<RawError>` with `StatusCode == NotFound` as "absent", any other status as failure) | none | `map/operations/Customers.md`; `Requests/Customers/ReadCustomerByReferenceRequest.cs`; `Models/CustomerResponse.cs`; `Models/Customer.cs`; rule: createCustomer.1 |
| `client.Customers` · `Task<MaxioAdvancedBilling.Models.CustomerResponse> CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, ...)` | `CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` (nothing marked required on the record, but the body is the whole call — always set) | `CreateCustomerRequest`: `Customer (customer): CreateCustomer, required`. `CreateCustomer`: `FirstName (first_name): string, required`; `LastName (last_name): string, required`; `Email (email): string, required`; optional used: `Reference (reference): string?` (set = eShop user id: the lookup key), `Organization (organization): string?` (omitted => Maxio sets first+last name, rule createCustomer.14). Left out: address/country/state/vat/tax/locale/cc_emails/parent_id/etc. (rules createCustomer.2/3 only bite if sent) | `CustomerResponse.Customer.Id (id): int?` (read), `.Reference`, `.Email` | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponse1(out MaxioAdvancedBilling.Models.CustomerErrorResponse1?)` [422]; `TryGetRawError` [fallback] | none | `map/operations/Customers.md`; `Requests/Customers/CreateCustomerOperationRequest.cs`; `Models/CreateCustomerRequest.cs`; `Models/CreateCustomer.cs`; `Models/CustomerResponse.cs` |
| `client.Subscriptions` · `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, ...)` | `CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` (always set) | `CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription, required`. `CreateSubscription` (nothing required on the type; the prose-tied fields): `ProductHandle (product_handle): string?` (plan handle; required unless product_id/offer_id, rule createSubscription.8), `CustomerId (customer_id): int?` (identify existing customer; one of customer_id/customer_reference/customer_attributes needed, rule createSubscription.21), `Reference (reference): string?` (subscription reference = our claim key; used for reconciliation via FindSubscription). Left out deliberately: payment profile/credit card/bank attrs (plans need none), `PaymentCollectionMethod` (site-architecture dependent, rules createSubscription.1/6; omit and take site default), `NextBillingAt`/`InitialBillingAt`/`DeferSignup` (would change billing timing, rules .41/.42/.44), components, coupons, `CustomerAttributes` (customer is ensured separately), `ProductPricePointHandle`/`Id` (default price point used) | `SubscriptionResponse.Subscription (subscription): MaxioAdvancedBilling.Models.Subscription?` (nullable). Read: `Id (id): int?`, `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?`, `NextAssessmentAt (next_assessment_at): DateTimeOffset?`, `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?`, `Product (product): Product?` (name, handle, `PriceInCents`, `Interval`, `IntervalUnit`; may be null on component-built subs, rule createSubscription.10), `Customer (customer): Customer?`, `Reference (reference): string?`, `ActivatedAt`, `TrialEndedAt` | Case A: `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponse1(out MaxioAdvancedBilling.Models.ErrorListResponse1?)` [422] (`Errors: IReadOnlyList<string>, required`); `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `Models/CreateSubscriptionRequest.cs`; `Models/CreateSubscription.cs`; `Models/SubscriptionResponse.cs`; `Models/Subscription.cs` |
| `client.Subscriptions` · `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, ...)` | `FindSubscriptionRequest`: `Reference: string?` (optional on the record, but it is the whole lookup — always set) | none | same `SubscriptionResponse` fields as above | Case A: `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent(out RawError?)` [404 = no such subscription]; `TryGetRawError` [fallback] | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/FindSubscriptionRequest.cs` |
| `client.Subscriptions` · `Task<MaxioAdvancedBilling.Models.SubscriptionResponse> ReadSubscription(MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest request, ...)` | `ReadSubscriptionRequest`: `SubscriptionId: int, REQUIRED`; `Include: IReadOnlyList<SubscriptionInclude>?` (unused) | none | same `SubscriptionResponse` fields | Case B: `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>` (`StatusCode`, `ReadAsString()`, `ReadAsJson<T>()`) | none | `map/operations/Subscriptions.md`; `Requests/Subscriptions/ReadSubscriptionRequest.cs` |

`ApiException<T>` lives in `MaxioAdvancedBilling.Core.Exceptions`; typed errors in `MaxioAdvancedBilling.Errors`; `RawError` in `MaxioAdvancedBilling.Core.ErrorResponse`; models in `MaxioAdvancedBilling.Models`; enums in `MaxioAdvancedBilling.Models.Enums` (all from `sdk-map.md` namespaces table).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle accepted by `POST /api/subscriptions` must be one the plan listing returned for the configured family (and not archived) | `Subscriptions.CreateSubscription` (`product_handle`) <- `ProductFamilies.ListProductsForProductFamily` (`ProductFamilyId = "handle:" + Maxio:ProductFamilyHandle`) | In the subscribe handler, before the customer claim and before `CreateSubscription`: call the same shared plan-listing member `GET /api/subscription-plans` uses and reject (400/422) any handle not in that set. The listing must also drop any product whose `Product.ProductFamily.Handle` is present and differs from the configured handle. |
| The customer id passed to `CreateSubscription` must be the one this application stored/created for the calling user | `Subscriptions.CreateSubscription` (`customer_id`) <- `Customers.ReadCustomerByReference` / `Customers.CreateCustomer` (id stored in the link row) | Handler reads the id from its own link row after the ensure-customer step; never taken from the request body. |
| `GET /api/my-subscriptions` returns only subscription ids this application recorded for the caller | `Subscriptions.ReadSubscription` <- `Subscriptions.CreateSubscription` (ids stored in the EF row) | Handler iterates the caller's own rows only; caller identity from the token, never a request value. |

### Enums actually needed

| Enum | Members (C# static, wire) | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` (open string enum) | `Pending`(pending) `FailedToCreate`(failed_to_create) `Trialing`(trialing) `Assessing`(assessing) `Active`(active) `SoftFailure`(soft_failure) `PastDue`(past_due) `Suspended`(suspended) `Canceled`(canceled) `Expired`(expired) `Paused`(paused) `Unpaid`(unpaid) `TrialEnded`(trial_ended) `OnHold`(on_hold) `AwaitingSignup`(awaiting_signup). Unknown values are legal on read: surface the raw value, do not throw. | `Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | members not read; read the declaring file when mapping interval to text (`Models/Enums/IntervalUnit.cs`). | `Models/Product.cs` (type name) |

### Client construction / auth / server facts

- Client: `new MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)` (only ctor) or DI `services.AddMaxioAdvancedBillingClient(options => ...)` (map: sdk-map.md "Getting a client"). Options: `BasicAuth` (`MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username, Password }`), `Environment` (`MaxioAdvancedBilling.Servers.ServerEnvironment`, default `Us`), `Server`, `Retry`, `Timeout` (per attempt), `Logging`, `Hooks`.
- Auth: HTTP Basic; Username = Maxio API key (`Maxio:ApiKey`), Password = `x`. A credential option left null is read from `MAXIO_ADVANCED_BILLING_BASIC_AUTH_USERNAME/PASSWORD` at construction; set in code from `Maxio:ApiKey` so the app's own key wins. Missing credential => `AuthSchemeException` at first call (see Production Readiness #1).
- Server group touched: `Production` only (all five operations; no `Server group` bullet differs). Base URL template `https://{site}.chargify.com` (Us) / `https://{site}.ebilling.maxio.com` (Eu). Derivation from `Maxio:Subdomain`: `options.Server.Production.Us.Site = Maxio:Subdomain`. Override from `Maxio:BaseUrl`: set `options.Server.Production.Us.BaseUrl = Maxio:BaseUrl` verbatim (template substitutes `{site}` only if present in the string; a URL without `{site}` is used as is). Source: `Servers/ProductionOptions.cs`. `Ebb` group not touched.
- Base-URL/site rules: rule every-request.9 (EU host differs); `Environment` stays `Us` unless the user later says otherwise (see Assumptions).

### Trap notes

| Step | Trap | Pointer |
| --- | --- | --- |
| 1 client | Credential on options vs environment precedence and what happens when the key is blank (checks presence, not content). | MUST load maxio:dotnet-authentication |
| 1 client | How the client, `HttpClient` and options are owned/registered; what lifetime captures the options. | MUST load maxio:dotnet-client-initialization |
| 3,4 calls | Shape of request records vs bodies, envelope unwrapping, cancellation argument order. | MUST load maxio:dotnet-calling-endpoints |
| 3,4 models | Optional vs required members, open enums, extension data on request bodies. | MUST load maxio:dotnet-models |
| 4 create* | Which verbs the SDK may resend on failure, and what "timeout" actually covers on a POST. | MUST load maxio:dotnet-configuration-resilience |
| 3,4,5 catch | Which exception types reach a catch around each call, and the Case A/B accessor mechanics; 404 on a probe call. | MUST load maxio:dotnet-error-handling |
| tests | How to stub the HTTP seam and fail the connection after the server may have acted. | MUST load maxio:dotnet-testing |
| 3 paging | `ListProductsForProductFamily` returns a plain list capped by `PerPage` (max 200), so a single call can silently truncate. | MUST load maxio:dotnet-configuration-resilience |

### REQUIRED READING (load all before implementing)

- `maxio:dotnet-error-handling` · every try/catch (steps 3, 4, 5)
- `maxio:dotnet-authentication` · step 1
- `maxio:dotnet-client-initialization` · step 1
- `maxio:dotnet-calling-endpoints` · steps 3-5
- `maxio:dotnet-models` · steps 3-5
- `maxio:dotnet-configuration-resilience` · steps 1, 3, 4
- `maxio:dotnet-testing` · tests

Hazard row (verbatim): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 3. Repo conventions (read-only survey; pattern + exemplar)

| Pattern | Exemplar to imitate |
| --- | --- |
| MinimalApi.Endpoint endpoint: class `XEndpoint : IEndpoint<IResult, TRequest, deps...>`, `AddRoute` maps `app.MapGet/MapPost("api/...")` with `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, `.Produces<TResponse>().WithTags("...")`; `HandleAsync` returns `Results.*`; one folder per feature `XxxEndpoints/`, request/response files `Endpoint.Request.cs`/`Endpoint.Response.cs`, response derives `BaseResponse(correlationId)`; auto-discovered by `AddEndpoints()`/`MapEndpoints()` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (+ its `.CreateCatalogItemResponse.cs`) |
| Errors: throw -> `ExceptionMiddleware` (DuplicateException => 409, everything else => 500 with message). New endpoints return explicit `Results.*` for 400/404/409/502 so Maxio errors are not leaked as 500s | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| JWT identity: token carries only `ClaimTypes.Name` (user name) and `ClaimTypes.Role`; no user-id or email claim | `src/Infrastructure/Identity/IdentityTokenClaimService.cs`. Resolve id/email via `UserManager<ApplicationUser>.FindByNameAsync(User.Identity.Name)` (registered in `src/PublicApi/Program.cs`; in-memory Identity DB) |
| EF entity + config: entity in `ApplicationCore/Entities/...`, `IEntityTypeConfiguration<T>` in `Infrastructure/Data/Config/` picked up by `ApplyConfigurationsFromAssembly`; `DbSet` on `CatalogContext`; in-memory chosen by `UseOnlyInMemoryDatabase` in `Infrastructure/Dependencies.cs`; no migrations touched | `src/Infrastructure/Data/Config/BasketConfiguration.cs`, `src/Infrastructure/Data/CatalogContext.cs` |
| DI/config wiring in `Program.cs`; `builder.Configuration.AddEnvironmentVariables()`; user-secrets id `390e79b4-98af-405c-a890-b0a339e00ea4` already in `src/PublicApi/PublicApi.csproj` | `src/PublicApi/Program.cs` |
| SDK is referenced as a `ProjectReference` to the plugin copy (never copied into repo) from the project that calls Maxio | per dotnet-getting-started "Install" |

## 4. DUPLICATE CLAIMS

Order for each row: claim -> SDK call -> record result. Claims live in `CatalogContext` (the app's EF store). Entities: `MaxioCustomerLink` (PK `UserId`) and `MaxioSubscriptionLink` (composite PK `UserId` + `PlanHandle`, column `Status` Pending/Active, nullable `MaxioSubscriptionId`, `Reference`). The in-memory provider enforces primary keys.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `Customers.CreateCustomer` | `MaxioCustomerLink` row (PK = eShop user id, `Status=Pending`, no Maxio id yet), `SaveChanges` before `ReadCustomerByReference`/`CreateCustomer` | Primary-key violation on inserting the same `UserId` | `TryClaimAsync` catches `DbUpdateException`/`InvalidOperationException`/`ArgumentException` (the in-memory provider raised a raw `ArgumentException` for a duplicate key — found live); loser re-reads the row: Active => reuse its customer id; Pending => probe by reference, else 409 | `SubscriptionService.TryClaimAsync` (claim, in `EnsureCustomerAsync`) then `_client.Customers.CreateCustomer` |
| `Subscriptions.CreateSubscription` | `MaxioSubscriptionLink` row (PK = `UserId`+`PlanHandle`, `Status=Pending`, `Reference` = deterministic key built from both), `SaveChanges` before `CreateSubscription` | Primary-key violation on the same (`UserId`,`PlanHandle`) | same `TryClaimAsync` catch; loser re-reads: Active => return the stored subscription (idempotent 200); Pending => reconcile by reference else 409. Claim is deleted by `ReleaseSubscriptionClaimAsync` when the provider definitely refuses; kept Pending on an unreconcilable ambiguous failure | `SubscriptionService.TryClaimAsync` (claim, in `EnsureSubscriptionAsync`) then `_client.Subscriptions.CreateSubscription` |

(A provider `uniqueness_token` — rule every-request.33 — is not a member of `CreateSubscriptionRequest`/`CreateCustomerRequest` in the SDK source read, so it is not used; `Reference` on the subscription is what reconciliation searches by. The SDK-injected `Idempotency-Key` header is not a key.)

## 5. PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (plan listing, also the invariant check) | `PerPage` max 200 per call; hand-rolled loop stops on an empty/short page or at a configured max page count | Plans response carries a `Truncated: bool` field set true when the page ceiling is hit while the last page was still full; the subscribe-side invariant check fails closed (rejects) if the listing is truncated and the handle is not found | `SubscriptionService.ReadPlansAsync` (sets `PlanListing.Truncated`) |

(Rule: a page past the end returns an empty list — stop on empty — `listProductsForProductFamily` rule `listWebhooks.5` family.)

## 6. UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `Subscriptions.CreateSubscription` | `Subscriptions.FindSubscription` (404 via `TryGetNoContent` = not created) | `Reference` stored in the claim row and sent as `subscription.reference` | `SubscriptionService.EnsureSubscriptionAsync` `catch (Exception ex) when (IsUnknownOutcome(ex))` -> `FindByReferenceAsync` | NOT WRITTEN: no HTTP-stub test exists for this path; only verified live happy path and by code reading |
| `Customers.CreateCustomer` | `Customers.ReadCustomerByReference` | `Reference` = eShop user id | `SubscriptionService.EnsureCustomerAsync` inner `catch (Exception ex) when (IsUnknownOutcome(ex))` -> `FindCustomerAsync` | NOT WRITTEN (no stub test) |

## 7. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Credentials come from `IConfiguration` (`Maxio:ApiKey`, user-secrets), not the SDK's own env vars; set `options.BasicAuth` in code. Host startup validates `Maxio:ApiKey`, `Maxio:Subdomain` (unless `Maxio:BaseUrl` set) and `Maxio:ProductFamilyHandle` with `IsNullOrWhiteSpace` checks (each part: username and subdomain/handle) and refuses to start (`ValidateOnStart`/explicit throw). |
| 2 | Secret sourcing & rotation | Key from `Maxio:ApiKey` in .NET user-secrets (loaded from env `MAXIO_API_KEY`); DI builds options once when the singleton client is first resolved, so rotation needs a process restart. Decision: no restart-free rotation (`MaxioServiceCollectionExtensions.AddMaxioBilling` builds options once in the singleton). |
| 3 | Total timeout budget | `HttpClient.Timeout = Infinite` and `options.Timeout` is per attempt; POSTs are not retried by default, so the subscribe budget = a bounded sum of (customer probe + customer create + subscription create + reconcile) each <= `options.Timeout` (set 30 s => worst case ~120 s), enforced additionally by linking the request `CancellationToken` with a 60 s `CancelAfter` in the handler. Exact semantics: dotnet-configuration-resilience. |
| 4 | Write-retry ownership | Default `IdempotentMethods` = GET/HEAD/PUT/DELETE/OPTIONS, so `CreateCustomer` and `CreateSubscription` (POST) are not resent by the SDK; the application owns their retry via the claim + reconciliation rows above. Reads (`ReadCustomerByReference`, `List...`, `ReadSubscription`, `FindSubscription`) may be resent by the SDK (default `MaxRetries` 3). |
| 5 | Idempotency & ambiguous writes | No real caller-supplied key exists on either write's request record (`uniqueness_token` not on the SDK records). Key = the app's EF claim row; ambiguous outcome reconciles by `Reference` (subscription) / `Reference` (customer) per UNKNOWN OUTCOMES. |
| 6 | Observability | `ILogger`: Information on claim/created/reconciled with user id, plan handle, Maxio ids; Warning on 4xx from Maxio with status + body error list; Error on 5xx/connection failures. Maxio correlation: log the `ApiException` status and `RawError.ReadAsString()`/`ErrorListResponse1.Errors`; no correlation-id field is named in the map (UNVERIFIED whether a response header carries one; capture via a hook if needed). |
| 7 | Sensitive data | Request carries customer name/email (personal data) and the API key. `LogRequestBody` off, `options.Logging.LoggerFactory` set explicitly from DI (so `MAXIO_ADVANCED_BILLING_LOG=trace` cannot force body logging); never log the key; email logged only at Debug if at all. No form-body keys in scope. |
| 8 | Environment selection | Server group touched: `Production` only (Us `https://{site}.chargify.com`, Eu `https://{site}.ebilling.maxio.com`). Deployment sets `Maxio:Subdomain` (cp-exp-1 sandbox site) and optionally `Maxio:BaseUrl` (verbatim override of the Us base address). The SDK declares no sandbox environment: test traffic is kept off a live site by pointing `Maxio:Subdomain` at a sandbox site; `Ebb` untouched. |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS (two rows). |
| 10 | Partial results | See PAGED READS: `Truncated` on the plans response; subscribe fails closed. |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES: settle in the failing write's own catch via `FindSubscription` / `ReadCustomerByReference` by reference before returning. |

## 8. Assumptions & Blockers

- Assumption: caller identity = `ClaimTypes.Name` from the JWT (the only identity claim the token service writes), resolved to the Identity user id/email through `UserManager`. The eShop user id (not the name) is the Maxio customer `reference` and the claim key.
- Assumption (needs your confirmation): "default subscribe target `eshop-pro`" cannot be hard-coded and the config has only the four exact keys, so `POST /api/subscriptions` takes the plan handle in its body and returns 400 when omitted. If a default is wanted, it must be supplied by the caller or by a fifth config key — which the task forbids.
- Assumption: `MAXIO_ENVIRONMENT` has no mapped `Maxio:` key among the four exact ones; it is loaded into user-secrets only if the provisioning maps it to `Maxio:BaseUrl` (when it is a URL). Otherwise `Maxio:BaseUrl` is left unset and the host derives `https://{Subdomain}.chargify.com`. `ServerEnvironment.Us` is used.
- Assumption: first/last name are not stored on the eShop identity user; customer `first_name`/`last_name` (required) are derived from the e-mail local part (decided: `SubscriptionService.SplitName`); `organization` is left to Maxio's default.
- Assumption: sandbox plans need no payment method (stated by the task); `PaymentCollectionMethod` is not sent. If the site architecture rejects that (rules createSubscription.1/.6, loud) or a payment method is demanded (rule createSubscription.19), the first live call will show it — UNVERIFIED.
- Assumption: one subscription per (user, plan) via the composite claim key; subscribing the same user to a different plan is allowed (decided: composite key in `MaxioSubscriptionLinkConfiguration`). A canceled subscription is not re-subscribable through this flow in this version.
- Assumption: `ReadCustomerByReference` answers 404 for a missing reference; the map gives it as Case B with no accessor, so absence is detected by `RawError.StatusCode == NotFound` — UNVERIFIED.
- Assumption: which exception the EF in-memory provider raises on a duplicate PK across scopes (`DbUpdateException` vs `InvalidOperationException`) — verified at implementation with a concurrency test, not in the map.
- Assumption: `MaxioAdvancedBilling.Core.RequestOptions` namespace not confirmed (calls pass no request options).
- Blockers: none. Persisted mapping survives only a run (in-memory EF), as the task states; after a restart `GET /api/my-subscriptions` is empty for existing Maxio subscriptions (accepted by the task).

## 9. Implementation deviations (settled)

- `payment_collection_method` is sent as `remittance` (`SubscriptionService.EnsureSubscriptionAsync`): without it the live site refused the $299 plan with "No payment method was on file" (rule createSubscription.19). Remittance is valid on Relationship Invoicing sites; verified live on `cp-exp-1`.
- After winning the claim, `FindByReferenceAsync` adopts an existing Maxio subscription for the reference (restart safety).
- Subscribe with no `planHandle` returns 400 (no hard-coded default plan; the config has only the four keys).
