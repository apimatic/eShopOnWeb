# Maxio Advanced Billing plan: subscription billing on `src/PublicApi`

Task: `PHASE-BUILD.md`. SDK root for every `sdk:` source below: `sdk/dotnet/` in the maxio-advanced-billing plugin.
`map:X` = `map/operations/X.md`; `Models/…`, `Requests/…`, `Errors/…`, `Servers/…`, `Api/…` are under `src/MaxioAdvancedBilling/`.

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Reference the SDK project; make the solution build with it (see §2.7) | none |
| 2 | Bind and validate `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, `Maxio:BaseUrl`; register the SDK client from `src/PublicApi` only | none |
| 3 | ApplicationCore: billing abstraction, DTOs, exceptions. No SDK type leaves the implementing layer | none |
| 4 | Claim entity + EF configuration + migration in `CatalogContext`; claim store with insert-or-fail, take-over, complete, release | none |
| 5 | List plans: products of the configured family, paged, archived excluded; currency from the site | `ListProductsForProductFamily`, `ReadSite` |
| 6 | Subscribe, before any write: resolve the user, validate the plan against step 5's list, check payment requirement | `ListProductsForProductFamily`, `ReadSite` |
| 7 | Subscribe, ensure customer: look up by reference → claim → create → record | `ReadCustomerByReference`, `CreateCustomer` |
| 8 | Subscribe, enroll: list the customer's subscriptions → if one already blocks, return it → claim → create → record | `ListCustomerSubscriptions`, `CreateSubscription`, `FindSubscription` |
| 9 | My subscriptions: customer by reference → their subscriptions. Always read from Maxio, never from the claim table | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 10 | Endpoints `GET /api/subscription-plans`, `POST /api/subscriptions`, `GET /api/my-subscriptions`; exception mapping | none |
| 11 | Tests (stubbed transport + in-memory store), then a live sandbox run | all of the above |

No capability is missing from the map.

## 2. CONTRACT SHEET

> **WARNING 1: signatures are generated code, verbatim. Each operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.**
>
> **WARNING 2: write every SDK type fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.**

Every signature below ends with `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default` (written `…`). All use Basic auth and server group `Production`. Every operation also has a no-throw `{Operation}AsResult` sibling.

### 2.1 Operations

| Property · signature | Request record + members | Body model + fields | Response envelope → fields read | Error case | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `client.ProductFamilies.ListProductsForProductFamily(ListProductsForProductFamilyRequest request, …)` · GET `/product_families/{product_family_id}/products.json` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string`, **required** ("either the product family's id or its handle prefixed with `handle:`"); `Page: int = 1`; `PerPage: int = 20` (max 200); `IncludeArchived: bool?`. Left out: `DateField`, `Filter`, `StartDate`, `EndDate`, `StartDatetime`, `EndDatetime`, `Include` | none | `IReadOnlyList<ProductResponse>`; each `.Product` (`product`, required) → §2.2 Product | **A** `ApiException<ListProductsForProductFamilyError>`: `TryGetString(out string?)` [404] · `TryGetRawError(out RawError?)` [other] | No SDK helper. Drive `Page`/`PerPage` yourself; an empty page means the end | map:ProductFamilies · `Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs` · `Api/ProductFamilies.cs` |
| `client.Sites.ReadSite(…)` (no request record) | none | none | `SiteResponse.Site` (`site`, required) → `Currency (currency): string?`, `RelationshipInvoicingEnabled (relationship_invoicing_enabled): bool?`, `DefaultPaymentCollectionMethod (default_payment_collection_method): string?`, `Test (test): bool?` | **B** `ApiException<RawError>` | none | map:Sites · `Models/Site.cs`, `Models/SiteResponse.cs` |
| `client.Customers.ReadCustomerByReference(ReadCustomerByReferenceRequest request, …)` · GET `/customers/lookup.json?reference=` ("Returns a customer by their unique reference ID. It will return a single match.") | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string`, **required** | none | `CustomerResponse.Customer` (`customer`, required) → `Id (id): int?`, `Reference (reference): string?` | **B** `ApiException<RawError>` | none | map:Customers · `Api/Customers.cs` · `Models/CustomerResponse.cs`, `Models/Customer.cs` |
| `client.Customers.CreateCustomer(CreateCustomerOperationRequest request, …)` · POST `/customers.json` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: CreateCustomerRequest?` (nullable, but always send it) | `MaxioAdvancedBilling.Models.CreateCustomerRequest`: `Customer (customer): CreateCustomer`, **required**. `MaxioAdvancedBilling.Models.CreateCustomer`: `FirstName (first_name): string`, `LastName (last_name): string`, `Email (email): string`, all **required**; `Reference (reference): string?`, always send. Left out: address, phone, locale, tax and VAT fields, `CcEmails`, `Organization`, `ParentId`, `SalesforceId`, `BrandingThemeId` | `CustomerResponse.Customer` → as above | **A** `ApiException<CreateCustomerError>`: `TryGetCustomerErrorResponseModel(out CustomerErrorResponseModel?)` [422] · `TryGetRawError` [other] | none | map:Customers · `Api/Customers.cs` remarks · `Models/CreateCustomer.cs` |
| `client.Customers.ListCustomerSubscriptions(ListCustomerSubscriptionsRequest request, …)` · GET `/customers/{customer_id}/subscriptions.json` ("Lists all subscriptions that belong to a customer") | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int`, **required** | none | `IReadOnlyList<SubscriptionResponse>`; each `.Subscription` (`subscription`) is **nullable** → §2.2 Subscription | **B** `ApiException<RawError>` | none, and no page inputs exist | map:Customers · `Api/Customers.cs` |
| `client.Subscriptions.CreateSubscription(CreateSubscriptionOperationRequest request, …)` · POST `/subscriptions.json` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: CreateSubscriptionRequest?` (nullable, but always send it) | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest`: `Subscription (subscription): CreateSubscription`, **required** → §2.3 | `SubscriptionResponse.Subscription` (**nullable**) → §2.2 | **A** `ApiException<CreateSubscriptionError>`: `TryGetErrorListResponseModel(out ErrorListResponseModel?)` [422] · `TryGetRawError` [other] | none | map:Subscriptions · `Api/Subscriptions.cs` remarks · `Models/CreateSubscription.cs` |
| `client.Subscriptions.FindSubscription(FindSubscriptionRequest request, …)` · GET `/subscriptions/lookup.json?reference=` ("Finds a subscription by its reference") | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string?` (nullable, but always send it) | none | `SubscriptionResponse.Subscription` (**nullable**) → §2.2 | **A** `ApiException<FindSubscriptionError>`: `TryGetNoContent(out RawError?)` [404] · `TryGetRawError` [other] | none | map:Subscriptions · `Errors/FindSubscriptionError.cs` |

