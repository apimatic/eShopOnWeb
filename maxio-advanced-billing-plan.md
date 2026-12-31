# Maxio Advanced Billing — integration plan (eShopOnWeb subscriptions)

SDK source and map: `sdk/dotnet/` inside the `maxio-advanced-billing` plugin. Every source path below is relative to that root; repo paths start with `repo:`.

## 1. Scope & sequence

| # | Step | Operations | Where (repo convention to imitate) |
| --- | --- | --- | --- |
| 1 | Reference the SDK project; bind and validate `Maxio:` settings; register the client **for PublicApi only** | — | Own registration extension called from `repo:src/PublicApi/Program.cs`. Not inside `repo:src/Infrastructure/Dependencies.cs`: Web calls that method too, and a startup check there would stop Web from booting without Maxio settings |
| 2 | Billing port + models (no SDK types) in ApplicationCore; adapter fronting the SDK in Infrastructure | — | Port: `repo:src/ApplicationCore/Interfaces/IOrderService.cs`; adapter: `repo:src/Infrastructure/Services/EmailSender.cs` |
| 3 | Claim entity (string primary key), EF configuration, SQL Server migration, claim store | — | `repo:src/Infrastructure/Data/Config/CatalogBrandConfiguration.cs`, `repo:src/Infrastructure/Data/CatalogContext.cs`, `repo:src/Infrastructure/Data/Migrations/` |
| 4 | `GET /api/subscription-plans` | `ListProductsForProductFamily` (all pages), `ReadSite` (currency) | `repo:src/PublicApi/CatalogItemEndpoints/CatalogItemListPagedEndpoint.cs` |
| 5 | `POST /api/subscriptions` | `ListProductsForProductFamily` → `ReadCustomerByReference` → (`CreateCustomer`) → `ListCustomerSubscriptions` → `CreateSubscription`; settle with `FindSubscription` / `ReadCustomerByReference` | `repo:src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| 6 | `GET /api/my-subscriptions` | `ReadCustomerByReference` → `ListCustomerSubscriptions`; settles unknown claims with `FindSubscription` | `repo:src/PublicApi/CatalogItemEndpoints/CatalogItemGetByIdEndpoint.cs` |
| 7 | Map the billing exception to status codes; caller-safe messages | — | `repo:src/PublicApi/Middleware/ExceptionMiddleware.cs` (today it writes `exception.Message` for every 500) |
| 8 | Tests: offline over a stubbed transport, then live on the sandbox; docs (`repo:src/PublicApi/README.md`) | — | `repo:tests/PublicApiIntegrationTests/` (MSTest), `repo:tests/IntegrationTests/` (xUnit + NSubstitute) |

Subscribe order (step 5): validate body → caller identity → offered plan → ensure customer → live subscription for this plan? return it → derive reference → **claim → SDK call → record** → confirm.

The metered component `api-call` is outside the three routes: no operation for it is planned.

## 2. CONTRACT SHEET

> ⚠ Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own — never flat arguments.
>
> ⚠ Every SDK type is written fully-qualified with the namespace its own source path implies, taken from the path the map gives for THAT type — never from where a neighbouring type sits.

All operations: `MaxioAdvancedBilling.MaxioAdvancedBillingClient`, server group `Production`, auth `options.BasicAuth`, trailing parameters `MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (written `…` below). Each has an `{Operation}AsResult` sibling returning `MaxioAdvancedBilling.Core.Models.ApiResult<TResponse, TError>`.

### Operations

