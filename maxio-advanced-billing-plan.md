# Maxio Advanced Billing — integration plan (eShopOnWeb PublicApi)

Source paths are relative to the plugin's SDK root, `sdk/dotnet/`; `src/…` under *SDK* means `sdk/dotnet/src/MaxioAdvancedBilling/…`. Repo paths are prefixed `repo:`.

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Reference the SDK project (from `repo:src/Infrastructure`, see §6 A1). Add `Maxio:` settings type (`ApiKey`, `Subdomain`, `ProductFamilyHandle`, `BaseUrl`), validated on host start. Register the client. | none |
| 2 | Claim entity + EF configuration in `CatalogContext` + SQL Server migration (exemplars: `repo:src/Infrastructure/Data/Config/OrderConfiguration.cs`, `repo:src/Infrastructure/Data/Migrations/`). `CatalogContextSeed` already runs `Migrate()` on SQL Server. | none |
| 3 | Billing gateway (interface in `repo:src/ApplicationCore/Interfaces`, implementation in `repo:src/Infrastructure`): the only class touching SDK types; one failure translation for every call. | all below |
| 4 | `GET /api/subscription-plans` — products of the configured family, paged, archived ones dropped. | `ListProductsForProductFamily` |
| 5 | `POST /api/subscriptions` — plan is in step 4's set → ensure customer → live subscription for this plan? return it → claim → create → record → return plan / price / state / next billing date. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription`, `ReadSubscription` |
| 6 | `GET /api/my-subscriptions` — live from Maxio by the caller's customer reference. | `ReadCustomerByReference`, `ListCustomerSubscriptions`, `FindSubscription` (settling unknown claims) |
| 7 | Failure → HTTP mapping. `repo:src/PublicApi/Middleware/ExceptionMiddleware.cs` today writes `exception.Message` with 500 for everything but `DuplicateException`; billing failures need their own arms. | none |
| 8 | Tests (stubbed transport), then live sandbox verification. | all |

Endpoint exemplars: `repo:src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` (`IEndpoint`, JWT `[Authorize]`, `Produces`, `WithTags`, `BaseRequest`/`BaseResponse`) and `repo:src/PublicApi/CatalogBrandEndpoints/CatalogBrandListEndpoint.cs`. Caller identity: `repo:src/Infrastructure/Identity/IdentityTokenClaimService.cs` issues `ClaimTypes.Name` (the username **as typed at login**) and role claims only — there is **no user-id claim**.

## 2. CONTRACT SHEET