### 2.2 Response fields read (all nullable; a missing one is never an exception)

| Model | Fields | Source |
| --- | --- | --- |
| `MaxioAdvancedBilling.Models.Product` | `Handle (handle): string?` · `Name (name): string?` · `Description (description): string?` · `PriceInCents (price_in_cents): long?` (integer cents) · `Interval (interval): int?` · `IntervalUnit (interval_unit): IntervalUnit?` · `ArchivedAt (archived_at): DateTimeOffset?` · `RequireCreditCard (require_credit_card): bool?` ("whether a payment profile is required … for customers wishing to sign up on this product") · `ProductFamily (product_family): ProductFamily?` → `Handle (handle): string?`. **There is no currency field on a product**; it comes from `Site.Currency` | `Models/Product.cs`, `Models/ProductFamily.cs` |
| `MaxioAdvancedBilling.Models.Subscription` | `Id (id): int?` · `Reference (reference): string?` · `State (state): SubscriptionState?` · `ProductPriceInCents (product_price_in_cents): long?` (recurring amount actually subscribed; may differ from the product's current price) · `Currency (currency): string?` · `NextAssessmentAt (next_assessment_at): DateTimeOffset?` (when payment capture will be tried) · `CurrentPeriodEndsAt (current_period_ends_at): DateTimeOffset?` · `CreatedAt (created_at): DateTimeOffset?` · `CancelAtEndOfPeriod (cancel_at_end_of_period): bool?` · `Product (product): Product?` (**null** for subscriptions with no product, per the list remarks) · `Customer (customer): Customer?` | `Models/Subscription.cs` |
| `MaxioAdvancedBilling.Models.CustomerErrorResponseModel` | `Errors (errors): ErrorsCustomerErrorResponse?` in `MaxioAdvancedBilling.Models.AnyOf`: `TryGetCustomerError(out CustomerError?)` → `Customer (customer): string?` · `TryGetListOfString(out IReadOnlyList<string>?)` · `TryGetUnknown(out JsonElement)` | `Models/AnyOf/ErrorsCustomerErrorResponse.cs` |
| `MaxioAdvancedBilling.Models.ErrorListResponseModel` | `Errors (errors): IReadOnlyList<string>`, **required** | `Models/ErrorListResponseModel.cs` |

Next billing date shown to the user = `NextAssessmentAt`, else `CurrentPeriodEndsAt`; null for an ended state. Price = `ProductPriceInCents`, else `Product.PriceInCents`.

### 2.3 `CreateSubscription` body: fields sent

The model marks nothing `required`; these are what the endpoint's prose ties to acceptance.

| Field (wire): type | Send | Why / source |
| --- | --- | --- |
| `ProductHandle (product_handle): string?` | always; the handle as Maxio returned it, not as the caller typed it | "Required, unless a `product_id` is given instead"; the docs recommend the handle. `Models/CreateSubscription.cs` |
| `CustomerId (customer_id): int?` | always, from step 7 | One of `customer_id`, `customer_reference`, `customer_attributes` is required. Never `customer_attributes` here: it creates a second customer |
| `Reference (reference): string?` | always; deterministic (§2.6) | "The reference value (provided by your app) for the subscription itself" |
| `PaymentCollectionMethod (payment_collection_method): CollectionMethod?` | always: `CollectionMethod.Remittance` when `Site.RelationshipInvoicingEnabled` is true or null; `CollectionMethod.Invoice` when it is false | Documented valid sets: legacy Statements = `invoice`, `automatic`; Relationship Invoicing = `remittance`, `automatic`, `prepaid`. No card is collected, and the prose says initial charges are assessed at creation and "if the card cannot be successfully charged, the subscription will not be created". Whether `automatic` with no card would be accepted is `UNVERIFIED`; sending an invoice-style method removes the dependency |
| `AdditionalProperties` | nothing | |

Doc-named fields left out on purpose: `product_id`, both price-point fields (default price point applies), `customer_reference`, `customer_attributes`, every payment-profile/card/bank field, `next_billing_at` and `initial_billing_at` (they defer billing), `currency` (site default applies), `components`, `coupon_codes`, `calendar_billing`, `agreement_acceptance` (Maxio Payments only), `receives_invoice_emails` (default True: Maxio may email the customer address; the create model types it `string?`, the response `bool?`). The `api-call` metered component is out of scope.

### 2.4 Documented reference and payment semantics

| Fact | Consequence | Source |
| --- | --- | --- |
| Customer: "you can only create one customer for a given reference value"; "If provided, the `reference` value must be unique" | A duplicate customer create is refused (422). After **any** 422, re-read by reference before calling it a failure; do not parse message text to decide | `Api/Customers.cs` `CreateCustomer` remarks |
| Subscription `reference`: **uniqueness is documented nowhere in the SDK** | `UNVERIFIED`. Do not rely on Maxio to refuse a second subscription; the local claim is the only guard | `Models/CreateSubscription.cs`, `Api/Subscriptions.cs` |
| What `FindSubscription` returns if two subscriptions shared a reference is undocumented | Never reuse a reference; §2.6 gives each re-subscription a new one | `Api/Subscriptions.cs` |
| Not-found status of `ReadCustomerByReference` is undocumented (Case B) | `UNVERIFIED`. Only HTTP 404 means "no customer"; any other status, or an unreadable body, is a failure, never "none" | map:Customers |
| The 404 arm of the product list is parsed as a JSON string | `UNVERIFIED` that the live body is one. A 404 with another shape arrives as `ResponseDeserializationException` with `StatusCode` 404; treat both as "configured family not found", which is a server misconfiguration, not the caller's error | `Errors/ListProductsForProductFamilyError.cs` |
| Payment information "may be required … depending on the options for the Product" | A product with `RequireCreditCard == true` cannot be subscribed here, because no card is captured. Refuse before the write; mark it in the plan list | `Api/Subscriptions.cs` remarks |
| 422 can also mean a 3DS post-authentication flow with an `action_link` | Not reachable without a payment method; treated as an ordinary refusal | same |

### 2.5 Enums needed

Classes over strings in `MaxioAdvancedBilling.Models.Enums`, not C# enums.

| Enum | Values (C# → wire) | Source |
| --- | --- | --- |
| `SubscriptionState` | `Pending` pending · `FailedToCreate` failed_to_create · `Trialing` trialing · `Assessing` assessing · `Active` active · `SoftFailure` soft_failure · `PastDue` past_due · `Suspended` suspended · `Canceled` canceled · `Expired` expired · `Paused` paused · `Unpaid` unpaid · `TrialEnded` trial_ended · `OnHold` on_hold · `AwaitingSignup` awaiting_signup | `Models/Enums/SubscriptionState.cs` |
| `CollectionMethod` | `Automatic` automatic · `Remittance` remittance · `Prepaid` prepaid · `Invoice` invoice | `Models/Enums/CollectionMethod.cs` |
| `IntervalUnit` | `Day` day · `Month` month | `Models/Enums/IntervalUnit.cs` |

"Already subscribed" rule: a subscription **blocks** a new one unless its state is `Canceled`, `Expired`, `FailedToCreate` or `TrialEnded`. `OnHold` and `Suspended` block: the docs list them as end-of-life but say both can return to active. A null or undeclared state blocks. A create that returns `FailedToCreate` is a refusal, not a success.

### 2.6 References (application-side, forced by the facts above)

| Item | Decision |
| --- | --- |
| User key | Decided (`MaxioReferences.UserKey`, `CurrentSubscriber.GetUserAsync`): SHA-256 of the upper-cased user **name** (32 hex chars), after confirming through `UserManager<ApplicationUser>` that the user still exists. **Not the Identity user id**: with `UseOnlyInMemoryDatabase=true` `src/Infrastructure/Identity/AppIdentityDbContextSeed.cs` creates new users, with new generated ids, on every start, so an id-based reference loses the customer at each restart. The user name is what the token carries, is unique in Identity, is never changed by the code (only `SetEmailAsync` is called), and is already this codebase's `BuyerId` convention for baskets and orders. Hashing keeps an email address out of references. Cost: a deleted account re-registered under the same name inherits the old billing customer |
| Customer reference | `eshop-cus-{userKey}` |
| Subscription reference | `eshop-sub-{first 32 hex of SHA-256(userKey + "\|" + product handle)}-{n}`, where `n` = 1 + the highest `n` among this customer's subscriptions from `ListCustomerSubscriptions` whose reference has this prefix. It is derived from Maxio's data, so it survives a wiped local store; two concurrent callers compute the same `n` and collide on the same claim key |
| Maximum reference length | `UNVERIFIED`, documented nowhere. The forms above stay under 60 characters |

### 2.7 Client construction, auth, server

| Fact | Value | Source |
| --- | --- | --- |
| Client / options / DI | `MaxioAdvancedBilling.MaxioAdvancedBillingClient` · `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions` · `services.AddMaxioAdvancedBillingClient(Action<MaxioAdvancedBillingClientOptions>?)` returns `IHttpClientBuilder`; named client `MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName` | sdk-map · `ServiceCollectionExtensions.cs` |
| Auth | `options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials { Username, Password }`, both `required`. Username = the API key (`Maxio:ApiKey`); password = the literal `x` | `MaxioAdvancedBillingClientOptions.cs` |
| Environment | `options.Environment`: `MaxioAdvancedBilling.Servers.ServerEnvironment.Us` (default) or `.Eu` (only for accounts on EU hosting) | `Servers/ServerEnvironment.cs` |
| Hosts, group `Production` | Us `https://{site}.chargify.com`; Eu `https://{site}.ebilling.maxio.com` | `Servers/ProductionOptions.cs` |
| Subdomain | `options.Server.Production.Us.Site` (default is the literal `"subdomain"`, so an unset value calls a wrong host rather than failing) | same |
| Verbatim base URL | `options.Server.Production.Us.BaseUrl = Maxio:BaseUrl`. The SDK replaces `{site}` only if the string contains it, trims trailing `/`, then appends `/` + the route; a path prefix in the value is kept. It must be set on the environment that is selected | `Core/Models/UrlTemplate.cs`, `Core/UriFactory.cs` |
| Group `Ebb` | `https://events.chargify.com/{site}`; no operation in scope uses it | sdk-map |
| Per-call options | `MaxioAdvancedBilling.Core.RequestOptions { MaxRetries: int?, Timeout: TimeSpan?, LogLevel, Headers, Hooks }` | `Core/RequestOptions.cs` |
| Namespaces for errors | `ApiException<T>` and the `SdkException` family: `MaxioAdvancedBilling.Core.Exceptions`; `RawError`: `MaxioAdvancedBilling.Core.ErrorResponse`; `{Operation}Error`: `MaxioAdvancedBilling.Errors` | sdk-map |
| SDK project | `src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj`, targets `net10.0;netstandard2.0`, `LangVersion 14`, so a net8.0 app uses the netstandard2.0 build and the .NET 10 SDK must compile it. It brings `System.Text.Json` 10.0.16 and `Microsoft.Extensions.*` 10.0.8 transitively, above this repo's central pins. The plugin folder has its own `Directory.Packages.props`; do not edit it. If a project that references the billing implementation ever gets NU1605, raise that pin centrally | the csproj, `Directory.Packages.props` |

### 2.8 CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| The plan handle a caller posts must be one of the non-archived products this app lists for the configured family; existing somewhere on the site is not enough | `CreateSubscription` ← `ListProductsForProductFamily` (`handle:` + `Maxio:ProductFamilyHandle`, all pages) | The billing service's subscribe method, by an ordinal match against the same plan list `GET /api/subscription-plans` returns, before any claim or write. Unknown handle → 4xx. If the list was cut short and the handle is absent → a server-side failure, not "unknown plan" |
| The chosen product must not require a payment method (`RequireCreditCard != true`) | `CreateSubscription` ← `ListProductsForProductFamily` | Same member, same point |
| `customer_id` must be the customer whose reference belongs to the token's user; a customer id is never accepted from the caller | `CreateSubscription`, `ListCustomerSubscriptions` ← `ReadCustomerByReference` / `CreateCustomer` | The billing service's ensure-customer member; the request DTO has no customer or user field |
| The collection method sent must be valid for the site's invoicing architecture | `CreateSubscription` ← `ReadSite` | The member that builds the create body |

### 2.9 Repo conventions to imitate

| Pattern | Exemplar |
| --- | --- |
| Endpoint class (`IEndpoint<IResult, …>`), JWT `[Authorize]`, request/response in sibling files, `BaseRequest`/`BaseResponse`. Scoped services come in as route-lambda parameters, not constructor parameters | `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` |
| Entity configuration | `src/Infrastructure/Data/Config/BasketConfiguration.cs` |
| Error → JSON body (`ErrorDetails`). ⚠ its fallback arm writes `exception.Message` to the caller, so every billing exception needs its own arm with a safe message | `src/PublicApi/Middleware/ExceptionMiddleware.cs` |
| Test-only configuration | `tests/PublicApiIntegrationTests/appsettings.test.json` (`Program.cs` loads it after user-secrets and re-adds environment variables last) |

## 3. Trap notes

| Step | Hazard |
| --- | --- |
| 2 | The registration captures its options and transport in a way that affects DNS changes, secret rotation and which services the callback may use. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| 2 | A blank credential, a missing one and a wrong one each fail at a different moment, and one of them only in production. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| 2 | What `Timeout` actually bounds, and what the defaults add up to for a request that makes six calls. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 2 | Logging may already be on; what the SDK masks and what it prints verbatim are not symmetrical. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 5 | `Page`/`PerPage` calls have no stop condition of their own, and `[Maximum]`/`[Minimum]` attributes may not do what they look like. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** and **`maxio-advanced-billing:dotnet-models`** |
| 5–9 | Building the nested request records and passing per-call options in the right argument position. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| 5–9 | State and interval enums are open: a value the SDK does not know can arrive, and comparing or switching on them the C#-enum way misbehaves. **MUST load `maxio-advanced-billing:dotnet-models`** |
| 7, 8 | Some statuses are resent on a POST even though POST looks excluded from retries; the cost is a second customer or subscription. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| 7, 8 | A caller disconnecting mid-write, a dropped connection, a timeout, a 5xx and an unreadable 2xx reach your code as different exception types, and each leaves the write's outcome open. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 7, 8 | Catching the wrong `{Operation}Error` compiles and never matches; the lookup and the create use different error types. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 10 | Which provider statuses are the caller's fault, and what leaks if an SDK message reaches the response. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| 11 | Where to cut in a fake transport, and how to make retries and connection failures testable without real waiting. **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. REQUIRED READING (load all before implementation starts)

| Skill | Governs |
| --- | --- |
| `maxio-advanced-billing:dotnet-client-initialization` | Step 2 |
| `maxio-advanced-billing:dotnet-authentication` | Step 2 |
| `maxio-advanced-billing:dotnet-configuration-resilience` | Steps 2, 5, 7, 8 |
| `maxio-advanced-billing:dotnet-calling-endpoints` | Steps 5–9 |
| `maxio-advanced-billing:dotnet-models` | Steps 5–9 |
| `maxio-advanced-billing:dotnet-error-handling` | Steps 5–10 |
| `maxio-advanced-billing:dotnet-testing` | Step 11 |

Hazard for `dotnet-error-handling`: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | **Credential fail-fast** | `Maxio:ApiKey` is bound from `IConfiguration` and set on `BasicAuth` in code; the password is the constant `x`. Options are validated at host start (validate-on-start) and the host refuses to start when: `Maxio:ApiKey` is missing or blank; `Maxio:ProductFamilyHandle` is missing or blank; `Maxio:Subdomain` is missing or blank while `Maxio:BaseUrl` is not set, or is not a single DNS label; `Maxio:BaseUrl` is set but is not an absolute http/https URL. Messages name the key, never the value. Only `src/PublicApi` registers this, so `src/Web` still starts without it. Existing PublicApi tests need placeholder, non-secret values in `appsettings.test.json` |
| 2 | **Secret sourcing & rotation** | Development: .NET user-secrets on `src/PublicApi` (it already has a `UserSecretsId`). Deployed: any `IConfiguration` provider supplying the same keys. The SDK options are built once, on first resolution, and held in the singleton client; a rotated key takes effect on restart. Restart-based rotation is accepted |
| 3 | **Total timeout budget** | Per attempt 10 s for reads, 15 s for writes. Whole-request deadline enforced in one place in the billing service: 15 s for the two GET endpoints; 30 s for all reads of a subscribe. Each write then runs under its own 15 s bound plus a 5 s settling bound, neither tied to the caller's disconnect. Worst case for a subscribe: 70 s; typical, a few seconds |
| 4 | **Retry decision, reads and writes** | Client default `MaxRetries = 2` with a 500 ms base delay, used by all reads. `CreateCustomer` and `CreateSubscription` pass `MaxRetries = 0` on the call |
| 5 | **Idempotency & ambiguous writes** | `CreateCustomer`: key = `Reference`, documented unique at Maxio; reconcile with `ReadCustomerByReference`. `CreateSubscription`: no key with documented uniqueness; `Reference` is only a lookup handle, so the local claim prevents duplicates and `FindSubscription` reconciles. The `Idempotency-Key` header the SDK adds is a fresh GUID per call and is not relied on |
| 6 | **Observability** | Information: customer created, subscription created, existing subscription returned (Maxio ids and our reference only). Warning: claim conflict, take-over, unknown outcome, 422 with Maxio's error strings. Error: 401/403, family not found, unreadable body. The in-scope error models carry no correlation id (`errors` only), so log our reference, the HTTP status and the request's `CorrelationId()` |
| 7 | **Sensitive data** | Yes: `CreateCustomer` carries name and email. `LogRequestBody` stays false; `LoggerFactory` is assigned explicitly from the container so the SDK's log environment variable has no effect. No form bodies in scope, so no deny-list change. Do not log the user name or email beside billing events. No card or bank field is ever sent |
| 8 | **Environment selection** | Only group `Production` is used; `Ebb` is untouched. Each deployment sets `Maxio:Subdomain` (host `https://{subdomain}.chargify.com`, environment `Us`) or `Maxio:BaseUrl`. Decided (`MaxioServiceCollectionExtensions.Configure`): the task says "exactly these keys", so **no fifth key**: fix `ServerEnvironment.Us` and reach an EU site through `Maxio:BaseUrl` = `https://{subdomain}.ebilling.maxio.com`. The SDK declares no sandbox environment; a sandbox is a separate site with its own subdomain and key. Test traffic is kept off live by those two values, by stubbed transport in automated tests, and by checking `Site.Test == true` in the manual run |
| 9 | **Duplicate prevention under concurrency** | See DUPLICATE CLAIMS |
| 10 | **Partial results** | Plan list: `IsTruncated` on the service result and on the endpoint response |
| 11 | **Unknown outcomes** | See UNKNOWN OUTCOMES |
| 12 | **Missing local records** | No read starts from the claim table. `GET /api/my-subscriptions` finds the customer at Maxio by reference; 404 there → empty list. Subscribe with no claim row (store wiped) finds the customer by reference and existing subscriptions by listing, before claiming. A claim marked completed whose object Maxio answers 404 for (site changed or data cleared) is taken over, not trusted |

### DUPLICATE CLAIMS

Store: one new table in `CatalogContext` (e.g. `BillingClaims`) with a **string primary key = the Maxio reference**, plus status (pending / unknown / completed), attempt token (EF concurrency token), claimed-at UTC, and Maxio id. Completed rows are kept.

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `BillingClaims` row, key = customer reference, inserted before the call | Primary-key violation on insert | The claim store's `catch` around the insert's save. SQL Server raises `DbUpdateException`; the in-memory provider raises `ArgumentException` (confirmed live). The loser re-reads the customer by reference until the winner finishes or the wait ends | `BillingClaimStore.TryAcquireAsync` (from `MaxioSubscriptionBillingService.CreateOnceAsync`), then `MaxioGateway.CreateCustomerAsync` (from `CreateClaimedAsync`) |
| `CreateSubscription` | `BillingClaims` row, key = subscription reference, inserted before the call | Primary-key violation on insert | Same `catch`. The loser reads the claim: completed → `FindSubscription` and return it as the existing subscription; pending → short bounded wait, then 409 "in progress" | `BillingClaimStore.TryAcquireAsync` (from `MaxioSubscriptionBillingService.CreateOnceAsync`), then `MaxioGateway.CreateSubscriptionAsync` (from `CreateClaimedAsync`) |

Rules for both rows:

- **Release**: delete the claim when Maxio definitely refused (4xx other than 408), so the user can try again. For `CreateCustomer`, only after a re-read by reference also finds nothing.
- **Lease**: a pending or unknown claim older than 2 minutes (longer than a write plus settling) may be taken over. First re-read Maxio by the reference: found → complete the claim. Not found → take over by updating the attempt token; a `DbUpdateConcurrencyException` means someone else took it over.
- **Context hygiene**: a failed insert leaves the entity tracked. Use a fresh `CatalogContext` scope (or detach) for claim operations.
- Between the loser's lookup and return, if the found subscription has ended, recompute `n` once and start again.

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `ListProductsForProductFamily` | `PerPage = 200`, at most 10 pages; stops at a page shorter than 200 | `IsTruncated` on the plan-list result and on the `GET /api/subscription-plans` response; subscribe refuses to call a handle unknown when it is true | `MaxioGateway.ListProductsAsync` sets it; `SelectPlan` refuses on it |

`ListCustomerSubscriptions` takes no page inputs and is documented to list all, so it is not a paged read.

### UNKNOWN OUTCOMES

Unknown = `SdkConnectionException` (including `SdkTimeoutException`), our own write deadline expiring, HTTP 408 or 5xx, or a `ResponseDeserializationException` / missing inner object on a 2xx.

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| `CreateCustomer` | `ReadCustomerByReference` | customer reference | `catch (WriteOutcomeUnknownException)` in `MaxioSubscriptionBillingService.CreateClaimedAsync`; if still unknown, settled by `CreateOnceAsync` on the next request | `SubscribeTests.CustomerThatLandedDespiteAFailedConnectionIsUsed` |
| `CreateSubscription` | `FindSubscription` | subscription reference | `catch (WriteOutcomeUnknownException)` in `MaxioSubscriptionBillingService.CreateClaimedAsync`; if still unknown, settled by `CreateOnceAsync` on the next request | `SubscribeTests.SubscriptionThatLandedDespiteAFailedConnectionIsConfirmed`, `UnconfirmedSubscriptionIsNotSentAgainUntilTheClaimExpires`, `UnconfirmedSubscriptionThatLandedLateIsFound` |

In both `catch` blocks, on a token independent of the caller: found → complete the claim and return it as success. Not found, or the re-read fails → mark the claim unknown and answer 503 "outcome being confirmed". The next subscribe by that user settles it through the lease rule; `GET /api/my-subscriptions` reads Maxio, so a subscription that did land is shown either way.

## 6. Assumptions & Blockers

**Blockers:** none.

**Assumptions and decisions to confirm in code**

1. Decided (`MaxioReferences`): references derive from the normalized user **name**, not the Identity user id (overrides the stated leaning; reason in §2.6: ids change on every in-memory restart).
2. Decided (`MaxioServiceCollectionExtensions.Configure`): no `Maxio:Environment` key. `Us` is fixed and EU is reached through `Maxio:BaseUrl` (§5 row 8). `MAXIO_ENVIRONMENT` on this machine is `US`, so nothing extra is needed here.
3. Decided (`EnsureCustomerAsync`): customer names. Maxio requires first name, last name and email; `ApplicationUser` stores no name. First name = the part of the user name before `@`, last name = a fixed non-blank placeholder such as `Customer`, email = the Identity email, else the user name.
4. Decided (`SubscribeAsync`, `CreateSubscriptionEndpoint.HandleAsync`): one blocking subscription per user **per plan**; a user may hold two different plans. Posting a plan already held returns the existing subscription with 200; a new one returns 201.
5. Decided (`CreateSubscriptionEndpoint.HandleAsync`, `SelectPlan`, `ExceptionMiddleware.StatusCodeFor`): request body is one plan-handle field; missing or blank → 400, not in the offered list → 404, plan needs a card → 422. No default plan is hard-coded.
6. Decided (`src/Infrastructure.Maxio/Infrastructure.Maxio.csproj`, property `MaxioSdkProject`): where the SDK reference lives. The SDK is a project inside the plugin, outside this repo, and needs the .NET 10 SDK. Any project that references it stops building where the plugin is not at that path, including the repo's Docker builds. Putting it in `src/Infrastructure` also affects `src/Web`, which does not use billing. So: a small separate infrastructure library referenced only by `src/PublicApi` (claim entity and store stay in `src/Infrastructure`), with the SDK path in an overridable MSBuild property. Report this limitation in the hand-over.
7. Confirmed on the sandbox: `remittance` with no card is accepted for both seeded plans; the customer lookup answers 404 when absent; `product_family_id=handle:…` works. Also observed: while Maxio is still creating a subscription, other reads already show it as `pending` with no billing date, so `WaitWhilePendingAsync` follows it to its final state.
8. Invoice-style collection means Maxio issues invoices and does not charge automatically; no card is captured anywhere in this task. `receives_invoice_emails` is left at its default, so Maxio may email the customer's address. For the sandbox, prefer a test user whose address you control.
9. Plan currency is the site's default currency. If `ReadSite` fails, the plan list still returns with a null currency, and subscribe assumes `remittance` (`TryReadSiteAsync`, `InvoiceMethodFor`): a wrong method is refused by Maxio, so nothing is created by mistake.
10. SQL Server deployments need the new `CatalogContext` migration; it cannot be exercised on this machine (no LocalDB), only generated and reviewed.
