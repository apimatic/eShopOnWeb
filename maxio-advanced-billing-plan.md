# Maxio Advanced Billing — subscription billing on PublicApi

SDK source paths below are relative to the SDK root, `sdk/dotnet/` inside the maxio-advanced-billing plugin; `S/` = `src/MaxioAdvancedBilling/`. App paths are relative to this repo. No secret values appear here.

## 1. Scope & sequence

| # | Step | SDK operations |
| --- | --- | --- |
| 1 | `global.json` → `rollForward: latestMajor`. Reference `S/MaxioAdvancedBilling.csproj` from `src/Infrastructure` (the SDK targets `net10.0;netstandard2.0`, `LangVersion 14`; net8.0 projects take the netstandard2.0 asset). Checked in a throwaway copy: Infrastructure, PublicApi, Web and PublicApiIntegrationTests restore and build with no NU1605 and no `Directory.Packages.props` change. | — |
| 2 | ApplicationCore: provider-neutral `IBillingGateway`, records (plan, subscription, customer), `IBillingClaimStore`, `ISubscriptionService` + `SubscriptionService` (the flow in *Subscribe flow*), entity `BillingClaim`, exceptions. No SDK type leaves Infrastructure. | — |
| 3 | Infrastructure: `BillingClaim` EF config + `DbSet` on `CatalogContext` + SQL Server migration (`dotnet ef` 8.0.2 is installed; exemplar `src/Infrastructure/Data/Config/CatalogBrandConfiguration.cs`); `EfBillingClaimStore`. | — |
| 4 | Infrastructure: `MaxioSettings` (section `Maxio`), validation on start, client registration in its own `AddMaxioBilling(...)` extension called **only** from `src/PublicApi/Program.cs`. Not in `src/Infrastructure/Dependencies.cs`: Web calls that too and must keep booting without Maxio settings. | client construction |
| 5 | Infrastructure: `MaxioBillingGateway`: one error ladder, one budget helper. | all six rows in §2 |
| 6 | PublicApi `SubscriptionEndpoints/` (exemplar `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs`): `GET api/subscription-plans`, `POST api/subscriptions`, `GET api/my-subscriptions`, all `[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]`; identity only from `ClaimsPrincipal` (`Identity.Name`). New arms in `src/PublicApi/Middleware/ExceptionMiddleware.cs`. | 1; 2-6; 2+4 |
| 7 | `BillingClaimSweeper : BackgroundService` settles unknown/abandoned claims. | 2, 6 |
| 8 | Tests: UnitTests (flow, over fakes), PublicApiIntegrationTests (HTTP pipeline + stubbed SDK transport). Then a live sandbox run. | — |

**Subscribe flow** (`SubscriptionService.SubscribeAsync(userName, planHandle)`)

1. Read the family's products; `planHandle` must be one of them (blank or unknown → 400, nothing written).
2. `customerRef` = `eshop-cust-` + first 32 hex chars of SHA-256 over the trimmed, upper-invariant user name. `ReadCustomerByReference`; if found, `ListCustomerSubscriptions`.
3. A subscription on that plan whose state is **not ended** (ended = `canceled`, `expired`, `failed_to_create`, `trial_ended`; an unrecognised state counts as live) → return it, 200.
4. `n` = 1 + the highest suffix among existing subscriptions carrying this user+plan's reference prefix (`BillingReferences.ForNextSubscription`; not a count, so a purged subscription cannot make a number repeat). `subscriptionRef` = `eshop-sub-` + 32 hex chars of SHA-256 over `USER|planHandle` + `-` + n. A resubscribe after cancellation gets a new reference, and `n` is recomputed from Maxio, so it survives a restart.
5. Claim `subscriptionRef` (insert, PK refused if held) → claim `customerRef` if no customer exists → `CreateCustomer` → record → `CreateSubscription` → record → 201.
6. Loser of the claim: poll the claim for up to 10 s, then return the winner's subscription (200), or 202 with `status: "pending"` if still unsettled.

## 2. CONTRACT SHEET

> **Signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
>
> **Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