> **WARNING 1 — signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own. Never flat arguments.**
>
> **WARNING 2 — every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every operation: `Auth` = `options.BasicAuth`; server group `Production`; none returns a `Pageable`. Each also has an `…AsResult` sibling. Trailing parameters are always `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.

| Operation (`client.X`) | Signature → return | Request record + members | Body model + fields sent | Response fields read | Error case · accessors · payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `ProductFamilies.ListProductsForProductFamily` `GET /product_families/{product_family_id}/products.json` | `ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>>` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string, required` — *"Either the product family's id or its handle prefixed with `handle:`"* → pass `$"handle:{ProductFamilyHandle}"` (SDK percent-encodes the segment) · `Page: int` = 1 · `PerPage: int` = 20, max 200 · `IncludeArchived: bool?` (leave unset). Unused: `DateField, Filter, StartDate, EndDate, StartDatetime, EndDatetime, Include` | — | `ProductResponse.Product` (required envelope) → `Product`, table below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` [fallback]. The 404 body is parsed as a JSON **string** | page-based, driven by hand: `Page` / `PerPage`; past the end returns an empty list | `map/operations/ProductFamilies.md`; `src/…/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `src/…/Errors/ListProductsForProductFamilyError.cs` |
| `Customers.ReadCustomerByReference` `GET /customers/lookup.json?reference=` | `ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` → `Task<MaxioAdvancedBilling.Models.CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string, required` | — | `CustomerResponse.Customer` (required envelope) → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. No typed miss: absence = `StatusCode == 404` (confirmed on the sandbox: only that exact status is "no customer"; every other failure, including an unreadable body, is an error and must not lead to a create) | none | `map/operations/Customers.md`; `src/…/Api/Customers.cs` |
| `Customers.CreateCustomer` `POST /customers.json` | `CreateCustomer(CreateCustomerOperationRequest request, …)` → `Task<CustomerResponse>` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` | `CreateCustomerRequest.Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer, required` → `FirstName (first_name): string, required` · `LastName (last_name): string, required` · `Email (email): string, required` · `Reference (reference): string?` (**always send**). Left out: address, phone, tax-id, locale, organization, parent, branding fields — prose ties none of them to acceptance here | `Customer.Id`, `Customer.Reference` | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422] · `TryGetRawError`. Payload: `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` = `TryGetCustomerError(out CustomerError?)` (`Customer (customer): string?`) / `TryGetListOfString(out IReadOnlyList<string>?)` / `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`; `src/…/Models/CreateCustomer.cs`, `CustomerErrorResponseModel.cs`, `AnyOf/ErrorsCustomerErrorResponse.cs` |
| `Customers.ListCustomerSubscriptions` `GET /customers/{customer_id}/subscriptions.json` | `ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>>` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int, required` | — | `SubscriptionResponse.Subscription` — envelope is **nullable** here → `Subscription`, table below | **B** `ApiException<RawError>` | none: no page inputs; prose: *"Lists all subscriptions that belong to a customer"* | `map/operations/Customers.md`; `src/…/Api/Customers.cs` |
| `Subscriptions.CreateSubscription` `POST /subscriptions.json` | `CreateSubscription(CreateSubscriptionOperationRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` | `CreateSubscriptionRequest.Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription, required` → nothing on it is marked required; prose-required: `ProductHandle (product_handle): string?` (*required unless `product_id`*) · `CustomerId (customer_id): int?` (*required unless `customer_reference` or `customer_attributes`*). Also send `Reference (reference): string?` and `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` (see below). Left out on purpose: `ProductId`, `CustomerReference (customer_reference): string?`, `CustomerAttributes` (would create a second customer), all payment-profile/card/bank fields, price-point fields, `NextBillingAt`/`InitialBillingAt`/`DeferSignup` (change when/if it activates), `AgreementAcceptance` (only *"when creating a subscription with Maxio Payments"*), coupons, components | `SubscriptionResponse.Subscription` (nullable envelope) → `Subscription`, table below | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] · `TryGetRawError`. Payload: `Errors (errors): IReadOnlyList<string>, required` | none | `map/operations/Subscriptions.md`; `src/…/Models/CreateSubscription.cs`; `src/…/Api/Subscriptions.cs` remarks |
| `Subscriptions.FindSubscription` `GET /subscriptions/lookup.json?reference=` | `FindSubscription(FindSubscriptionRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set it) | — | as above | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = absent] · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `src/…/Errors/FindSubscriptionError.cs` |
| `Subscriptions.ReadSubscription` `GET /subscriptions/{subscription_id}.json` | `ReadSubscription(ReadSubscriptionRequest request, …)` → `Task<SubscriptionResponse>` | `MaxioAdvancedBilling.Requests.Subscriptions.ReadSubscriptionRequest`: `SubscriptionId: int, required` · `Include` (leave unset) | — | as above | **B** `ApiException<RawError>` | none | `map/operations/Subscriptions.md`; `src/…/Requests/Subscriptions/ReadSubscriptionRequest.cs` |

### Response fields read

`MaxioAdvancedBilling.Models.Product` (`src/…/Models/Product.cs`) — **every** member is nullable:

| Member (wire) : type | Use |
| --- | --- |
| `Id (id): int?`, `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?` | plan identity. A product with a null/blank `Handle` cannot be offered: `product_handle` is what subscribing sends |
| `PriceInCents (price_in_cents): long?` | integer cents. `Product` carries **no currency** |
| `Interval (interval): int?`, `IntervalUnit (interval_unit): MaxioAdvancedBilling.Models.Enums.IntervalUnit?` | billing period |
| `TrialInterval (trial_interval): int?`, `TrialIntervalUnit (trial_interval_unit): IntervalUnit?`, `TrialPriceInCents (trial_price_in_cents): long?`, `InitialChargeInCents (initial_charge_in_cents): long?` | optional display; another catalog may have them |
| `ArchivedAt (archived_at): DateTimeOffset?` | drop the plan when non-null, even though archived products were not requested |
| `RequireCreditCard (require_credit_card): bool?` | *"controls whether a payment profile is required to be entered for customers wishing to sign up on this product"* — surface on the plan |
| `ProductFamily (product_family): MaxioAdvancedBilling.Models.ProductFamily?` (`Handle (handle): string?`) | optional check |

`MaxioAdvancedBilling.Models.Subscription` (`src/…/Models/Subscription.cs`) — **every** member is nullable:

| Member (wire) : type | Use |
| --- | --- |
| `Id (id): int?`, `Reference (reference): string?` | identity; a 2xx without an `Id` is an unknown outcome, not a success |
| `State (state): MaxioAdvancedBilling.Models.Enums.SubscriptionState?` | state shown to the user |
| `ProductPriceInCents (product_price_in_cents): long?` | the price: *"recurring amount of the product … currently subscribed … may differ from the current price of the product"*. Fall back to `Product.PriceInCents` |
| `NextAssessmentAt (next_assessment_at): DateTimeOffset?` | next billing date: *"when capture of payment will be tried or retried"* |
| `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` | fallback next billing date: *"when the next regularly scheduled attempted charge will occur"*. Both null → return null, never invent one. Ended states → null |
| `Product (product): Product?` | plan handle/name/interval. Prose: can be `null` on sites with the new Catalog experience — guard it |
| `Currency (currency): string?`, `PaymentCollectionMethod`, `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?`, `CreatedAt`, `ActivatedAt`, `CanceledAt: DateTimeOffset?` | optional display |

### Enum values (all `OpenStringEnum`, namespace `MaxioAdvancedBilling.Models.Enums`; `.Value` is the wire string; unknown server values are preserved)

| Enum | Members (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | Live: `Active` (active), `Assessing` (assessing), `Pending` (pending), `Trialing` (trialing), `Paused` (paused). Problem: `PastDue` (past_due), `SoftFailure` (soft_failure), `Unpaid` (unpaid). End of life: `Canceled` (canceled), `Expired` (expired), `FailedToCreate` (failed_to_create), `OnHold` (on_hold), `Suspended` (suspended), `TrialEnded` (trial_ended). Also `AwaitingSignup` (awaiting_signup), in no documented group | `src/…/Models/Enums/SubscriptionState.cs`; grouping from `Subscription.State` docs |
| `CollectionMethod` | `Automatic` (automatic), `Remittance` (remittance), `Prepaid` (prepaid), `Invoice` (invoice) | `src/…/Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` (day), `Month` (month) | `src/…/Models/Enums/IntervalUnit.cs` |

**"Already subscribed" rule** (decided, `CustomerSubscription.HasEnded`): `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded` are ended and allow a fresh subscription; **everything else, unknown values and null included, counts as existing**. `on_hold` and `suspended` are documented as resumable, so a second subscription there would double-bill.

### What decides acceptance without a payment profile

- `CreateSubscription` remarks: *"Payment information may be required to create a subscription, depending on the options for the Product being subscribed."* The option is `Product.RequireCreditCard`.
- `NextBillingAt` docs: without it *"any trial and/or initial charges will be assessed and charged at the time of subscription creation. If the card cannot be successfully charged, the subscription will not be created."*
- `PaymentCollectionMethod` docs: Relationship Invoicing accepts `remittance`, `automatic`, `prepaid`; legacy Statements accepts `invoice`, `automatic`.
- **Decision:** send `CollectionMethod.Remittance`: the app captures no card, so nothing can be collected automatically. Confirmed on the sandbox (2026-12-31): `remittance` is accepted and yields `active` with a next billing date.

### Reference, uniqueness and write keys

| Fact | Source |
| --- | --- |
| Customer `reference` **must be unique**: *"you can only create one customer for a given reference value"*. A duplicate is refused through the create's error path (`UNVERIFIED` which message; on **any** 422 re-read by reference before treating it as a rejection, and adopt the customer if found) | `src/…/Api/Customers.cs` remarks |
| Subscription `reference` is documented only as *"the reference value (provided by your app) for the subscription itself"*. **Nothing says it is unique** (`UNVERIFIED`): never rely on Maxio to refuse the second one | `src/…/Models/CreateSubscription.cs` |
| Neither create has a caller-supplied idempotency key member. The SDK sends `Idempotency-Key: Guid.NewGuid()` per call: not a key | `src/…/Api/Customers.cs`, `Subscriptions.cs` |
| Maximum length of either reference: undocumented (`UNVERIFIED`) | — |

- **Customer reference** — decided, `SubscriptionService.CustomerReferenceOf`: the stored `ApplicationUser.UserName`, lower-invariant, looked up through `UserManager` (`IdentityShopperDirectory.FindAsync`) from the token's name claim. Why: baskets and orders already key on username (`BuyerId`); `ApplicationUser.Id` is a fresh GUID each time the in-memory identity store is re-seeded, which would create a **second Maxio customer after every restart**; the raw claim varies in case with what the user typed.
- **Subscription reference** — decided, `SubscriptionService.NextRound`: `{customerReference}:{planHandle}:{n}`, `n` = 1 + the highest `n` among that customer's subscriptions whose reference has this prefix (all of them, not only ended ones: one may since have been moved to another plan). If that reference turns out to be used by an ended subscription, the next `n` is tried. Two concurrent callers and a restarted process compute the same value; a re-subscribe after cancellation gets a new one.
- **Name fields**: `ApplicationUser` has no first/last name, but `FirstName`/`LastName` are required — decided, `SubscriptionService.EnsureCustomerAsync`: first = email local part, last = the constant `eShopOnWeb`. If `Email` is null, fall back to `UserName`.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle in `POST /api/subscriptions` must be the `Handle` of a non-archived product in the configured family. A product on the same site in **another** family is refused, so `ReadProductByHandle` is not a valid check | `CreateSubscription` ← `ListProductsForProductFamily` | The subscribe method of the billing service, before the customer or subscription write: it loads the same plan list `GET /api/subscription-plans` returns, matches the handle, and sends the **list's** spelling. If the list was cut short and the handle is not in what was read, fail as "temporarily unavailable", not "no such plan" |
| `CustomerId` sent to `CreateSubscription` and `ListCustomerSubscriptions` must be the id Maxio returned for the token user's reference; no customer id or reference is accepted from the request | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | The ensure-customer method; the endpoint takes identity only from the token |

### Client construction, auth, server node

| Fact | Source |
| --- | --- |
| `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>? configure)` → `IHttpClientBuilder`; registers `MaxioAdvancedBilling.MaxioAdvancedBillingClient` as a singleton. Direct: `new MaxioAdvancedBillingClient(HttpClient httpClient, MaxioAdvancedBillingClientOptions options)` | `src/…/ServiceCollectionExtensions.cs`; `sdk-map.md` |
| `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (both `required string`; the literal password `x` is the documented value) | `sdk-map.md` *Servers & auth* |
| `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `src/…/Servers/ServerEnvironment.cs` |
| Subdomain: `options.Server.Production.Us.Site` (default `"subdomain"`) fills `https://{site}.chargify.com` | `src/…/Servers/ProductionOptions.cs` |
| `Maxio:BaseUrl` set → `options.Server.Production.Us.BaseUrl = <value>`. Used as given: only a literal `{site}` would be substituted, and a trailing `/` is trimmed before the route is appended; a path prefix is kept. Set it on the node of the **selected** environment | `src/…/Core/Models/UrlTemplate.cs`, `Core/UriFactory.cs` |
| `options.Timeout: TimeSpan` (100 s) · `options.Retry: MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries` 3, `Delay` 1 s, `BackoffFactor` 2, `MaxJitter` 500 ms) · `options.Logging: MaxioAdvancedBilling.Core.Configuration.LoggingOptions` · per call `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries: int?, Timeout: TimeSpan? }` | `sdk-map.md`; `src/…/Core/RequestOptions.cs` |
| Exceptions (`MaxioAdvancedBilling.Core.Exceptions`): `SdkException` ⊃ `ApiException` (`StatusCode`, `Headers`) ⊃ `ApiException<TError>` / `ResponseDeserializationException`; `SdkException` ⊃ `SdkConnectionException` ⊃ `SdkTimeoutException`; `SdkException` ⊃ `AuthSchemeException`. `RawError`/`ApiError`: `MaxioAdvancedBilling.Core.ErrorResponse` | `src/…/Core/Exceptions/` |
| SDK targets `net10.0;netstandard2.0`, so this repo's `net8.0` projects bind the `netstandard2.0` build; building it needs the .NET 10 SDK (installed). It brings `System.Text.Json` 10.0.16 and `Microsoft.Extensions.Http`/`Logging.Abstractions` 10.0.8. The repo pins `System.Text.Json` 8.0.3, referenced directly only by `ApplicationCore`: do not reference the SDK from `ApplicationCore`, that is a package downgrade | `src/…/MaxioAdvancedBilling.csproj`; `Directory.Packages.props`; `repo:src/ApplicationCore/ApplicationCore.csproj` |