| Operation | Signature → returns | Request record + body (`Name (wire): type`) | Response fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, …)` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>>`; `GET /product_families/{product_family_id}/products.json` | `ProductFamilyId: string`, **required** — "either the product family's id or its handle prefixed with `handle:`", so `"handle:" + Maxio:ProductFamilyHandle` (escaped on the wire: `handle%3A…`) · `Page: int = 1` · `PerPage: int = 20` (max 200, larger values become 200) · `IncludeArchived: bool?` — send `false` · `Filter`, `Include`, date members: left out | `ProductResponse.Product (product): Product`, required → *Product* below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` | `page`/`per_page`, **no SDK helper** — loop yourself | `map/operations/ProductFamilies.md`, `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs` |
| `client.Products.ReadProductByHandle` — *available, not on any path here*: proves a handle exists on the site, not that the configured family offers it | `(MaxioAdvancedBilling.Requests.Products.ReadProductByHandleRequest request, …)` → `Task<MaxioAdvancedBilling.Models.ProductResponse>` | `ApiHandle: string`, **required** | `Product`, incl. `ProductFamily.Handle` | **B** `ApiException<RawError>` | none | `map/operations/Products.md` |
| `client.Customers.ReadCustomerByReference` | `(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, …)` → `Task<MaxioAdvancedBilling.Models.CustomerResponse>`; `GET /customers/lookup.json` | `Reference (reference): string`, **required** | `CustomerResponse.Customer (customer): Customer`, required → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>` — absence has no documented status, see `UNVERIFIED` U1 | none | `map/operations/Customers.md`, `src/MaxioAdvancedBilling/Models/Customer.cs` |
| `client.Customers.CreateCustomer` | `(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, …)` → `Task<CustomerResponse>`; `POST /customers.json` | `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?` → `Customer (customer): MaxioAdvancedBilling.Models.CreateCustomer`, **required** → `FirstName (first_name): string`, **required** · `LastName (last_name): string`, **required** · `Email (email): string`, **required** · `Reference (reference): string?` — **always send**; docs: "must be unique", only one customer per reference. Address, tax, phone, locale: left out (not required) | `Customer.Id` | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out MaxioAdvancedBilling.Models.CustomerErrorResponseModel?)` [422] · `TryGetRawError`. Payload: `Errors (errors): MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` → `TryGetCustomerError(out CustomerError?)` (`Customer (customer): string?`) · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | none | `map/operations/Customers.md`, `src/MaxioAdvancedBilling/Models/CreateCustomer.cs`, `src/MaxioAdvancedBilling/Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `client.Customers.ListCustomerSubscriptions` | `(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, …)` → `Task<IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>>`; `GET /customers/{customer_id}/subscriptions.json` | `CustomerId: int`, **required** (the Maxio id, not the reference) | `SubscriptionResponse.Subscription (subscription): Subscription?` — **nullable envelope** → *Subscription* below | **B** `ApiException<RawError>` | none: the record has no page members; docs: "lists all subscriptions that belong to a customer" | `map/operations/Customers.md`, `src/MaxioAdvancedBilling/Api/Customers.cs` |
| `client.Subscriptions.CreateSubscription` | `(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, …)` → `Task<SubscriptionResponse>`; `POST /subscriptions.json` | `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?` → `Subscription (subscription): MaxioAdvancedBilling.Models.CreateSubscription`, **required**. Nothing inside it is marked required; docs tie acceptance to: `ProductHandle (product_handle): string?` ("required unless `product_id`") — send · `CustomerId (customer_id): int?` ("required unless `customer_reference` or `customer_attributes`") — send · `Reference (reference): string?` ("provided by your app") — send · `PaymentCollectionMethod` — see U5. Doc-named fields left out: `ProductPricePointHandle/Id` (default price point), `PaymentProfileId`, `PaymentProfileAttributes`, `CreditCardAttributes`, `BankAccountAttributes` (payment "may be required … depending on the Product"; these plans do not), `CustomerAttributes`, `Currency` (site default), `Ref`, coupons, components. `DeferSignup` and `DunningCommunicationDelayEnabled` default to `false` and are sent | `Subscription` below | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out MaxioAdvancedBilling.Models.ErrorListResponseModel?)` [422] (`Errors (errors): IReadOnlyList<string>`, required) · `TryGetRawError`. A 422 can also carry a 3-DS action link, which this model does not type | none | `map/operations/Subscriptions.md`, `src/MaxioAdvancedBilling/Models/CreateSubscription.cs`, `src/MaxioAdvancedBilling/Api/Subscriptions.cs` |
| `client.Subscriptions.FindSubscription` | `(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, …)` → `Task<SubscriptionResponse>`; `GET /subscriptions/lookup.json` | `Reference (reference): string?` — not marked required; always send it, never blank | `Subscription` | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = no such reference] · `TryGetRawError` | none | `map/operations/Subscriptions.md` |
| `client.Sites.ReadSite` | `(…)` — **no request record** → `Task<MaxioAdvancedBilling.Models.SiteResponse>`; `GET /site.json` | — | `Site (site): Site`, required → `Currency (currency): string?` | **B** `ApiException<RawError>` | none | `map/operations/Sites.md`, `src/MaxioAdvancedBilling/Models/Site.cs` |

`RawError` = `MaxioAdvancedBilling.Core.ErrorResponse.RawError`; `ApiException<>` and the `SdkException` family = `MaxioAdvancedBilling.Core.Exceptions` (`sdk-map.md`).

### Response model fields read

| Model | Fields (`Name (wire): type`) | Notes | Source |
| --- | --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Id (id): int?` · `Handle (handle): string?` · `Name (name): string?` · `Description (description): string?` · `PriceInCents (price_in_cents): long?` · `Interval (interval): int?` · `IntervalUnit (interval_unit): IntervalUnit?` · `TrialInterval (trial_interval): int?` · `TrialIntervalUnit (trial_interval_unit): IntervalUnit?` · `TrialPriceInCents (trial_price_in_cents): long?` · `InitialChargeInCents (initial_charge_in_cents): long?` · `RequireCreditCard (require_credit_card): bool?` · `ArchivedAt (archived_at): DateTimeOffset?` · `ProductFamily (product_family): ProductFamily?` → `Handle (handle): string?` | **A product carries no currency.** `RequestCreditCard` is deprecated; use `RequireCreditCard`. Every field is nullable | `src/MaxioAdvancedBilling/Models/Product.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id (id): int?` · `State (state): SubscriptionState?` · `Reference (reference): string?` · `Product (product): Product?` · `ProductPriceInCents (product_price_in_cents): long?` · `Currency (currency): string?` · `NextAssessmentAt (next_assessment_at): DateTimeOffset?` · `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` · `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` · `CreatedAt (created_at): DateTimeOffset?` | `ProductPriceInCents` = what this subscription pays; it may differ from the product's current price. `NextAssessmentAt` = when capture is next tried; it normally tracks `CurrentPeriodEndsAt` and diverges during a payment retry → next billing date = `NextAssessmentAt ?? CurrentPeriodEndsAt`, and none for an ended subscription. `Product` is null for a subscription built without a catalog product. `CurrentBillingAmountInCents` is returned only by `ReadSubscription`: do not read it here | `src/MaxioAdvancedBilling/Models/Subscription.cs`, `src/MaxioAdvancedBilling/Api/Customers.cs` |