All rows: HTTP Basic, server group `Production`, no SDK paging helper. Every signature continues `, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (`MaxioAdvancedBilling.Core.RequestOptions`: `Timeout: TimeSpan?`, `MaxRetries: int?`, …). `ApiException<T>` is `MaxioAdvancedBilling.Core.Exceptions`; `RawError` is `MaxioAdvancedBilling.Core.ErrorResponse`.

| # | Controller · signature · route | Request record + members | Body model + fields | Returns + fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | `client.ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` · GET `/product_families/{product_family_id}/products.json` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string`, **required**, "either the product family's id or its handle prefixed with `handle:`" → `"handle:" + ProductFamilyHandle`; `Page: int` = 1; `PerPage: int` = 20 (max 200); `IncludeArchived: bool?` (leave unset). Left out: date filters, `Filter`, `Include` | — | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>` → `.Product` (`product`, required) → *Product* below | **A** `ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` | manual `page`/`per_page` | `map/operations/ProductFamilies.md`; `S/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `S/Models/ProductResponse.cs` |
| 2 | `client.Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` · GET `/customers/lookup.json` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string`, **required** | — | `MaxioAdvancedBilling.Models.CustomerResponse` → `.Customer` (`customer`, required) → `Id` (`id`): `int?`, `Reference` (`reference`): `string?` | **B** `ApiException<RawError>`. Miss = 404 → absent; every other failure is an error, never "absent". 404 on a miss confirmed live | none | `map/operations/Customers.md`; `S/Models/Customer.cs` |
| 3 | `client.Customers.CreateCustomer(CreateCustomerOperationRequest request, …)` · POST `/customers.json` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (always set). No key member | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer` (`customer`): `CreateCustomer`, **required** → `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName` (`first_name`): `string` **required**; `LastName` (`last_name`): `string` **required**; `Email` (`email`): `string` **required**; `Reference` (`reference`): `string?`, **always send**. Left out: address, locale, tax/VAT identifiers, `parent_id` | as row 2 | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError`. See *422 shapes* | — | `map/operations/Customers.md`; `S/Models/CreateCustomerRequest.cs`; `S/Models/CreateCustomer.cs`; `S/Api/Customers.cs` remarks |
| 4 | `client.Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` · GET `/customers/{customer_id}/subscriptions.json` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int`, **required** (row 2's `Id`) | — | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>` → `.Subscription` (`subscription`): `Subscription?` (nullable, check it) → *Subscription* below | **B** `ApiException<RawError>` | none offered: no page parameters exist | `map/operations/Customers.md`; `S/Models/SubscriptionResponse.cs` |
| 5 | `client.Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, …)` · POST `/subscriptions.json` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (always set). No key member | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription` (`subscription`): `CreateSubscription`, **required** → `MaxioAdvancedBilling.Models.CreateSubscription` (nothing marked required). Send: `ProductHandle` (`product_handle`): `string?`, "required, unless a `product_id` is given"; `CustomerId` (`customer_id`): `int?`, "required, unless `customer_reference` or `customer_attributes` is given"; `Reference` (`reference`): `string?`, "the reference value (provided by your app) for the subscription itself"; `PaymentCollectionMethod` (`payment_collection_method`): `CollectionMethod?` (see below). Doc-named, left out: `CustomerReference` (`customer_reference`; pick one of the two), `CustomerAttributes` (would create a second customer), `ProductId`, `ProductPricePointHandle`/`Id` (default price point), payment profile/card/bank fields, `NextBillingAt`, `Components` (the metered `api-call` component), `Currency`, `AgreementAcceptance` (Maxio Payments only) | `MaxioAdvancedBilling.Models.SubscriptionResponse` as row 4 | **A** `ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] · `TryGetRawError` | — | `map/operations/Subscriptions.md`; `S/Models/CreateSubscription.cs`; `S/Api/Subscriptions.cs` remarks |
| 6 | `client.Subscriptions.FindSubscription(FindSubscriptionRequest request, …)` · GET `/subscriptions/lookup.json` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (always set) | — | as row 5 | **A** `ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404 = not found] · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `S/Errors/FindSubscriptionError.cs` |
| 7 | `client.Sites.ReadSite(RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)` (no request record) | — | — | `MaxioAdvancedBilling.Models.SiteResponse` → `.Site` (`site`, required) → `Currency` (`currency`): `string?` | **B** `ApiException<RawError>` | — | `map/operations/Sites.md`; `S/Models/Site.cs` |

Row 7 exists because `Product` carries no currency, and to choose the payment collection method. It is best-effort (`MaxRetries = 0`; any failure → `currency: null`, plans still returned), cached on success. Never hard-code USD.

**Response fields read** (all nullable; every date is `DateTimeOffset?`)

| Model | Fields | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Handle` (`handle`): `string?` · `Name` (`name`): `string?` · `Description` (`description`): `string?` · `PriceInCents` (`price_in_cents`): `long?` integer cents · `Interval` (`interval`): `int?` · `IntervalUnit` (`interval_unit`): `IntervalUnit?` · `RequireCreditCard` (`require_credit_card`): `bool?` · `ArchivedAt` (`archived_at`) · `ProductFamily` (`product_family`): `ProductFamily?` → `Handle` | `S/Models/Product.cs`, `S/Models/ProductFamily.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id` (`id`): `int?` · `Reference` (`reference`): `string?` · `State` (`state`): `SubscriptionState?` · `Product` (`product`): `Product?` (may be null) · `ProductPriceInCents` (`product_price_in_cents`): `long?` (recurring amount actually subscribed; prefer it over `Product.PriceInCents`) · `Currency` (`currency`): `string?` · `NextAssessmentAt` (`next_assessment_at`): when capture will next be tried or retried · `CurrentPeriodEndsAt` (`current_period_ends_at`): "when the next regularly scheduled attempted charge will occur" · `CancelAtEndOfPeriod` (`cancel_at_end_of_period`): `bool?` · `PaymentCollectionMethod` (`payment_collection_method`) · `CreatedAt` (`created_at`) | `S/Models/Subscription.cs` |