## 3. Trap notes

| Step | Hazard and cost |
| --- | --- |
| 1 | What the DI registration does to handler/DNS lifetime: a provider failover can leave the app calling a dead address until restart. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 1 | A missing or blank credential does not fail where you would expect, and the SDK has a second credential source of its own. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 1, 3 | What `Timeout` actually bounds, and what the caller really waits: on the defaults a request thread is held for minutes. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3, 5 | Which failures resend a `POST`: the answer is not "none", and here a resend is a second subscription. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | A failed write whose request may have landed: reporting failure invites the retry that bills twice. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Paging by hand with no helper: an unbounded loop hangs, a silent cap is a wrong answer. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 3 | A lookup whose failure is mistaken for "not found" makes the app create a duplicate customer. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4 | The 404 on the product list declares a scalar JSON body; a real 404 may not match it, and then the typed catch never fires. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 7 | Passing provider statuses straight through tells shoppers *they* are unauthorized when *our* key is wrong; passing exception messages through leaks URLs and type names. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 4–6 | SDK enums are not C# enums: `switch`, `ToString` assumptions and unknown states misbehave quietly. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 5 | Model validation attributes and nullability: what is and is not checked before sending. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 4–6 | Where `requestOptions` and `cancellationToken` sit, and how records versus body models are built. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 8 | Stubbing below the client, counting sends, and failing the connection *after* the stub recorded the write. **MUST load `maxio-advanced-billing:dotnet-testing`** |

