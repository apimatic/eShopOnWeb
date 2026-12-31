# Maxio Advanced Billing - integration plan (eShopOnWeb PublicApi)

SDK root (plugin-relative): `sdk/dotnet/`. Every **source** cell below is relative to it unless it names an application file.

## 1. Scope & sequence

In scope: `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions` on `src/PublicApi`, all JWT-authenticated. Out of scope: metered usage, cancel/upgrade, storefront UI, webhooks.

| # | Step | Maxio operations |
| --- | --- | --- |
| 1 | Reference the SDK project (`dotnet add <project> reference <plugin-root>/sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`); get restore/build green | none |
| 2 | Bind `Maxio:` settings, fail fast, register the client; load secrets into user-secrets for `src/PublicApi` | none |
| 3 | Billing service behind an app interface: SDK calls, error translation, time budget | all below |
| 4 | Claim store (entity in `CatalogContext`, string primary key; add a migration for the SQL Server path) | none |
| 5 | Plans endpoint | `ProductFamilies.ListProductsForProductFamily` |
| 6 | Ensure customer (inside subscribe) | `Customers.ReadCustomerByReference`, `Customers.CreateCustomer` |
| 7 | Subscribe endpoint | 5, 6, `Customers.ListCustomerSubscriptions`, `Subscriptions.CreateSubscription`, `Subscriptions.FindSubscription` (settling) |
| 8 | My-subscriptions endpoint | `Customers.ReadCustomerByReference`, `Customers.ListCustomerSubscriptions` |
| 9 | Tests (stubbed `HttpClient`), then live sandbox smoke of the three endpoints, a repeated POST and two concurrent POSTs | all |

Repo conventions (pattern + exemplar to imitate):