### Enums (open string enums, namespace `MaxioAdvancedBilling.Models.Enums`)

| Enum | Members → wire value | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` pending · `FailedToCreate` failed_to_create · `Trialing` trialing · `Assessing` assessing · `Active` active · `SoftFailure` soft_failure · `PastDue` past_due · `Suspended` suspended · `Canceled` canceled · `Expired` expired · `Paused` paused · `Unpaid` unpaid · `TrialEnded` trial_ended · `OnHold` on_hold · `AwaitingSignup` awaiting_signup | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` day · `Month` month | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |

**Ended** for the duplicate check = `Canceled`, `Expired`, `FailedToCreate`, `TrialEnded`. Every other value, one this SDK does not declare included, counts as an existing subscription. The docs list `on_hold` and `suspended` as end-of-life but say both can resume, so a second enrolment would bill twice.

### Client construction, auth, server

| Fact | Value | Source |
| --- | --- | --- |
| Registration | `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions>? configure = null)` → `IHttpClientBuilder`; singleton via `TryAddSingleton`; `configure` runs once, at first resolution, and receives **no** `IServiceProvider`. Named client: `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | `src/MaxioAdvancedBilling/ServiceCollectionExtensions.cs` |
| Credential | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`; both members `required`. The literal `x` is the documented password, not a secret | `sdk-map.md` *Servers & auth* |
| Environment | `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` | `src/MaxioAdvancedBilling/Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site` (SDK default `"subdomain"`) inside `https://{site}.chargify.com` | `src/MaxioAdvancedBilling/Servers/ProductionOptions.cs` |
| Base URL override | `options.Server.Production.Us.BaseUrl`; a literal URL is used as is (a path prefix survives, a trailing `/` is trimmed before the route is appended). Must be set on the **selected** environment | same, `src/MaxioAdvancedBilling/Core/UriFactory.cs` |
| Retry / timeout knobs | `options.Retry` = `MaxioAdvancedBilling.Core.Configuration.RetryOptions` (`MaxRetries`, `Delay`, `BackoffFactor`, `MaxJitter`, …); `options.Timeout`; per call `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries, Timeout }` | `sdk-map.md` |
| Target frameworks | `net10.0`, `netstandard2.0` with C# 14 → a net8.0 project consumes the netstandard2.0 build, and compiling the SDK needs the .NET 10 SDK. It brings `System.Text.Json` 10.0.16, `Microsoft.Extensions.Http` and `.Logging.Abstractions` 10.0.8; the repo centrally pins `System.Text.Json` 8.0.3. If restore reports a downgrade in a project that pins it directly, raise the pin in `repo:Directory.Packages.props` | `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, `Directory.Packages.props` |