Repo traps (no SDK skill covers these):

- EF in-memory raises a duplicate **primary key** as `System.ArgumentException` from `SaveChanges`, SQL Server as `DbUpdateException`; and if the same `DbContext` already tracks that key, `Add` throws `InvalidOperationException`. Catch narrowly, confirm by re-reading the row, and prove it with a test. The rejected entity stays tracked: detach it (or use a fresh context) before any later save or poll.
- `EfRepository` uses the request-scoped `CatalogContext`; polling through it returns the tracked copy, not the winner's update.
- `rowversion` is not generated in-memory. Use an app-assigned concurrency token for take-over.
- `WebApplicationFactory<Program>` runs as Development, so on this machine user-secrets would feed **real** credentials to the tests, while CI has none and the start-up check would fail. Put obviously fake `Maxio:` values in `repo:tests/PublicApiIntegrationTests/appsettings.test.json`, do the equivalent for `repo:tests/FunctionalTests/PublicApi/ApiTestFixture.cs`, and stub the transport. Environment variables are added last in `Program.cs` and still win.

## 4. REQUIRED READING — load all before implementation starts

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 1 |
| `maxio-advanced-billing:dotnet-authentication` | step 1 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 1, 3–6 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 3–6 |
| `maxio-advanced-billing:dotnet-models` | steps 4–6 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 3–7 |
| `maxio-advanced-billing:dotnet-testing` | step 8 |