| Pattern | Exemplar |
| --- | --- |
| Minimal-API `IEndpoint<...>`, scoped services taken as route-lambda parameters, `.Produces<>().WithTags()` | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Request/response classes derive `BaseRequest`/`BaseResponse`, one file each beside the endpoint | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.CreateCatalogItemRequest.cs` |
| `DuplicateException` maps to 409 | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| DI registration and config | `src/PublicApi/Program.cs` |
| EF context / in-memory switch | `src/Infrastructure/Data/CatalogContext.cs`, `src/Infrastructure/Dependencies.cs` |

Project facts that bite:

- The JWT carries only `ClaimTypes.Name` (the user name exactly as typed at authenticate) and roles (`src/Infrastructure/Identity/IdentityTokenClaimService.cs`). Name lookup at login ignores case; a Maxio reference or claim key built from the raw claim may not.
- Identity user ids are GUIDs regenerated on each in-memory restart. Do not use the id as the Maxio reference.
- `ExceptionMiddleware` writes `exception.Message` to the response. SDK exception messages name the provider URL and target types, so no SDK exception may reach it untranslated.
- The repo targets `net8.0` with central package management; `System.Text.Json` is pinned at 8.0.3 in `Directory.Packages.props`, while the SDK's `netstandard2.0` build (the one `net8.0` picks) needs 10.0.16. Expect NU1605 and raise the central version. The SDK needs the .NET 10 SDK (C# 14), so `global.json` needs `rollForward: latestMajor`.
- `tests/PublicApiIntegrationTests` boots the real `Program` via `WebApplicationFactory`; a startup fail-fast on Maxio settings breaks it unless that host is given obviously fake placeholder settings.
- The `<ProjectReference>` path is local to this machine (plugin install directory). State this in the handover.

## 2. CONTRACT SHEET

WARNING: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
WARNING: every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

Namespaces: `MaxioAdvancedBilling` (client, options, DI extension) · `.Servers` · `.Core` (`RequestOptions`) · `.Core.Configuration` · `.Core.Authentication.Basic` · `.Core.Exceptions` · `.Core.ErrorResponse` (`RawError`) · `.Errors` · `.Models` · `.Models.Enums` · `.Models.AnyOf` · `.Requests.Customers` · `.Requests.Subscriptions` · `.Requests.ProductFamilies`.

All operations: `(request, RequestOptions? requestOptions = null, CancellationToken cancellationToken = default)`, server group `Production`, Basic auth, no SDK paging helper.

| Operation (controller property) | Signature / return | Request record members | Body model fields | Response fields read | Errors | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily` | `Task<IReadOnlyList<ProductResponse>>` | `ProductFamilyId: string, required` (id, or `"handle:" + Maxio:ProductFamilyHandle`); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?` leave unset | none | `ProductResponse.Product` (required) -> `Handle (handle): string?`, `Name (name): string?`, `Description (description): string?`, `PriceInCents (price_in_cents): long?`, `Interval (interval): int?`, `IntervalUnit (interval_unit): IntervalUnit?`, `ArchivedAt (archived_at): DateTimeOffset?`, `RequireCreditCard (require_credit_card): bool?` | Case A `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError` | manual `Page`/`PerPage`; stop on a page shorter than `PerPage`; cap | `map/operations/ProductFamilies.md`; `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `Models/Product.cs`, `ProductResponse.cs` |
| `client.Customers.ReadCustomerByReference` | `Task<CustomerResponse>` | `Reference: string, required` | none | `CustomerResponse.Customer` (required) -> `Id (id): int?`, `Reference (reference): string?` | Case B `ApiException<RawError>` | none | `map/operations/Customers.md`; `Models/Customer.cs` |
| `client.Customers.CreateCustomer` | `Task<CustomerResponse>` | `CreateCustomerOperationRequest { Body: CreateCustomerRequest? }` (always set it) | `CreateCustomerRequest.Customer (customer): CreateCustomer, required` -> `FirstName (first_name): string, required`, `LastName (last_name): string, required`, `Email (email): string, required`, `Reference (reference): string?` (set it; unique per customer per the method docs) | `Customer.Id` | Case A `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError`. `CustomerErrorResponseModel.Errors (errors): ErrorsCustomerErrorResponse?` (AnyOf: `TryGetCustomerError` / `TryGetListOfString` / `TryGetUnknown`) | none | `map/operations/Customers.md`; `Api/Customers.cs` remarks; `Models/CreateCustomer.cs`, `CreateCustomerRequest.cs` |
| `client.Customers.ListCustomerSubscriptions` | `Task<IReadOnlyList<SubscriptionResponse>>` | `CustomerId: int, required` | none | see Subscription fields below | Case B `ApiException<RawError>` | none (the record has no paging members) | `map/operations/Customers.md`; `Requests/Customers/ListCustomerSubscriptionsRequest.cs` |
| `client.Subscriptions.CreateSubscription` | `Task<SubscriptionResponse>` | `CreateSubscriptionOperationRequest { Body: CreateSubscriptionRequest? }` (always set it) | `CreateSubscriptionRequest.Subscription (subscription): CreateSubscription, required` -> `ProductHandle (product_handle): string?` (required unless `ProductId`), `CustomerId (customer_id): int?` (one of id / `CustomerReference (customer_reference)` / `CustomerAttributes`), `Reference (reference): string?` (our search key), `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` (leave unset, see note). Left out on purpose: payment profile / card / bank attributes, price point, components, coupons, billing dates | `SubscriptionResponse.Subscription (subscription): Subscription?` (**optional**: null-check) | Case A `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] · `TryGetRawError`. `ErrorListResponseModel.Errors (errors): IReadOnlyList<string>, required` | none | `map/operations/Subscriptions.md`; `Api/Subscriptions.cs` remarks; `Models/CreateSubscription.cs`, `CreateSubscriptionRequest.cs` |
| `client.Subscriptions.FindSubscription` | `Task<SubscriptionResponse>` | `Reference: string?` (always set it) | none | `Subscription` (nullable) | Case A `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` | none | `map/operations/Subscriptions.md`; `Errors/FindSubscriptionError.cs` |

Subscription fields read (`Models/Subscription.cs`, all nullable): `Id (id): int?` · `State (state): SubscriptionState?` · `Reference (reference): string?` · `ProductPriceInCents (product_price_in_cents): long?` (the subscribed recurring price) · `Currency (currency): string?` · `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (next charge attempt: use as next billing date) · `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` (fallback) · `CreatedAt (created_at)` · `Product (product): Product?` -> `Handle`, `Name`, `Interval`, `IntervalUnit`, `PriceInCents`.

### Enum values needed

| Enum (`Models/Enums/`) | Values | Note |
| --- | --- | --- |
| `SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup` | open string enum; `.Value` is the wire string |
| `IntervalUnit` | `Day`, `Month` | open string enum |
| `CollectionMethod` | `Automatic`, `Remittance`, `Prepaid`, `Invoice` | docs: Relationship Invoicing sites use `remittance`/`automatic`/`prepaid`; legacy sites `invoice`/`automatic` |