Configuration keys, exactly these and no others:

| Key | From | Required | Use |
| --- | --- | --- | --- |
| `Maxio:ApiKey` | `MAXIO_API_KEY` | yes | Basic username |
| `Maxio:Subdomain` | `MAXIO_SITE_SUBDOMAIN` | only when `Maxio:BaseUrl` is blank | `Production.Us.Site` |
| `Maxio:ProductFamilyHandle` | `MAXIO_DEFAULT_PRODUCT_FAMILY` | yes | `handle:` lookup |
| `Maxio:BaseUrl` | — | no; if set, an absolute http/https URL | `Production.Us.BaseUrl`, verbatim |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The product handle a caller posts must be one the configured family offers: returned by the family listing, not archived, with a non-blank handle. If the listing hit its page cap and the handle is not in it, the answer is "catalog not fully read" (5xx), not "unknown plan" | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionService.SubscribeCoreAsync`, before any claim or write, against the same offered-plans method `GET /api/subscription-plans` uses (`SubscriptionService.GetOfferedPlanAsync` over `MaxioBillingGateway.GetPlansAsync`) |
| The customer enrolled must be the caller's own: its reference is derived from the token's name claim, never read from the body, query or route | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | `SubscriberProvider.GetAsync` and `SubscriptionService.EnsureCustomerAsync`; the POST body has no customer field |

### UNVERIFIED — coded defensively

| # | Only live traffic can settle | Directive |
| --- | --- | --- |
| U1 | Which status `ReadCustomerByReference` returns for an unknown reference | **Settled live: 404.** Only a **404** means "no such customer". Any other failure, an unreadable body included, is an error and never leads to a create |
| U2 | Whether Maxio rejects a duplicate subscription `reference` (documented as unique for customers only) | Never rely on it. The local claim and the pre-write list are the guard; on any 422 from `CreateSubscription`, call `FindSubscription` with the reference first and return a match |
| U3 | Whether `ListCustomerSubscriptions` silently limits its result | When the list shows no live match, also call `FindSubscription` with the derived reference before the write |
| U4 | The 404 body for an unknown family: the SDK declares it a JSON string | Any 404 there, typed or unreadable (`StatusCode` 404), means "configured family not found": log the key name, answer 5xx, never an empty plan list |
| U5 | `CreateSubscription` with no payment data and no `PaymentCollectionMethod` | **Settled live: refused** (422 "No payment method was on file"), because the site collects automatically by default. Send `PaymentCollectionMethod (payment_collection_method): MaxioAdvancedBilling.Models.Enums.CollectionMethod?` = `Remittance`, or `Invoice` when `Site.RelationshipInvoicingEnabled (relationship_invoicing_enabled)` is `false`; nothing when the product requires a payment method (`MaxioBillingGateway.GetCollectionMethodAsync`; `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs`). Accepted live |
| U6 | Length or character limits on `reference` | Keep it short: ASCII letters, digits and `-` |
| U7 | Found live, not foreseen | While Maxio processes a create it will refuse, `FindSubscription` already returns the subscription; after the 422 it is gone. A lookup proves nothing while another request's create is in flight, and after a lost answer only a subscription seen on two consecutive looks counts (`SubscriptionService.WriteOnceAsync`, `SettleAsync`, `IsInFlight`) |

## 3. Trap notes

| Step | Hazard | Load |
| --- | --- | --- |
| 1 | The registered client is a singleton: what it does with DNS changes and handler rotation decides whether a provider failover needs a restart. | **`MUST load maxio-advanced-billing:dotnet-client-initialization`** |
| 1 | Where settings are read matters: a value read too early misses sources added later (`Program.cs` adds `appsettings.test.json` and environment variables after the host defaults), and the client then calls the wrong host. | **`MUST load maxio-advanced-billing:dotnet-client-initialization`** |
| 1 | A blank or missing key does not fail at startup on its own; it surfaces on the first shopper's request. | **`MUST load maxio-advanced-billing:dotnet-authentication`** |
| 1 | What `Timeout` bounds, and which other timeout applies beside it, is not what the names suggest: a shopper can wait minutes. | **`MUST load maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4 | Nothing stops a page loop except code you write, and a cap that hides the cut is a wrong catalog. | **`MUST load maxio-advanced-billing:dotnet-configuration-resilience`** |
| 4, 6 | State and interval values can arrive that the SDK does not declare; the obvious branch mishandles them. | **`MUST load maxio-advanced-billing:dotnet-models`** |
| 5 | `requestOptions` sits before the token; a positional token does not compile. | **`MUST load maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5 | Some failures of a `POST` are resent by default: a second subscription is a second bill. | **`MUST load maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | A dropped or timed-out create may have succeeded; reporting failure invites a second click that bills twice. | **`MUST load maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | The caller's own cancellation during a write arrives as a different exception family from the SDK's. | **`MUST load maxio-advanced-billing:dotnet-error-handling`** |
| 5 | The customer 422 body is a union with several shapes; reading one loses the others' message. | **`MUST load maxio-advanced-billing:dotnet-models`** |
| 5–7 | Naming the wrong `{Operation}Error` compiles and then never matches. | **`MUST load maxio-advanced-billing:dotnet-error-handling`** |
| 7 | `ExceptionMiddleware` writes `exception.Message`; SDK messages carry provider URLs and type names. | **`MUST load maxio-advanced-billing:dotnet-error-handling`** |
| 7 | A provider 401/403/429 passed straight through tells the shopper something false. | **`MUST load maxio-advanced-billing:dotnet-error-handling`** |
| 8 | Reading a captured request's body after the call returns throws, and a status stub does not prove connection-failure behaviour. | **`MUST load maxio-advanced-billing:dotnet-testing`** |

Repo facts that bite (from repo code read, and a scratch run of EF Core 8.0.2):

- `AddIdentity` also sets authentication defaults, so every new route needs `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`, as `CreateCatalogItemEndpoint` does, with no role.
- Scoped services reach an endpoint as route-lambda parameters, not constructor parameters.
- The token's name claim keeps the casing the user typed at login: normalize it before deriving a reference.
- `ApplicationUser.Id` is a new GUID after every in-memory restart. A reference built from it would orphan the shopper's Maxio customer.
- EF in-memory refuses a duplicate primary key with a bare `ArgumentException`, not `DbUpdateException`; SQL Server raises `DbUpdateException`. In 50 parallel inserts of one key, one won. After a refusal the same `DbContext` keeps the failed entity tracked and its next save fails too, so give each claim operation its own scope.
- Deleting a row another context already deleted raises `DbUpdateConcurrencyException` in memory as well, so delete-then-insert is a safe takeover of a stale claim.

## 4. REQUIRED READING — load all before implementation starts

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | Step 1: registration, transport, lifetime |
| `maxio-advanced-billing:dotnet-authentication` | Step 1: credential, startup check |
| `maxio-advanced-billing:dotnet-configuration-resilience` | Steps 1, 4–6: timeouts, retries, paging, unknown outcomes, logging |
| `maxio-advanced-billing:dotnet-calling-endpoints` | Steps 4–6: every call |
| `maxio-advanced-billing:dotnet-models` | Steps 4–6: open enums, the error union, nullable fields |
| `maxio-advanced-billing:dotnet-error-handling` | Steps 4–7: catch ladder, status mapping |
| `maxio-advanced-billing:dotnet-testing` | Step 8 |

Hazard for the error boundary: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bound from `IConfiguration` section `Maxio` into a settings type validated at startup (`ValidateOnStart`); PublicApi refuses to start when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, when `Maxio:Subdomain` and `Maxio:BaseUrl` are both blank, or when `Maxio:BaseUrl` is not an absolute http/https URL. Messages name the key, never the value. The password half is the constant `x`, always set, so the SDK's own environment variables are never consulted. The PublicApi test projects need placeholder settings (`repo:tests/PublicApiIntegrationTests/appsettings.test.json`), pointing at an unroutable host |
| 2 | Secret sourcing & rotation | .NET user-secrets locally (PublicApi already has a `UserSecretsId`; loaded only in the Development environment), environment variables `Maxio__*` or the deployment's secret store elsewhere. Captured once in the singleton: a rotated key needs a restart. Accepted; not required otherwise |
| 3 | Total timeout budget | Per attempt 10 s. One budget token of 25 s, enforced in the adapter, covers a GET endpoint and the pre-write reads of the POST. Each write: 15 s, one attempt, on a token **not** linked to the client's disconnect. Each settle: up to 4 looks on its own 8 s token. Worst case: GET 25 s; POST about 71 s (25 + 2 × (15 + 8)), typically a few seconds |
| 4 | Retry decision | Reads: `MaxRetries = 2`, `Delay = 500 ms`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0, Timeout = 15 s }` on the call |
| 5 | Idempotency & ambiguous writes | No idempotency-key member on either request record; the injected `Idempotency-Key` header is not one. `CreateCustomer`: `reference`, documented unique → reconcile with `ReadCustomerByReference`. `CreateSubscription`: `reference`, uniqueness undocumented (U2) → claim first, reconcile with `FindSubscription`. Ambiguous = `SdkConnectionException` (timeouts included), an unreadable or empty 2xx, 500/502/504, or a cancelled token during the write |
| 6 | Observability | Information: subscription created or already existing (Maxio ids, plan handle). Warning: claim refused, outcome unknown, settled later, page cap hit, currency unavailable. Error: 401/403, configured family not found. Each entry names the operation and provider status; ASP.NET Core's own request and trace ids tie entries to a request. Maxio's typed error bodies in scope carry **no** correlation id, only message strings. Never log email or the raw username |
| 7 | Sensitive data | Yes: `CreateCustomer` carries name and email. `LogRequestBody` stays `false`; `LoggerFactory` is assigned from the container, which the registration extension does (setting it also disables the `MAXIO_ADVANCED_BILLING_LOG` variable). No form bodies in scope, so no deny-list additions |
| 8 | Environment selection | Scope touches only group `Production` (not `Ebb`), environment `Us`. A deployment sets `Maxio:Subdomain` for a US site. An EU-hosted site, a proxy or a mock sets `Maxio:BaseUrl`, since the allowed keys include no environment selector. The SDK declares no sandbox environment: test traffic stays off a live site because the subdomain and key both come from configuration, with no default in code or `appsettings*.json` |
| 9 | Duplicate prevention under concurrency | See DUPLICATE CLAIMS. The store is `CatalogContext`: durable on SQL Server. Under `UseOnlyInMemoryDatabase=true` claims die with the process; after a restart the pre-write reads find what an earlier run created |
| 10 | Partial results | Product listing: `isTruncated` on the plans response, set by the adapter's result type. See PAGED READS |
| 11 | Unknown outcomes | See UNKNOWN OUTCOMES. Unsettled after the re-read → claim state `Unknown`, and the POST answers 202 "pending confirmation", never a failure |
| 12 | Missing local records | `GET /api/my-subscriptions` starts at Maxio, by customer reference, never from the claim table. A claim still `Unknown` is looked up by its reference. "No subscriptions" is answered only on a 404 for the customer or an empty list from Maxio, with no unsettled claim for that shopper |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | New claim table in `CatalogContext`, primary key `customer:{customerReference}` | Primary-key refusal on `SaveChanges`, enforced by SQL Server and by EF in-memory | The claim store's `catch` around the claim insert, for `DbUpdateException` and `ArgumentException`: confirm the row exists in a fresh scope, else rethrow. The loser polls the claim for up to 10 s, then reads the customer once the claim is no longer in progress | `BillingClaimStore.TryAddAsync` (from `SubscriptionService.AcquireClaimAsync`), then `MaxioBillingGateway.CreateCustomerAsync` (from `SubscriptionService.WriteOnceAsync`, called by `EnsureCustomerAsync`) |
| `CreateSubscription` | Same table, primary key `subscription:{subscriptionReference}` | Same primary-key refusal | Same `catch`. The loser polls the claim for up to 10 s, reads `FindSubscription` only once the claim is no longer in progress (U7), and returns the winner's subscription (200), else 202 pending | `BillingClaimStore.TryAddAsync` (from `SubscriptionService.AcquireClaimAsync`), then `MaxioBillingGateway.CreateSubscriptionAsync` (from `SubscriptionService.WriteOnceAsync`, called by `SubscribeCoreAsync`) |

