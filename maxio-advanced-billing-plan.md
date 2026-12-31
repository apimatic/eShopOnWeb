# Maxio Advanced Billing plan — subscriptions on `src/PublicApi`

SDK paths below are relative to the SDK root, `sdk/dotnet/` inside the maxio-advanced-billing plugin. `SRC/` = `src/MaxioAdvancedBilling/`. Repo paths are relative to the repository root. The code exists; member names of ours are the ones in it.

## 1. Scope & sequence

| # | Step | Operations |
| --- | --- | --- |
| 1 | `global.json` → `rollForward: latestMajor` (the SDK project needs the C# 14 compiler). Add the SDK `<ProjectReference>` to `src/Infrastructure`. | — |
| 2 | `MaxioSettings` (`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`), validated at start; client registration in a **new** Infrastructure extension method called only from `src/PublicApi/Program.cs`. Not in `src/Infrastructure/Dependencies.cs`, which is the shared registration, so the Web host never needs Maxio settings. | — |
| 3 | Claim entity (ApplicationCore) + EF configuration + `CatalogContext` DbSet + SQL Server migration + claim store (Infrastructure). | — |
| 4 | `ISubscriptionBillingService` + plain DTOs in ApplicationCore; SDK-touching implementation and the single exception ladder in Infrastructure. | all below |
| 5 | `GET /api/subscription-plans` | `ListProductsForProductFamily` (paged loop), `ReadSite` (currency; optional data) |
| 6 | `POST /api/subscriptions`, in this order: resolve user → check the plan handle against the plan list → ensure customer → look for a subscription the shopper already holds → claim → create → record | `ListProductsForProductFamily` → `ReadCustomerByReference` → (`CreateCustomer`) → `ListCustomerSubscriptions` → `CreateSubscription`; `FindSubscription` to settle |
| 7 | `GET /api/my-subscriptions` | `ReadCustomerByReference` → `ListCustomerSubscriptions` |
| 8 | Hosted sweep (`BackgroundService` in PublicApi, once a minute, own DI scope) that settles in-progress/unknown claims past their grace period. | `ReadCustomerByReference`, `FindSubscription` |
| 9 | `src/PublicApi/Middleware/ExceptionMiddleware.cs`: a branch for our billing exception (status + caller-safe message), before the generic 500 branch, which writes `exception.Message` to the wire. | — |
| 10 | Tests (stub handler, no live traffic), then a live sandbox run. | — |

Repo exemplars: write endpoint `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`; list endpoint `src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs`; EF config `src/Infrastructure/Data/Config/CatalogBrandConfiguration.cs`; test host `tests/PublicApiIntegrationTests/ProgramTest.cs`.

All three endpoints: `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, no role. The caller is `ClaimTypes.Name` from the token; no customer id, email or reference is ever accepted from the request.

## 2. CONTRACT SHEET

> **Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.**
>
> **Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type — never from where a neighbouring type sits.**

Common to every row: trailing parameters are `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`; server group `Production`; credential `options.BasicAuth`; an `…AsResult` sibling exists.

| Controller · signature | Request record (members) | Body model (fields) | Response envelope → fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies` · `Task<IReadOnlyList<ProductResponse>> ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` · GET `/product_families/{product_family_id}/products.json` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string`, **required** — "either the id or its handle prefixed with `handle:`", so send `"handle:" + Maxio:ProductFamilyHandle`; `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` (leave unset). Left out: `DateField`, `Filter`, the four start/end members, `Include` | — | list of `MaxioAdvancedBilling.Models.ProductResponse`, each `.Product` (`product`, required) → `Product` fields below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404]; `TryGetRawError` [other] | Manual `Page`/`PerPage`; no SDK pager | `map/operations/ProductFamilies.md`; `SRC/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `SRC/Models/Product.cs` |
| `client.Sites` · `Task<SiteResponse> ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` · GET `/site.json` | none | — | `MaxioAdvancedBilling.Models.SiteResponse.Site` (`site`, required) → `Currency (currency): string?`; also `DefaultPaymentCollectionMethod (default_payment_collection_method): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`, `Test (test): bool?` | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`; `SRC/Models/Site.cs` |
| `client.Customers` · `Task<CustomerResponse> ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` · GET `/customers/lookup.json` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string`, **required** | — | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` (`customer`, required) → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>`; "no such customer" is not separately declared, see UNVERIFIED-1 | none ("returns a single match") | `map/operations/Customers.md`; `SRC/Api/Customers.cs`; `SRC/Models/Customer.cs` |
| `client.Customers` · `Task<CustomerResponse> CreateCustomer(CreateCustomerOperationRequest request, …)` · POST `/customers.json` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` | `MaxioAdvancedBilling.Models.CreateCustomerRequest`: `Customer (customer): CreateCustomer`, **required**. `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName (first_name): string` **required**; `LastName (last_name): string` **required**; `Email (email): string` **required**; `Reference (reference): string?` — always send ("must be unique… you can only create one customer for a given reference value"). Everything else left out | as `ReadCustomerByReference` | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422]; `TryGetRawError` [other]. Payload `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?`, a union: `TryGetCustomerError(out MaxioAdvancedBilling.Models.CustomerError?)` (`.Customer: string?`), `TryGetListOfString(out IReadOnlyList<string>?)`, `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `SRC/Models/CreateCustomer.cs`; `SRC/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers` · `Task<IReadOnlyList<SubscriptionResponse>> ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` · GET `/customers/{customer_id}/subscriptions.json` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int`, **required** | — | list of `MaxioAdvancedBilling.Models.SubscriptionResponse`, each `.Subscription` (`subscription`, **nullable**) → `Subscription` fields below | **B** `ApiException<RawError>` | none — no page members on the record; documented as "lists all subscriptions that belong to a customer" | `map/operations/Customers.md`; `SRC/Models/SubscriptionResponse.cs` |
| `client.Subscriptions` · `Task<SubscriptionResponse> CreateSubscription(CreateSubscriptionOperationRequest request, …)` · POST `/subscriptions.json` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription`, **required**. `MaxioAdvancedBilling.Models.CreateSubscription` marks nothing required; the docs require a product (`product_handle` or `product_id`) and a customer (`customer_id`, `customer_reference` or `customer_attributes`). Send `ProductHandle (product_handle): string?`, `CustomerId (customer_id): int?`, `Reference (reference): string?` ("the reference value (provided by your app) for the subscription itself"). Doc-named fields left out: `ProductId`, `ProductPricePointHandle/Id` (default price point applies), `CustomerReference`, `CustomerAttributes`, every payment-profile/card/bank member, `NextBillingAt`, `InitialBillingAt`, `Currency`, (`PaymentCollectionMethod (payment_collection_method)` **is** sent, see UNVERIFIED-3) | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` (**nullable**) → fields below | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] → `Errors (errors): IReadOnlyList<string>` **required**; `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`; `SRC/Api/Subscriptions.cs` remarks; `SRC/Models/CreateSubscription.cs` |
| `client.Subscriptions` · `Task<SubscriptionResponse> FindSubscription(FindSubscriptionRequest request, …)` · GET `/subscriptions/lookup.json` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (nullable in the SDK; ours is never blank) | — | as `CreateSubscription` | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404]; `TryGetRawError` [other] | none | `map/operations/Subscriptions.md`; `SRC/Errors/FindSubscriptionError.cs` |

**Fields read off the shared models** (all nullable)

| Model | Fields | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Id (id): int?` · `Name (name): string?` · `Handle (handle): string?` · `Description (description): string?` · `PriceInCents (price_in_cents): long?` "integer cents" · `Interval (interval): int?` · `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?` · `TrialInterval (trial_interval): int?` · `TrialIntervalUnit (trial_interval_unit): IntervalUnit?` · `TrialPriceInCents (trial_price_in_cents): long?` · `InitialChargeInCents (initial_charge_in_cents): long?` · `RequireCreditCard (require_credit_card): bool?` · `ArchivedAt (archived_at): DateTimeOffset?` (non-null = archived). **There is no currency on a product** — hence `ReadSite`. | `SRC/Models/Product.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id (id): int?` · `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?` · `Reference (reference): string?` · `Product (product): Product?` (null for a subscription without a product) · `ProductPriceInCents (product_price_in_cents): long?` "recurring amount… currently subscribed", may differ from the product's price today · `Currency (currency): string?` · `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` "when the next regularly scheduled attempted charge will occur" · `NextAssessmentAt (next_assessment_at): DateTimeOffset?` "when capture of payment will be tried or retried" · `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` · `CreatedAt (created_at): DateTimeOffset?` · `Customer (customer): Customer?` | `SRC/Models/Subscription.cs` |

**Enums** (classes, not C# enums; `.Value` is the wire string)

| Type | Members = wire | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending`=`pending`, `FailedToCreate`=`failed_to_create`, `Trialing`=`trialing`, `Assessing`=`assessing`, `Active`=`active`, `SoftFailure`=`soft_failure`, `PastDue`=`past_due`, `Suspended`=`suspended`, `Canceled`=`canceled`, `Expired`=`expired`, `Paused`=`paused`, `Unpaid`=`unpaid`, `TrialEnded`=`trial_ended`, `OnHold`=`on_hold`, `AwaitingSignup`=`awaiting_signup` | `SRC/Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day`=`day`, `Month`=`month` | `SRC/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` (only if UNVERIFIED-3 triggers) | `Automatic`=`automatic`, `Remittance`=`remittance`, `Prepaid`=`prepaid`, `Invoice`=`invoice`. Legacy sites accept `invoice`/`automatic`; Relationship Invoicing sites accept `remittance`/`automatic`/`prepaid` | `SRC/Models/Enums/CollectionMethod.cs` |

**Client, auth, server**

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>)` → `IHttpClientBuilder`; registers a singleton `MaxioAdvancedBilling.MaxioAdvancedBillingClient`; the HttpClient name is the constant `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | `SRC/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = Maxio:ApiKey, Password = "x" }` — the password is the documented literal `x`, not a secret | `sdk-map.md` *Servers & auth* |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default); the other member is `Eu` | `SRC/Servers/ServerEnvironment.cs` |
| Host from subdomain | `options.Server.Production.Us.Site = Maxio:Subdomain` → `https://{site}.chargify.com`. ⚠ The SDK's own default for `Site` is the literal `"subdomain"`: an unset value calls a stranger's host with our key | `SRC/Servers/ProductionOptions.cs` |
| Verbatim override | `options.Server.Production.Us.BaseUrl = Maxio:BaseUrl`, on the environment selected above. The SDK substitutes only a literal `{site}`, trims trailing `/`, then appends `/` + route; a path prefix in the URL is kept | `SRC/Core/Models/UrlTemplate.cs`, `SRC/Core/UriFactory.cs` |
| Second server group | `Ebb` (events ingestion): no operation in scope uses it; leave it alone | `sdk-map.md` |
| Per-call options | `MaxioAdvancedBilling.Core.RequestOptions { Timeout, MaxRetries, Headers, Hooks, LogLevel }` | `SRC/Core/RequestOptions.cs` |
| Exceptions | `ApiException<T>`, `ApiException`, `ResponseDeserializationException`, `SdkConnectionException`, `SdkTimeoutException`, `AuthSchemeException`, `SdkException` in `MaxioAdvancedBilling.Core.Exceptions`; `RawError` in `MaxioAdvancedBilling.Core.ErrorResponse`; typed errors in `MaxioAdvancedBilling.Errors` | `sdk-map.md` *Error-handling model* |
| Build | The SDK targets `net10.0;netstandard2.0`, so our net8.0 projects consume `netstandard2.0`. Checked in a throwaway copy: PublicApi builds with no `NU1605`, its tests pass on it; it brings `System.Text.Json` and `Microsoft.Extensions.*` 10.x into the output | `SRC/MaxioAdvancedBilling.csproj` |

**UNVERIFIED — directives, not open questions**

| # | Fact only live traffic settles | Directive |
| --- | --- | --- |
| 1 | The status `ReadCustomerByReference` returns for an unknown reference (the operation declares none; `FindSubscription`'s sibling lookup declares 404) | Treat **only** `StatusCode == 404` as "no customer". Any other status, a null body, or an unreadable body is an error, never an absence — an absence here triggers a create. **Live: it is a 404.** |
| 2 | Whether Maxio rejects a second subscription with a `reference` already in use. Uniqueness is documented for customers, not for subscriptions | Never rely on it. Our claim is the guard; the reference is for looking up. On any `422` from `CreateSubscription`, call `FindSubscription` with our reference before reporting a refusal. |
| 3 | Whether omitting `payment_collection_method` is accepted for a customer with no card on the target site | Omit it: the task states these plans need no payment method, and hard-coding a method breaks one of the two invoicing architectures. If the live run answers `422` about payment, choose from `ReadSite`: `RelationshipInvoicingEnabled == true` → `CollectionMethod.Remittance`, otherwise `CollectionMethod.Invoice`. **Live: omitting it is refused with 422 ("No payment method was on file…"); the directive is implemented in `MaxioGateway.CreateSubscriptionAsync`. Site unreadable → `Remittance`, the current architecture.** |
| 4 | Whether the 404 body of `ListProductsForProductFamily` really is a JSON string, as its typed error declares | Classify on `ex.StatusCode`, in both the typed catch and the `ResponseDeserializationException` catch. A 404 means `Maxio:ProductFamilyHandle` does not exist on this site: a server-side configuration fault (502, logged as Error), not "no plans" and not the caller's 404. |
| 5 | `next_assessment_at` for ended states | Next billing date = `NextAssessmentAt ?? CurrentPeriodEndsAt`, but `null` whenever the state is `canceled`, `expired`, `failed_to_create` or `trial_ended`. |
| 6 | Whether lookups return the record we asked for | After `ReadCustomerByReference` / `FindSubscription`, require a non-null `Id` and `Reference` equal to ours; otherwise fail as a provider error. |
| 7 | Found live: while Maxio works on a create, the subscription is listed as `pending`, and it disappears again if the create is refused | `pending` is neither held nor absent. Wait for it to settle (`MaxioSubscriptionBillingService.ListSettledAsync`); a lookup that returns it is an unsettled outcome (`MaxioGateway.FindSubscriptionAsync`). |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be the `Handle` of a non-archived product returned for the configured family. A handle that exists elsewhere on the site is refused. | `CreateSubscription` ← `ListProductsForProductFamily` | `MaxioSubscriptionBillingService.SubscribeAsync`, through the same plan-loading member the list endpoint uses, before any claim or write (the customer *lookup* runs beside it). Exact ordinal match; the handle sent to Maxio is the one from the list. If the list was cut short and the handle is not in it, answer 503, not "unknown plan". |
| The customer id used to list or create subscriptions must be the one Maxio holds for the token's user. Callers cannot supply it. | `ListCustomerSubscriptions`, `CreateSubscription` ← `ReadCustomerByReference` / `CreateCustomer` | `MaxioSubscriptionBillingService`, the customer-resolving member; endpoints pass only the authenticated user name. |

### Application identifiers derived for these calls

| Value | Derivation | Why |
| --- | --- | --- |
| Customer `Reference` | `eshop-` + first 32 hex chars of SHA-256 over the **normalized** user name (`ApplicationUser.NormalizedUserName`) | The user id is regenerated on every in-memory restart; the user name is not. ⚠ `src/Infrastructure/Identity/IdentityTokenClaimService.cs` puts the name into the token exactly as typed at login while lookup is case-insensitive, so an un-normalized name gives one shopper two customers. Hashing keeps the email out of references and logs. |
| Subscription `Reference` | `eshop-sub-` + first 32 hex of SHA-256 over customer reference + plan handle + id of the shopper's most recent *ended* subscription to that plan (`0` if none) | Two clicks compute the same value; re-subscribing after a cancellation gets a new one. |
| Claim key | SHA-256 hex (64 chars) over site (`Maxio:BaseUrl` or, if unset, `Maxio:Subdomain`) + kind (`customer`/`subscription`) + reference | One database pointed at another Maxio site does not meet the old site's claims; the length fits an SQL Server key. |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 1 | The SDK's operations and `AddMaxio…` are generated with C# 14 features while our projects compile as C# 12: static extension members such as `ServerEnvironment.Default()` are not available to us, though instance extension methods are. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | The registered client is a process-long singleton over one HttpClient; a provider failover can leave it calling a dead address. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | An absent or half-set credential surfaces at a different moment, and as a different exception, than a rejected one. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 2 | What `Timeout` bounds, how it multiplies with retries, and what is left unbounded: the defaults can hold a shopper's request for minutes. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Request records, body models and response envelopes are three different layers; reading a field one level too high does not compile, and one envelope here is nullable while the others are not. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5 | The plan list is paged by hand; stopping only when the provider says so, or stopping silently at a cap, are two different defects. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5–7 | A state or interval unit this SDK does not know still arrives; code that treats the enums as closed misreads it. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 6 | Some statuses are re-sent by the SDK even on a POST: one click, two subscriptions. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6 | A dropped connection, a timeout, a 5xx or an unreadable 2xx on either create does not mean nothing happened. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 6 | Cancellation from the caller's token is not an SDK exception; a shopper closing the tab mid-create bypasses a ladder built only on SDK types. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 6 | The 422 body of `CreateCustomer` is a union with an unknown slot; reading one variant loses the message. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 4, 9 | Which exception types reach a catch, which provider statuses are our fault rather than the caller's, and SDK type names and URLs leaking through `ExceptionMiddleware`. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 10 | Reading a captured request body after the call, and proving "sent once" with the wrong kind of failure. **MUST load `maxio-advanced-billing:dotnet-testing`** |

Repo facts that bite (checked in a throwaway copy; `YOUR CALL` does not apply):

- **The two stores refuse a duplicate key differently.** EF in-memory 8.0.2 throws `ArgumentException` on a second insert of the same primary key, not `DbUpdateException`; SQL Server gives `DbUpdateException`. The claim store must catch both, confirm by reading the row under that key, and rethrow if there is none. A failed insert also stays tracked in the scoped `CatalogContext` and is retried by the next save unless the tracker is cleared.
- **A concurrency token is enforced by the in-memory store too**: a stale update or delete throws `DbUpdateConcurrencyException`. Take-over and release of a claim rely on it.
- **Startup validation runs in the existing test hosts** (`tests/PublicApiIntegrationTests`, `tests/FunctionalTests/PublicApi`). Give them obviously fake `Maxio:*` values and a stub primary handler on the named client. On a machine where the environment is `Development` those hosts also load user-secrets, so a test without the stub would call the live sandbox with the real key.
- **`ASPNETCORE_URLS` containing an https address makes 4 existing PublicApi tests fail with 401** (the https redirect drops the bearer header). It is set in this environment; with it unset all 15 pass, with and without the SDK. Run tests with it unset, and call the https port directly in manual checks.

## 4. REQUIRED READING (load all before implementing)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | steps 1–2 |
| `maxio-advanced-billing:dotnet-authentication` | step 2 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 4–8 |
| `maxio-advanced-billing:dotnet-models` | steps 4–7 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 5, 6, 8 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 4, 6, 9 |
| `maxio-advanced-billing:dotnet-testing` | step 10 |

Hazard for every call site: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from the `Maxio` section into `MaxioSettings` with `ValidateOnStart()`. The host refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when `Maxio:Subdomain` is blank **and** `Maxio:BaseUrl` is not set, or when `Maxio:BaseUrl` is set but is not an absolute http(s) URL. A blank `Maxio:BaseUrl` counts as unset. Messages name the key, never the value. The password half is the constant `x`. The SDK's own credential variables are not used. |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets on PublicApi's existing `UserSecretsId`. Elsewhere: any `IConfiguration` provider, same keys. Nothing goes in `appsettings*.json`. The options are built once, when the client is first resolved, so a rotated key needs a process restart; accepted. |
| 3 | **Total timeout budget** | Per attempt 8 s, enforced by `options.Timeout`. All reads of one request share one 20 s linked token created in the billing service, so both GETs answer within 20 s. Each create gets its own 15 s attempt, on a token **not** linked to the caller's disconnect, plus up to 10 s to settle. The reads before the writes share 20 s (`ReadBudget`), and the subscription list has 20 s of its own. Worst case for a first POST is 20 + (17+10) + 20 + (17+10) = 94 s, with the provider failing slowly at every step; a duplicate waits up to 15 s for the owner. |
| 4 | **Retry decision** | Reads: client-wide `MaxRetries = 2`, `Delay` 500 ms. `CreateCustomer` and `CreateSubscription`: `RequestOptions { MaxRetries = 0, Timeout = 15 s }` on the call. |
| 5 | **Idempotency & ambiguous writes** | Neither create has an idempotency-key member (the injected header is not one). `CreateCustomer`: `Reference` is documented unique, so a repeat is refused with 422; reconcile with `ReadCustomerByReference`. `CreateSubscription`: `Reference` is accepted but uniqueness is undocumented; the claim prevents, `FindSubscription` reconciles. |
| 6 | **Observability** | SDK logger from the host's factory at `Information`; PublicApi's default log level governs it. Our service logs: `Information` for customer/subscription created or already present, and claim settled; `Warning` for provider 4xx, unknown outcomes and a truncated plan list; `Error` for 401/403, family not found and unreadable bodies. Every entry carries our reference, the Maxio id if known, the SDK exception's `Method` and `StatusCode`. The provider's error bodies in scope declare no correlation id, so our reference is the join key. |
| 7 | **Sensitive data** | `CreateCustomer` carries name and email. `LogRequestBody` stays `false`; `LoggerFactory` is always supplied by the DI registration; our logs never contain the email, the user name or a request body. No card or bank data is in scope. |
| 8 | **Environment selection** | Only the `Production` group is used. Default: US host with `Maxio:Subdomain`. `Maxio:BaseUrl` replaces the address verbatim, and is also how an EU site is reached (`https://{site}.ebilling.maxio.com`), because the task fixes the four setting names and none selects a region. The SDK has no sandbox environment: test and live are different *sites*, so isolation is by subdomain + key per deployment. Automated tests use a stub handler and never leave the process. |
| 9 | **Duplicate prevention under concurrency** | **DUPLICATE CLAIMS** rows below: rows in `CatalogContext`, refused by primary key. |
| 10 | **Partial results** | Plan list: `IsPartial: bool` on the plan-list result and on the `GET /api/subscription-plans` response. |
| 11 | **Unknown outcomes** | Settled in the create's own catch by re-reading by reference; if still not found, the claim is saved as `Unknown` and settled by the hosted sweep or the shopper's next POST. An unknown *subscription* answers **202** with a "being confirmed" status, never a failure. An unknown *customer* means no subscription was sent: answer 503. |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never reads local rows: it looks the customer up at Maxio by reference, so it works after an in-memory restart. Only a 404 there means "no subscriptions" (empty list, 200). A POST with no local claim still checks Maxio (`ReadCustomerByReference`, `ListCustomerSubscriptions`) before creating. |

**Provider failure → our response** (one ladder, one place)

| Provider outcome | Response |
| --- | --- |
| 422 on a create, after the re-read found nothing | 422 with the provider's validation messages |
| 401, 403, family 404, other unexpected 4xx, `AuthSchemeException` | 502, generic message |
| 429 | 503 |
| Timeout / read budget spent | 504 |
| Connection failure, 5xx, unreadable body (reads) | 502 |
| Caller's own cancellation on a read | propagate |
| Blank or unknown plan handle (ours) | 400 |
| Token's user no longer exists (ours) | 401 |

### DUPLICATE CLAIMS

Claim row: key (PK), kind, reference, status (`InProgress` / `Completed` / `Unknown`), Maxio id, claimed-at, concurrency token.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext`, new claim table, key for kind `customer` | Primary key on insert (both stores enforce it) | Claim store's insert, catching `DbUpdateException` and the in-memory `ArgumentException`, confirmed by reading the row. The loser then polls the row for the winner's result and re-reads the customer by reference | `BillingClaimStore.TryClaimAsync` (called from `ClaimedWriter.ExecuteAsync`), then `MaxioGateway.CreateCustomerAsync` (called from `ClaimedWriter.CreateAsync`) |
| `CreateSubscription` | same table, key for kind `subscription` | same | same; the loser returns the winner's subscription (200), or 202 if it is still unsettled after 15 s | `BillingClaimStore.TryClaimAsync` (called from `ClaimedWriter.ExecuteAsync`), then `MaxioGateway.CreateSubscriptionAsync` (called from `ClaimedWriter.CreateAsync`) |

Claim lifecycle: insert → SDK call → `Completed` + Maxio id. Released (deleted) when the provider definitely refused (4xx, nothing found on re-read). `InProgress` older than 2 minutes has lost its owner and is settled like `Unknown`. After those 2 minutes, a subscription still absent at Maxio releases the claim. An `Unknown` customer claim may be taken over immediately, since the provider refuses a repeated reference. A `Completed` claim whose record is gone or ended at Maxio is released and re-claimed. Every take-over or release goes through the concurrency token; whoever loses starts again from the lookup.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`, at most 10 pages, inside the 20 s read budget; stops at a page with fewer than 200 items, or one that adds no new product id | `IsPartial` on the plan-list result and response; the POST answers 503 instead of "unknown plan" when the handle is missing from a partial list | `MaxioGateway.ListPlansAsync` sets `MaxioPlanPage.IsPartial`; `SubscriptionPlanListEndpoint.HandleAsync` returns it; `MaxioSubscriptionBillingService.PickOfferedPlan` answers 503 |

### UNKNOWN OUTCOMES

Unknown = `SdkConnectionException` (including `SdkTimeoutException`), our write token expiring, any 5xx, an unreadable 2xx, or a 2xx without the record or its id.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer `Reference` | `ClaimedWriter.CreateAsync`, `catch … when (ex.OutcomeUnknown)`; still open: `BillingClaim.MarkUnknown`, settled by `MaxioSubscriptionBillingService.SettleOpenClaimsAsync` (run by `BillingClaimSweepService`) or the next POST | `SubscriptionEndpointsTest.ALostResponseToACreateIsLookedUp`, `.AnUnclearCustomerStopsBeforeTheSubscriptionAndCanBeRepeated` |
| `CreateSubscription` | `FindSubscription` | subscription `Reference` | `ClaimedWriter.CreateAsync`, the same `catch`, with the same settlement afterwards | `SubscriptionEndpointsTest.ALostResponseToACreateIsLookedUp`, `.AnUnclearCreateIsSentOnceAndSettledLater`, `.ACreateThatLandsLateIsConfirmedBySweep` |

Tests to write for each: the stub throws on the POST and the lookup then finds the record → success, exactly one POST; the lookup does not find it → claim `Unknown`, exactly one POST, no failure reported as final; a later sweep settles it.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. **One live subscription per shopper per plan.** A second POST for a plan the shopper already holds returns the existing one with 200; a different plan creates a second subscription. "Already holds" = any state except `canceled`, `expired`, `failed_to_create`, `trial_ended`; an unknown state counts as held; `pending` counts as neither (see UNVERIFIED-7). **Decided so**: `MaxioSubscriptionBillingService.SubscribeAsync`, `ShopperSubscription.HasEnded` / `IsBeingCreated`.
2. **Customer name.** `CreateCustomer` requires first and last name and email, and `ApplicationUser` stores no name. Recommended: first name = local part of the email, last name = `eShopOnWeb`; email = the user's email, or the user name if there is none. **Decided so**: `MaxioSubscriptionBillingService.FindShopperAsync`.
3. **Request and response field names.** The task names routes only. Recommended body `{ "planHandle": "…" }`, required, no default plan (a default would hard-code the catalog); responses carry plan handle and name, price in cents and as a decimal, currency, interval, state, next billing date. **Decided so**: `CreateSubscriptionRequest`, `SubscriptionDto`, `SubscriptionPlanDto`; the POST also returns an `outcome`.
4. **Plans that need a card.** On another catalog a plan may have `RequireCreditCard = true`, and this flow collects no card. Recommended: list it with a `requiresPaymentMethod` flag and refuse the POST with 422 before writing anything. **Decided so**: `MaxioSubscriptionBillingService.PickOfferedPlan`.
5. **Currency on the plan list** comes from `ReadSite`, cached for a few minutes; if that call fails the plans are still returned with a null currency.
6. A product without a handle cannot be subscribed to by handle and is left out of the plan list.
7. **EU sites need `Maxio:BaseUrl`.** The task's environment variable for the region has no `Maxio:` key; it currently says US, which matches the default.
8. **The SDK is referenced as a project inside the plugin's install directory.** The solution builds only where the plugin is at that relative path. The repo's CI and Docker images also pin the .NET 8 SDK, which cannot compile the SDK's C# 14. Say so in the hand-over.
9. **In-memory mode loses claims on restart.** Lookups at Maxio then cover sequential repeats; a restart in the middle of a create is covered only by the provider lookup, not by a claim. Several instances need SQL Server mode for the claim to be shared.