`UNVERIFIED` directives:

- **Signup without a payment method (settled live).** With `PaymentCollectionMethod` unset the sandbox answered 422 "No payment method was on file for the $299.00 balance"; with `CollectionMethod.Remittance` the create returned 201 and state `active`. `MaxioBillingGateway.CreateSubscriptionAsync` always sends `Remittance`, so subscriptions are billed by invoice. A legacy (non Relationship Invoicing) site would need `Invoice` instead.
- **Customer lookup miss (settled live).** `ReadCustomerByReference` returned no customer for a new user and the flow created one; only `NotFound` is treated as a miss (`MaxioBillingGateway.FindCustomerIdAsync`).
- **`handle:` path value (settled live).** `product_families/handle%3A{handle}/products.json` returned 200; no id lookup is needed.
- **Subscription `Reference` uniqueness** is not stated anywhere read. Do not rely on it to reject duplicates; use it only as a search key, with a fresh value per claim.

### Client construction, auth, server (source: `sdk-map.md`; `MaxioAdvancedBillingClientOptions.cs`; `ServiceCollectionExtensions.cs`; `Servers/ProductionOptions.cs`; `Core/UriFactory.cs`)

- DI: `services.AddMaxioAdvancedBillingClient(options => { ... })` returns `IHttpClientBuilder`; it registers a singleton client over a named `HttpClient` with infinite `HttpClient.Timeout`, and fills `Logging.LoggerFactory` from the container.
- Auth: `options.BasicAuth = new BasicAuthCredentials { Username = <Maxio:ApiKey>, Password = "x" }`.
- Environment: `options.Environment = ServerEnvironment.Us` (SDK default; the other member is `Eu`).
- Site: `options.Server.Production.Us.Site = <Maxio:Subdomain>`. The default is the literal `"subdomain"`, so a missed assignment calls the wrong host.
- Override: when `Maxio:BaseUrl` is set, `options.Server.Production.Us.BaseUrl = <Maxio:BaseUrl>`. Decision: used verbatim, not trimmed (`MaxioServiceCollectionExtensions.Configure`).
- Tuning: `options.Timeout` (per attempt), `options.Retry = new RetryOptions { MaxRetries = ... }`, per call `new RequestOptions { MaxRetries = 0 }`.
- Server group `Ebb` is not touched.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The `planHandle` accepted by subscribe must be the `Handle` of a non-archived product that the plans listing returned for the configured family | `Subscriptions.CreateSubscription` <- `ProductFamilies.ListProductsForProductFamily` | `SubscriptionService.SubscribeAsync`, against `GetPlansAsync`, before any claim or write; unknown handle -> 400, no Maxio write |

The customer identity is never caller-supplied: it comes from the token only.

## 3. Trap notes

| Step | Hazard | Pointer |
| --- | --- | --- |
| 2 | Client lifetime and the two option objects (environment versus server) are captured at different times; a wrong registration silently ignores the override | MUST load `maxio-advanced-billing:dotnet-client-initialization` |
| 2 | A missing or blank credential part does not fail where you expect it to, and an unset option can be filled from an environment variable you did not intend | MUST load `maxio-advanced-billing:dotnet-authentication` |
| 3 | What `Timeout` actually bounds, and what your caller can wait in total | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 3 | Which writes the SDK may resend on its own, and what the auto-sent idempotency header is worth | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 3 | SDK logging is on by default under DI; request bodies here carry personal data | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 3 | Exception types that are not `ApiException<TError>` escape a typed ladder, and the case A / case B split differs across the operations in scope | MUST load `maxio-advanced-billing:dotnet-error-handling` |
| 5 | The plans read does not page itself; how a short or capped result is reported | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 5-8 | Optional response members read `null`; open enums are not C# enums | MUST load `maxio-advanced-billing:dotnet-models` |
| 6-7 | How request records and body envelopes nest, and where the cancellation token goes | MUST load `maxio-advanced-billing:dotnet-calling-endpoints` |
| 6-7 | A write whose connection, budget or response fails may still have landed | MUST load `maxio-advanced-billing:dotnet-configuration-resilience` |
| 9 | Stubbing the SDK, faking a dropped connection, and asserting the number of upstream sends | MUST load `maxio-advanced-billing:dotnet-testing` |