Claim rules:

- `customerReference` = `eshop-` + the first 32 hex characters of the SHA-256 of the normalized username. `subscriptionReference` = `{customerReference}-{productHandle}-{n}`, where `n` = 1 + the highest suffix among this customer's Maxio subscriptions with that prefix. Two racing requests compute the same `n` and collide on the key; a shopper whose subscription has ended gets a new `n` and can subscribe again.
- States: `InProgress`, `Unknown`, `Completed` (with the Maxio id: this is the user-to-subscription mapping), plus a timestamp.
- **Release** (delete) on a definite refusal: any 4xx (408 excepted) or 503 — after the 422 reconcile in U2.
- **Expiry**: an `InProgress` or `Unknown` claim older than 2 minutes is settled at the provider first; only a definite "not found" lets a caller take it over (delete, then insert).
- A `Completed` claim whose subscription Maxio no longer has is stale: take it over the same way.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`; stops on a page with fewer than 200 items; page cap 25; stops if a page adds no new product id | `IsTruncated` on the adapter's plan-list result → `isTruncated` on the `GET /api/subscription-plans` response; on the POST path, a handle missing from a truncated list is a 5xx "catalog not fully read" | `MaxioBillingGateway.GetProductsAsync` sets it; `SubscriptionPlanListEndpoint.HandleAsync` returns it; `SubscriptionService.GetOfferedPlanAsync` raises the 5xx |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | `customerReference` | `catch (BillingException)` in `SubscriptionService.WriteOnceAsync` → `SettleAsync`; if unsettled, state `Unknown` (`MarkUnknownAsync`), settled later by `EnsureCustomerAsync` on the next POST and `SettleCustomerClaimAsync` on the next GET | `CreateSubscriptionEndpointTest.SettlesWriteWhoseConnectionFailsAfterItTookEffect` (customer row), `SaysNothingWasCreatedWhenCustomerIsNotConfirmed` |
| `CreateSubscription` | `FindSubscription` | `subscriptionReference` | `catch (BillingException)` in `SubscriptionService.WriteOnceAsync` → `SettleAsync`; if unsettled, state `Unknown` (`MarkUnknownAsync`), settled later by `GetSubscriptionsCoreAsync` on the next GET and `AcquireClaimAsync` / `WriteOnceAsync` on the next POST | `CreateSubscriptionEndpointTest.SettlesWriteWhoseConnectionFailsAfterItTookEffect` (subscription row), `ReportsUnknownOutcomeAsPendingAndSettlesItLater`, `ReleasesUnknownOutcomeThatNeverTookEffect` |

Each re-read runs in the failing write's own `catch`. If it finds nothing, or fails, the claim becomes `Unknown`; the code that settles it later is the next `POST /api/subscriptions` for that plan and every `GET /api/my-subscriptions` by that shopper.

## 6. Assumptions & Blockers

**Blockers: none.**

Assumptions:

1. **One live subscription per shopper per plan.** Subscribing again to the same plan returns the existing one (200; 201 when new). Subscribing to a different plan creates a second subscription: plan changes are not in the request.
2. **Identity is the token's name claim**, normalized, as the codebase already does for `BuyerId`. If a user's login name changes, they become a new Maxio customer.
3. **Customer name and email.** `ApplicationUser` has no first or last name, and Maxio requires both. Email = the user's stored email if the user resolves, else the name claim; first name = the part before `@`; last name = a fixed `Customer`. Decided so: `SubscriberProvider.GetAsync` (email), `Subscriber` constructor (names, reference).
4. **The product handle is required in the POST body** (`planHandle`); missing → 400. `eshop-pro` is called the default subscribe target, but no allowed configuration key can carry a default, and the handle must not be hard-coded. The guide uses it as the example.
5. **An unoffered handle** answers 404, naming the handle: `SubscriptionPlanNotFoundException`, mapped in `ExceptionMiddleware.HandleExceptionAsync`.
6. **Plan currency is the site's currency** (`ReadSite`), since a product carries none. Cached in the existing `IMemoryCache`. If that read fails, plans are still returned with `currency: null` and a warning is logged. Subscriptions use their own `currency`. The site is cached for 1 hour: `MaxioBillingGateway.GetSiteAsync`.
7. **Archived products and products with no handle** are not offered. Plans that require a payment method are listed and flagged (`requiresPaymentMethod`); subscribing to one is left to Maxio, and its refusal is passed on.
8. **`GET /api/my-subscriptions` shows all the customer's subscriptions**, ended ones included with their state, not only those in the configured family.
9. **`MAXIO_ENVIRONMENT` is not bound**: the exact key list leaves it out. A US-hosted site is assumed; an EU site is reached through `Maxio:BaseUrl`.
10. **The SDK reference is a path into the plugin directory**, outside the repo. The solution builds only where the plugin sits at that path and a .NET 10 SDK is installed; the repo's GitHub workflow (`8.0.x`) and `repo:src/PublicApi/Dockerfile` (`sdk:8.0`) will not build it as they stand. Say so in the hand-over.
11. **The SDK reference goes on Infrastructure**, where the repo keeps external services; Web then compiles against it transitively but does not register it. Decided so: `Infrastructure.csproj` (`MaxioSdkProject`, overridable), registered only by `AddMaxioBilling` in PublicApi's `Program.cs`.
12. **The claim table needs a SQL Server migration**; it cannot be exercised here (no LocalDB), so only its generation and the in-memory path are verified.

## 7. Source labels

Every sheet row names the map page or map-named file it came from. `UNVERIFIED` marks what only live traffic can settle (U1–U7). `YOUR CALL — not in the map` marked an application decision; each is now settled where it stood. Repo rows were read from the file they name.