Next billing date returned = `NextAssessmentAt ?? CurrentPeriodEndsAt`; null when the state is ended. `next_billing_at` exists only as a *create* input, not on `Subscription`.

**Enums** (`MaxioAdvancedBilling.Models.Enums`, open string enums: static members + `.Value`)

| Enum | Member (wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` (`pending`), `FailedToCreate` (`failed_to_create`), `Trialing` (`trialing`), `Assessing` (`assessing`), `Active` (`active`), `SoftFailure` (`soft_failure`), `PastDue` (`past_due`), `Suspended` (`suspended`), `Canceled` (`canceled`), `Expired` (`expired`), `Paused` (`paused`), `Unpaid` (`unpaid`), `TrialEnded` (`trial_ended`), `OnHold` (`on_hold`), `AwaitingSignup` (`awaiting_signup`) | `S/Models/Enums/SubscriptionState.cs` |
| `IntervalUnit` | `Day` (`day`), `Month` (`month`) | `S/Models/Enums/IntervalUnit.cs` |
| `CollectionMethod` | `Automatic` (`automatic`), `Remittance` (`remittance`), `Prepaid` (`prepaid`), `Invoice` (`invoice`) | `S/Models/Enums/CollectionMethod.cs` |

The docs file `on_hold` and `suspended` under "End of Life" but say both can return to active, so this plan treats them as live for duplicate prevention.

**Payment collection method.** Settled live: with the field omitted, the site default (`automatic`) charges the first period at once and answers 422 "No payment method was on file" for a card-less signup, although the product requires no card. So it is always sent (`MaxioBillingGateway.CollectionMethodFor`): `remittance`, or `invoice` when row 7's `Site.RelationshipInvoicingEnabled` (`relationship_invoicing_enabled`: `bool?`) is `false`. Valid values per architecture: legacy Statements = `invoice`/`automatic`; Relationship Invoicing = `remittance`/`automatic`/`prepaid` (`S/Models/CreateSubscription.cs`).

**422 shapes**

| Operation | Payload | Reading it | Source |
| --- | --- | --- | --- |
| `CreateCustomer` | `MaxioAdvancedBilling.Models.CustomerErrorResponseModel.Errors` (`errors`): `MaxioAdvancedBilling.Models.AnyOf.ErrorsCustomerErrorResponse?` | union: `TryGetCustomerError(out CustomerError?)` → `.Customer` (`customer`): `string?` · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | `S/Models/AnyOf/ErrorsCustomerErrorResponse.cs`, `S/Models/CustomerError.cs` |
| `CreateSubscription` | `MaxioAdvancedBilling.Models.ErrorListResponseModel.Errors` (`errors`): `IReadOnlyList<string>`, **required** | flat message list; no codes | `S/Models/ErrorListResponseModel.cs` |

- Customer reference uniqueness **is documented** ("you can only create one customer for a given reference value"). Subscription reference uniqueness is not documented in the SDK but was confirmed live: a second create with a taken reference is refused, and the re-read returns the first subscription. It backs up the local claim; it does not replace it.
- Neither 422 has a machine-readable "duplicate reference" code. **Never match message text.** On any 422 re-read by reference (row 2 / row 6): found → that is the result; not found → a genuine rejection.
- `CreateSubscription` can also 422 with a 3-DS `action_link` (remarks). The typed model has no such member; not expected here, handle as a rejection.

**Client construction, auth, server**

| Fact | Value | Source |
| --- | --- | --- |
| Client / options | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBillingClientOptions)`; DI `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>?)` → `IHttpClientBuilder`; named client `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | `sdk-map.md`; `S/ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }` (both `required`; `x` is the documented literal, not a secret) | `sdk-map.md` *Servers & auth* |
| Environment | `options.Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (a C# enum; default `Us`) | `S/Servers/ServerEnvironment.cs` |
| Subdomain | `options.Server.Production.Us.Site = <Maxio:Subdomain>`; template `https://{site}.chargify.com`, SDK default site is the literal `"subdomain"` | `S/Servers/ProductionOptions.cs` |
| BaseUrl override | when `Maxio:BaseUrl` is non-blank: `options.Server.Production.Us.BaseUrl = <value>`. The SDK substitutes only a literal `{site}` and trims trailing `/`, then appends the operation path, so a path prefix survives. It must be on the `Us` node, the one `Environment` selects | `S/Core/Models/UrlTemplate.cs`, `S/Core/UriFactory.cs` |
| Path values | template parameters are escaped with `Uri.EscapeDataString`: `handle:x` goes out as `handle%3Ax`. A stub or fake server must match either form | `S/Core/TemplateParamsFactory.cs` |

**CROSS-OPERATION INVARIANTS**

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| `planHandle` accepted by POST must be the `Handle` of a non-archived product returned for the configured family, compared ordinally | `CreateSubscription` ← `ListProductsForProductFamily` | `SubscriptionService.SubscribeAsync`, step 1, before any claim or write. A product with a null `Handle` is not offered |

`customer_id` and both references are never caller-supplied: they come from the token's user and earlier results.

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 4 | `WebApplicationFactory` adds its configuration after `Program.cs` has started registering services; reading `Maxio:` values eagerly at registration captures the wrong ones, and the host then talks to the wrong site. **MUST load `dotnet-client-initialization`** |
| 4 | The client's DI lifetime against handler rotation and DNS changes: get it wrong and the app keeps calling a dead address until restart. **MUST load `dotnet-client-initialization`** |
| 4 | A blank API key or subdomain does not fail construction; it surfaces on a shopper's first request, or as calls to a stranger's site. **MUST load `dotnet-authentication`** |
| 4 | What `Timeout` actually bounds, and which of several "timeout" knobs a caller really experiences. **MUST load `dotnet-configuration-resilience`** |
| 5 | Which failures are resent on a POST even though POST is not in the "idempotent" list: a second create could go out unnoticed. **MUST load `dotnet-configuration-resilience`** |
| 5 | Request URLs and bodies in logs once the client is registered through DI: customer e-mail is in the `CreateCustomer` body. **MUST load `dotnet-configuration-resilience`** |
| 5 | The page loop: what a page shorter than expected means, and an unbounded loop. **MUST load `dotnet-configuration-resilience`** |
| 5 | The wrong operation's `{Operation}Error` in a `catch` compiles and never matches. **MUST load `dotnet-error-handling`** |
| 5 | Row 1's 404 body is declared as a JSON string; a 404 with any other body does not arrive as the typed error. **MUST load `dotnet-error-handling`** |
| 5 | An unreadable lookup reply looks like "no such customer", and a lookup gates a create here. **MUST load `dotnet-error-handling`** |
| 5 | Cancellation during a write leaves the same doubt as a dropped connection but arrives as a different exception. **MUST load `dotnet-error-handling`** |
| 5 | Reading an enum the SDK does not know, and comparing or printing enum values. **MUST load `dotnet-models`** |
| 5 | A union whose arm is not the one you expected (the customer 422). **MUST load `dotnet-models`** |
| 5 | Request record vs body model: `CreateCustomerOperationRequest` and `CreateCustomerRequest` differ by one word. **MUST load `dotnet-calling-endpoints`** |
| 6 | `ExceptionMiddleware`'s fallback writes `exception.Message` to the client; an SDK message contains URL and type names. **MUST load `dotnet-error-handling`** |
| 8 | Where to stub the transport so retries, error bodies and the outgoing JSON are really exercised. **MUST load `dotnet-testing`** |

**App-side facts established while planning** (not SDK)

- EF InMemory 8.0.2 refuses a duplicate PK with `System.ArgumentException` (from `SaveChanges`), not `DbUpdateException`; SQL Server raises `DbUpdateException`. Catch both. The InMemory behaviour was confirmed in a scratch program; it does honour concurrency tokens (`DbUpdateConcurrencyException`), but does not generate `rowversion`: use an app-assigned `Guid` token.
- A failed `Add` stays tracked in the scoped `CatalogContext`; detach it before anything else saves.
- The user-name claim is whatever casing was typed at login (`AuthenticateEndpoint` passes `request.Username` through), hence the normalisation in flow step 2. `ApplicationUser.Id` is regenerated on every in-memory restart, so it must not feed a reference.
- `src/PublicApi/Program.cs` adds `appsettings.test.json` after user-secrets. Put obviously fake `Maxio:` values there, with a `BaseUrl` that is not a Maxio host, so no test can reach the live site and the start-up check passes.
- `AddDbContext` is scoped: the sweeper needs its own scope.

## 4. REQUIRED READING (load all before implementing)

- `maxio-advanced-billing:dotnet-client-initialization` · step 4
- `maxio-advanced-billing:dotnet-authentication` · step 4
- `maxio-advanced-billing:dotnet-configuration-resilience` · steps 4, 5, 7
- `maxio-advanced-billing:dotnet-calling-endpoints` · step 5
- `maxio-advanced-billing:dotnet-models` · step 5
- `maxio-advanced-billing:dotnet-error-handling` · steps 5, 6
- `maxio-advanced-billing:dotnet-testing` · step 8

Hazard row: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | `MaxioSettings` binds section `Maxio`. `ValidateOnStart` refuses to boot PublicApi when `Maxio:ApiKey` or `Maxio:ProductFamilyHandle` is blank, when both `Maxio:Subdomain` and `Maxio:BaseUrl` are blank, or when `Maxio:BaseUrl` is set but not an absolute http(s) URL. Messages name the key, never the value. The password half is the constant `x`. The SDK's own `MAXIO_ADVANCED_BILLING_BASIC_AUTH_*` variables are not used: `BasicAuth` is always set in code. |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets of PublicApi (`UserSecretsId` already present), loaded from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, `MAXIO_DEFAULT_PRODUCT_FAMILY`. Elsewhere: any `IConfiguration` source (`Maxio__ApiKey`, …). Options are built once, at first resolution, and held by the singleton: rotation takes effect on restart. Accepted. |
| 3 | **Total timeout budget** | Reads: `SubscriptionService.WithinReadBudget`; writes and settle re-reads: `MaxioBillingGateway`. Per attempt 8 s. GET endpoints: one 20 s token for the whole handler, linked to `RequestAborted`, passed to every call. POST: the same 20 s for the reads before the claim; after the claim nothing is linked to `RequestAborted`; each write is one 10 s attempt, each settle re-read has an 8 s token. Worst case for one claim holder 20 + 10 + 8 + 10 + 8 = 56 s, plus waits for another holder of the customer claim. Claim lease 2 min. |
| 4 | **Retry decision, reads and writes** | Reads: `MaxRetries = 2`, `Delay` 500 ms (client-wide). `ReadSite`: 0. `CreateCustomer` and `CreateSubscription`: `RequestOptions { MaxRetries = 0, Timeout = 10 s }` on the call. |
| 5 | **Idempotency & ambiguous writes** | Neither create has a key member on its request record; the injected `Idempotency-Key` is random per call and is not a key. Reconciliation: `CreateCustomer` → `ReadCustomerByReference(customerRef)`; `CreateSubscription` → `FindSubscription(subscriptionRef)`. Both references are deterministic. |
| 6 | **Observability** | Information: subscription created / already existed (hashed reference, plan handle, Maxio ids, state). Warning: provider rejection (status, 422 messages), claim takeover, outcome unknown. Error: auth/config failure, 5xx, unreadable body. Never the e-mail. The error models carry no correlation id: log the status and our reference. |
| 7 | **Sensitive data** | `CreateCustomer` carries name and e-mail; no card or bank data in scope. `LogRequestBody` stays false; `Logging.LoggerFactory` is assigned explicitly from the container. No form bodies, so no deny-list entries. |
| 8 | **Environment selection** | Two groups, `Production` and `Ebb`; the scope touches only `Production`, on `Us` (the task's `MAXIO_ENVIRONMENT` is US). Each deployment sets `Maxio:Subdomain`, or `Maxio:BaseUrl` verbatim. The SDK declares no sandbox environment: test traffic is separated by site (sandbox subdomain + its key), and automated tests use a fake `BaseUrl` and a stubbed transport. An EU site is reached by setting `Maxio:BaseUrl`. |
| 9 | **Duplicate prevention under concurrency** | One `BillingClaims` table (`BillingClaim`, PK = `Reference`) in `CatalogContext`; both rows in DUPLICATE CLAIMS. With the in-memory provider the claim dies with the process: the live check in flow step 3 covers restarts. |
| 10 | **Partial results** | `isTruncated: bool` on the plans result and `GET api/subscription-plans` response. |
| 11 | **Unknown outcomes** | Settled in the write's own `catch`; if the re-read finds nothing or fails, the claim becomes `Unknown`, the caller gets 202 `pending` (503 when it was the customer), and `BillingClaimSweeper` settles it. See UNKNOWN OUTCOMES. |
| 12 | **Missing local records** | No read starts from a local record. `GET api/my-subscriptions` always derives `customerRef` and reads Maxio (`ReadCustomerByReference` → 404 → empty list; else `ListCustomerSubscriptions`), returning ended subscriptions too, with their state. |

**Caller-facing statuses** (new exceptions, new arms in `ExceptionMiddleware`, safe messages only)

| Case | Status |
| --- | --- |
| blank/unknown plan | 400 |
| no/invalid token | 401 |
| provider 422 not explained by an existing record | 422 with the provider's messages |
| provider 401/403, `AuthSchemeException`, family not found (404 on row 1), provider 5xx on a read, unreadable body | 502 |
| provider 429, timeout, connection failure on a read, 20 s budget spent (not the client's own disconnect) | 503 |

**DUPLICATE CLAIMS**

Claim states: `Pending` (with `LeaseExpiresAt`), `Unknown`, `Completed` (with provider id). Release = delete the row, only when nothing was sent or Maxio definitively refused (any 4xx except 408, after the 422 re-read). Take over an expired `Pending`/`Unknown` claim, or a `Completed` one that Maxio answers 404 for, only after a re-read by reference returns not-found, by updating the concurrency token; the loser gets `DbUpdateConcurrencyException`.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateSubscription` | `BillingClaims` in `CatalogContext`, key `subscriptionRef` | primary key on `Reference` | `catch` around the one `SaveChangesAsync` in `EfBillingClaimStore.TryClaimAsync`, filtered by `IsDuplicateKey` (SQL Server errors 2627/2601, or the in-memory `ArgumentException`) → null, "already claimed" | `SubscriptionService.SubscribeAsync` (`TryClaimAsync`), then `SubscriptionService.CreateSubscriptionAsync` (`IBillingGateway.CreateSubscriptionAsync`) |
| `CreateCustomer` | `BillingClaims` in `CatalogContext`, key `customerRef` (two different plans at once share it) | primary key on `Reference` | same catch in `EfBillingClaimStore`; the loser polls, then re-reads `ReadCustomerByReference` | `SubscriptionService.EnsureCustomerAsync` (`TryClaimAsync`), then `SubscriptionService.CreateCustomerAsync` (`IBillingGateway.CreateCustomerAsync`) |

**PAGED READS**

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`, stop on a page with fewer than 200 items) | 10 pages | `isTruncated = true` on the plans result and on the HTTP response | `MaxioBillingGateway.ListPlansAsync` sets `SubscriptionPlanList.IsTruncated`; `SubscriptionPlanListEndpoint.HandleAsync` passes it on |

`ListCustomerSubscriptions` offers no paging. Whether Maxio caps it is `UNVERIFIED`; as a safeguard, a claim that is already `Completed` is resolved with `FindSubscription`, not with the list.

**UNKNOWN OUTCOMES**

Triggers on both writes: `SdkConnectionException` (including `SdkTimeoutException`), a 5xx or 408, and `ResponseDeserializationException` with a 2xx status, or a 2xx whose `Subscription`/`Id` is null.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateSubscription` | `FindSubscription` | `subscriptionRef` | `catch (SdkException)` in `MaxioBillingGateway.WriteAsync` → `SettleAsync`; if still open `BillingClaim.MarkUnknown`, settled by `SubscriptionService.SettleClaimsAsync` | `SubscriptionEndpointsTest.FindsSubscriptionWhoseConfirmationWasLost`, `.ReportsPendingWhenOutcomeIsUnknownAndSettlesItLater` |
| `CreateCustomer` | `ReadCustomerByReference` | `customerRef` | same `catch` and `SettleAsync`; same later settlement | `SubscriptionEndpointsTest.FindsCustomerWhoseConfirmationWasLost` |

- Found → record `Completed`, continue as a success. Not found or re-read failed → mark `Unknown`; `CreateSubscription` answers 202 `pending`. For `CreateCustomer` the subscription was never sent, so its claim is released and the answer is 503, "not subscribed, safe to try again": 202 would promise a subscription nobody asked Maxio for.
- `BillingClaimSweeper` (every minute): each `Unknown` or lease-expired `Pending` claim is re-read by its reference. Found → `Completed`. Not found and older than the lease → delete. Re-read failed → leave for the next pass. A later POST for the same reference does the same settlement inline.
- Required tests: connection dropped after the create, re-read finds it (201, exactly one POST sent); re-read finds nothing (202, claim `Unknown`, sweeper settles it later); two concurrent POSTs → one `CreateCustomer` and one `CreateSubscription`; empty local store with a live Maxio subscription → 200, no write; canceled subscription → new reference with `-2`.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions**

1. One live subscription per user **per plan**. Holding both plans at once is allowed; plan changes, cancellation and usage reporting for the metered component are out of scope.
2. The plan is an explicit `planHandle` in the POST body and is required (400 when blank). `eshop-pro` is documented as the default target in the verification guide only: no configuration key exists for a default plan and the handle must not be hard-coded.
3. The token's user name is the shopper's e-mail and is sent as `email`. eShopOnWeb stores no name, so `first_name` = the part before `@` and `last_name` = `eShopOnWeb`, because Maxio requires both.
4. Changing a user name yields a new customer reference and therefore a new Maxio customer. eShopOnWeb has no such flow today.
5. `MAXIO_ENVIRONMENT` has no `Maxio:` key in the task, so it is not bound; `ServerEnvironment.Us` is fixed and `Maxio:BaseUrl` covers any other host.
6. Shoppers without a card are billed by invoice (see *Payment collection method* in §2).
7. References (about 45 characters, `[a-z0-9-]`) are assumed to be within Maxio's length limit; the SDK documents none; confirmed live.
8. The SDK is not on NuGet: the project reference points into this machine's plugin install. A clone without the plugin at that relative path, the existing Dockerfile and the GitHub workflow (.NET SDK 8.0.x, no plugin) cannot build until the reference is re-pointed and a .NET 10 SDK is used. State this in the hand-over.