## 4. REQUIRED READING

Load all of these before implementation starts.

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | step 2 |
| `maxio-advanced-billing:dotnet-authentication` | step 2 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | steps 5-8 |
| `maxio-advanced-billing:dotnet-models` | steps 5-8 |
| `maxio-advanced-billing:dotnet-error-handling` | steps 3, 5-8 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | steps 2, 3, 5-7 |
| `maxio-advanced-billing:dotnet-testing` | step 9 |

Hazard row (always): a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind section `Maxio` with exactly `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`. Host start fails (naming the key, never the value) when `ApiKey` or `ProductFamilyHandle` is blank, or when both `Subdomain` and `BaseUrl` are blank. The password is the constant `x`. Always assign `BasicAuth` from the bound value, so the SDK's env fallback is never the source. |
| 2 | Secret sourcing and rotation | `dotnet user-secrets set` on `src/PublicApi` (it already has a `UserSecretsId`), values taken from the environment variables named in the task; production supplies the same keys through configuration (for example `Maxio__ApiKey`). Options are built once at first resolve, so rotation needs a restart. No rotation without restart is required. |
| 3 | Total timeout budget | 30 s of Maxio time per inbound request, enforced by one linked `CancellationTokenSource` in the billing service; `options.Timeout` = 10 s per attempt. Settling an unknown write uses its own fresh 10 s token, not the spent or client-cancelled one. Write calls are not tied to client disconnect. |
| 4 | Retry decision | Reads: client `MaxRetries = 2`. `CreateCustomer` and `CreateSubscription`: `new RequestOptions { MaxRetries = 0 }` on the call. |
| 5 | Idempotency and ambiguous writes | Neither write has an idempotency-key member. `CreateCustomer`: the key is `Reference` (provider allows one customer per reference); reconcile with `ReadCustomerByReference`. `CreateSubscription`: no provider key; local claim plus pre-create `ListCustomerSubscriptions` check, reconciled with `FindSubscription` by the claim's reference. |
| 6 | Observability | Information: created/reused customer and subscription (Maxio ids, plan handle, the request's `CorrelationId()`). Warning: provider 4xx with status and `errors` strings. Error: 5xx, transport, deserialization, unknown outcome, with operation and status. The error models in scope declare no provider correlation id, so only our own is logged. Never log email, name or API key. |
| 7 | Sensitive data | Customer body carries name and email. `LogRequestBody` and header logging stay off; `LoggerFactory` comes from the host (DI fills it). Bodies are JSON, so there is no form deny-list to extend. No card or bank data is sent. |
| 8 | Environment selection | Group `Production` only, `ServerEnvironment.Us`, host from `Maxio:Subdomain`, or `Maxio:BaseUrl` when set (this also serves a differently hosted site without a new key). The SDK has no sandbox environment: separation is by which site's subdomain and key are configured (development uses the sandbox site's). Automated tests use a stub handler and never reach the network. |
| 9 | Duplicate prevention under concurrency | Claim rows in `CatalogContext` with a primary key; see DUPLICATE CLAIMS. With the in-memory provider, claims hold within one process run; after a restart the provider reads (customer by reference, subscriptions by customer) still prevent a re-create. |
| 10 | Partial results | Plans response carries `IsTruncated`; see PAGED READS. |
| 11 | Unknown outcomes | Settled in the write's own catch; otherwise the claim stays `Unknown` and the next subscribe for that key re-reads the provider before anything else. See UNKNOWN OUTCOMES. |
| 12 | Missing local records | Reads start from the token identity, not a local row. `my-subscriptions`: `ReadCustomerByReference`; a miss returns an empty list and creates nothing. Claims are never needed to read. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `CatalogContext.SubscriptionClaims`, key `subscribe:{reference}` (one claim per shopper covers both writes) | primary key on `ClaimKey` | `EfSubscriptionClaimStore.TryAddAsync` catch (`DbUpdateException` or `ArgumentException`) -> 409 while in progress | `SubscriptionService.AcquireClaimAsync` (claim), then `SubscriptionService.EnsureCustomerAsync` -> `MaxioBillingGateway.CreateCustomerAsync` |
| `CreateSubscription` | same claim row, holding the new subscription reference before the call | primary key on `ClaimKey` | `EfSubscriptionClaimStore.TryAddAsync` catch -> 409 while in progress; a later repeat gets the provider's live subscription (200) | `SubscriptionService.AcquireClaimAsync` (claim), then `SubscriptionService.CreateSubscriptionAsync` -> `MaxioBillingGateway.CreateSubscriptionAsync` |