**Hazard row:** a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | Bound from `IConfiguration` section `Maxio`, checked with `ValidateOnStart()`; the host refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is missing or blank, when `Maxio:Subdomain` is blank **and** `Maxio:BaseUrl` is blank, or when `Maxio:BaseUrl` is set but not an absolute http/https URL. Messages name the key, never the value. The password half is the constant `x`. `BasicAuth` is always assigned in code, so the SDK's own variables are never the source. |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets of `PublicApi` (it already has a `UserSecretsId`). Deployed: any configuration provider (`Maxio__ApiKey`, a vault). The options are built once, when the singleton is first resolved, so a rotated key takes effect on **restart**; accepted, no live rotation required. Nothing in the repo holds a value. |
| 3 | **Total timeout budget** | `GET` endpoints: **20 s** total. `POST`: **62 s** ceiling = 20 s shared by all reads + up to 2 writes × (15 s send + 6 s settling re-read). Typical is a few seconds. Enforced by `ProviderReadBudget` over reads (linked to the request's abort) and a separate token in `BillingWriteGuard.SettleAsync`. A duplicate request may in addition wait up to 15 s for the first one (`SubscriptionTimings.ClaimWait`). Reads: per-attempt `Timeout` 10 s. Writes: per-attempt 15 s with no retry, and **not** tied to the caller's abort, so a disconnect cannot strand a write. |
| 4 | **Retry decision, reads and writes** | Reads: `MaxRetries` 2, `Delay` 500 ms, bounded by row 3. `CreateCustomer` and `CreateSubscription`: `MaxRetries = 0` on the call. |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: no idempotency key; `reference` is documented unique; reconcile with `ReadCustomerByReference`. `CreateSubscription`: no idempotency key and no documented uniqueness; protected by the local claim, reconciled with `FindSubscription` on the reference sent. The injected `Idempotency-Key` header is not relied on. |
| 6 | **Observability** | SDK request/response lines through the host's logger, plus our own: `Information` on customer/subscription created or reused (Maxio ids, plan handle); `Warning` on provider refusal (status, provider messages), claim take-over, truncated catalog; `Error` on unknown outcome, 401/403, unreadable body. No error model in scope has a correlation-id field, and no request-id response header is documented: log the operation name, status, Maxio ids and our own request's trace id. |
| 7 | **Sensitive data** | Yes: customer name, email, and a reference that is the username. `LogRequestBody` stays false; `LoggerFactory` is assigned explicitly from the container, which also disarms `MAXIO_ADVANCED_BILLING_LOG`. No form bodies in scope, so no deny-list additions. Never log `SdkException.RequestUri` (its query carries the reference). No card or bank data in scope. |
| 8 | **Environment selection** | Two server groups: `Production` (`https://{site}.chargify.com` US, `https://{site}.ebilling.maxio.com` EU) and `Ebb` (events ingestion). Scope touches **`Production` only**. Every deployment sets `Maxio:Subdomain` (US) or `Maxio:BaseUrl` (EU host, proxy or mock) with `Environment` left at `Us`. The SDK declares no sandbox environment: test traffic is kept apart by using a test site's subdomain and API key, and automated tests stub the transport. |
| 9 | **Duplicate prevention under concurrency** | Both rows of **DUPLICATE CLAIMS**. Store: a new claim table in `CatalogContext` with a string primary key. |
| 10 | **Partial results** | The plan list carries an explicit truncated flag in its response. `ListCustomerSubscriptions` is not paged. |
| 11 | **Unknown outcomes** | Settled in the write's own `catch`; if still unsettled the claim is stored as *Unknown*, the caller gets **202** "awaiting confirmation" (not a failure), and it is settled by the next subscribe or `GET /api/my-subscriptions` for that user. See **UNKNOWN OUTCOMES**. |
| 12 | **Missing local records** | `GET /api/my-subscriptions` never starts from a local row: it looks the customer up at Maxio by reference and lists live; only a Maxio 404 means "none" → empty list. The subscribe path's existing-subscription check also reads Maxio, so losing the in-memory store on restart cannot cause a duplicate. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext` claim table, primary key `customer:{sha256(customerReference)}` (hashed for a fixed length, independent of collation), inserted as *Pending* after the lookup says 404 and before the create | The primary key (SQL Server and the in-memory provider both enforce it) | `catch` around the claim insert's `SaveChangesAsync` (duplicate-key `DbUpdateException` / in-memory `ArgumentException`): the loser waits for the winner's recorded id, then continues with that customer | `BillingWriteGuard.CreateOnceAsync` (`IBillingClaimStore.TryAddAsync`), then `MaxioBillingGateway.CreateCustomerAsync`; rejection caught in `BillingClaimStore.TryAddAsync` |
| `CreateSubscription` | Same table, primary key `subscription:{sha256(subscriptionReference)}`, inserted as *Pending* after the live-subscription check and before the create | The primary key | Same `catch`: the loser waits (≤ 15 s), then returns the winner's subscription read from Maxio with **200**; still pending → **202** | `BillingWriteGuard.CreateOnceAsync` (`IBillingClaimStore.TryAddAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync`; rejection caught in `BillingClaimStore.TryAddAsync` |

Claim lifecycle, both rows: insert → look the reference up at Maxio → SDK call → update to *Completed* with the Maxio id. Provider **refused** the write (4xx other than 408; for a customer 422, only after the re-read finds nobody) → delete the claim and report the refusal. Unknown → *Unknown*. A *Pending*/*Unknown* claim older than **2 minutes** (longer than the 62 s ceiling) may be taken over: update guarded by the app-assigned concurrency token (losing it = `DbUpdateConcurrencyException`, treated as a lost claim), re-read Maxio by reference, and only then write. A *Completed* claim whose subscription Maxio no longer has (404) is taken over the same way. Claims hold references and Maxio ids only.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage` 200, stop when a page returns fewer than 200) | 25 pages (5,000 products) and the 20 s read budget. Budget exhaustion is an error, not a partial list | A boolean on the plan-list result, returned as a field of the `GET /api/subscription-plans` response body; the subscribe path reads the same boolean (see invariants) | `MaxioBillingGateway.ListPlansAsync` sets `SubscriptionPlanList.IsTruncated` → `ListSubscriptionPlansResponse.IsTruncated` |

### UNKNOWN OUTCOMES

An outcome is unknown on: `SdkConnectionException` (timeout included), provider 5xx or 408, `ResponseDeserializationException` with a 2xx or 5xx status, or a 2xx with a null envelope or id.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference`, up to 3 tries within 6 s | the `Reference` sent | `BillingWriteGuard.SendAsync`, `catch (BillingOutcomeUnknownException)` → `SettleAsync`; if not found, `MarkUnknown`, settled by `CreateOnceAsync` on the next subscribe or by `SubscriptionService.SettleUnknownClaimsAsync` on `GET /api/my-subscriptions` | `SubscriptionFailureTest.ReportsSuccessWhenTheResponseWasLostButTheWriteLanded("/customers.json")` and `SettlesAnUnknownOutcomeOnTheNextRequestWithoutWritingAgain("/customers.json", …)` |
| `CreateSubscription` | `FindSubscription`, up to 3 tries within 6 s | the `Reference` sent | Same members | Same two tests with `"/subscriptions.json"`, plus `SettlesAnUnknownOutcomeWhenTheAccountIsViewed` and `SendsAgainOnlyAfterTheLeaseWhenTheWriteNeverLanded` |

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions / decisions** (headless; none needs an answer):

- **A1. SDK reference is machine-local.** The SDK is not on NuGet; it is a `ProjectReference` into the plugin directory and must not be copied into the repo. The repo's GitHub workflow (.NET 8 SDK) and `src/PublicApi/Dockerfile` therefore cannot build this branch as they stand. State it in the hand-over. Recommended referencing project: `Infrastructure` (which `Web` also references), not `ApplicationCore`.
- **A2. Payment collection.** Sending `remittance` assumes a Relationship Invoicing site. A legacy Statements site documents `invoice` instead and may refuse it with 422. Verified with a sandbox create on this site. A plan with `RequireCreditCard = true` in another catalog will probably be refused, since the app captures no payment method; the 422 is surfaced, and the plan list shows the flag. The seeded plans do not require one.
- **A3. One live subscription per user per plan.** Subscribing twice to the same plan returns the existing one (200; new is 201). Two *different* plans at once are allowed. Decided: `SubscriptionService.SubscribeAsync`.
- **A4. Environment.** Only the four mandated keys are bound; `MAXIO_ENVIRONMENT` has no key in the brief, so it is not read. The app targets the US host unless `Maxio:BaseUrl` is set; an EU site is reached by setting `Maxio:BaseUrl` to its EU host. If `MAXIO_ENVIRONMENT` here denotes EU, set `Maxio:BaseUrl`.
- **A5. Identity by username.** The username is the customer reference (§2). There is no username-change flow in `repo:src/Web` (only email changes); if one is added, the reference must stay with the user. Two deployments pointed at one Maxio site share a customer for the same username.
- **A6. Currency.** Maxio products carry no currency, so the plan list returns the amount without one; subscriptions return `Subscription.Currency` when Maxio sends it.
- **A7. Request/response names** (e.g. `planHandle` in the POST body), decided: `CreateSubscriptionRequest.PlanHandle`; all three routes require a token (`[Authorize]` in each endpoint's `AddRoute`); unknown plan → 404, missing handle → 400 (`ExceptionMiddleware.StatusCodeOf`).
- **A8. Failure statuses.** Provider 401/403 and an unknown configured family (404 on the plan list) → 502; 429 and transport failures on reads → 503; budget exhausted → 504; provider 422 on a write → 422 with its messages. Decided: `MaxioBillingGateway.Translate` / `TranslateWrite` and `ExceptionMiddleware.StatusCodeOf`.
- **A9. Metered component** (`api-call`) is out of scope: the brief asks only for plan subscription.

**Still unverified** (the sandbox run confirmed `remittance` and the 404 customer-lookup miss): the message for a duplicate customer reference; reference length limits; whether Maxio enforces subscription-reference uniqueness (the design does not depend on it).

## 7. Source labels

Rows cite the map page or source file they came from; `UNVERIFIED` = only live traffic settles it; `YOUR CALL — not in the map` = an application decision, to be overwritten in place with the decision made and the member implementing it.