Claim rules (as implemented):

- Order: claim -> SDK call -> record. The claim is deleted as soon as the outcome is known, success or refusal (`SubscriptionService.FinishClaimAsync`); there is no completed-claim state, because the provider is re-read on every subscribe.
- Duplicate key: `DbUpdateException` on a relational store, `ArgumentException` in memory (pinned by `OnlyOneOfManySimultaneousClaimsWins`). Each store call uses its own context.
- Exit: an in-progress claim older than 2 minutes, or an unknown one older than 1 minute, is taken over using the `Version` concurrency token (`SubscriptionService.AcquireClaimAsync`).
- Decision: one live subscription per shopper within the configured family. The same plan returns it (200), a different plan is refused (409). `Canceled`, `Expired`, `FailedToCreate` and `TrialEnded` do not block; a null or unrecognized state does (`SubscriptionService.SubscribeClaimedAsync`, `MaxioBillingGateway.IsLive`).
- On `CreateCustomer` 422 the reference is re-read before reporting an error (`SubscriptionService.EnsureCustomerAsync`).

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` (`PerPage = 200`) | 10 pages | `IsTruncated: bool` on the plans response | `MaxioBillingGateway.ListPlansAsync` -> `SubscriptionPlanCatalog.IsTruncated` -> `ListSubscriptionPlansResponse.IsTruncated` |

### UNKNOWN OUTCOMES

Triggers for both rows: `SdkConnectionException` (including `SdkTimeoutException`), our own budget's `OperationCanceledException`, `ResponseDeserializationException` on a 2xx, an API error with status >= 500, and (subscription) a 2xx whose `Subscription` is null.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `Customers.ReadCustomerByReference` | the lower-cased user name sent as `Reference` | `catch` in `SubscriptionService.EnsureCustomerAsync` -> `TrySettleAsync` | `FindsACustomerThatLandedBeforeTheConnectionDropped` |
| `CreateSubscription` | `Subscriptions.FindSubscription` | the reference stored on the claim before the call | `catch` in `SubscriptionService.CreateSubscriptionAsync`; unsettled -> claim marked `Unknown` (`FinishClaimAsync`) and re-read by `AcquireClaimAsync` | `FindsASubscriptionThatLandedBeforeTheConnectionDropped`, `HoldsBackASecondCreateWhileTheOutcomeIsUnknown` |

If the re-read finds nothing or also fails: mark the claim `Unknown`, answer "outcome not yet known" (502/503, not "failed"), and let the claim rules above settle it on the next subscribe. `my-subscriptions` reads the provider directly, so a late-landing subscription shows there.

## 6. Assumptions & Blockers

Blockers: none.

Assumptions and the decisions taken:

1. Customer `Reference` is the Identity user name, lower-cased, with no prefix (`SubscriberResolver.ResolveAsync`).
2. eShopOnWeb users have no first or last name. `Email` is the Identity email (fallback: user name); first and last name are derived from the email (`SubscriberResolver.ResolveAsync`).
3. `POST /api/subscriptions` takes `planHandle` with no default; 201 when created, 200 with `alreadySubscribed` when it exists (`CreateSubscriptionEndpoint`).
4. One live subscription per shopper in the configured family (`SubscriptionService.SubscribeClaimedAsync`). Plan changes are not supported.
5. Subscriptions use invoice (`Remittance`) collection, confirmed live (`MaxioBillingGateway.CreateSubscriptionAsync`).
6. Only the four `Maxio:` keys are bound; the US hosting region is used, matching this machine's `MAXIO_ENVIRONMENT`.
7. The metered component is seeded but not part of the requested flows; nothing records usage.
8. The SDK adapter lives in its own project, `src/Infrastructure.Maxio`, so the `Web` storefront does not depend on the machine-local SDK path; interfaces and use cases are in `ApplicationCore`, the claim store in `Infrastructure`.
9. In-memory database mode loses claim rows on restart; provider reads remain the source of truth (checked live: a repeat after restart created nothing).
