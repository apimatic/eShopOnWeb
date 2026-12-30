# Maxio Advanced Billing integration plan

## 1. Scope & sequence

| Step | Work | Maxio operations |
|---|---|---|
| 1 | Add the bundled SDK project reference to PublicApi; bind `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl`; register a typed Maxio client and the billing service. | Client construction only |
| 2 | Add an application-owned claim/mapping store keyed by the stable eShop Identity user ID and plan handle. Resolve the authenticated principal to its Identity record; Maxio references use the eShop user ID and a stored per-plan subscription reference. | `ReadCustomerByReference`, `FindSubscription` |
| 3 | Implement the plan read. Use the configured family handle and follow product-family pages, omitting archived products. Return handle, name, amount in cents, interval, and the billing state needed by the HTTP response. | `ListProductsForProductFamily` |
| 4 | Implement subscribe. Check the requested plan handle against the products returned for the configured family. Claim the customer before creating one; then claim the user/plan subscription before enrolling it. Recover ambiguous provider writes using the stored references. | `ListProductsForProductFamily`, `ReadCustomerByReference`, `CreateCustomer`, `FindSubscription`, `CreateSubscription` |
| 5 | Implement the caller's subscription read. Resolve a missing local customer mapping by the user reference at Maxio, repair the mapping, then read that customer's subscriptions. | `ReadCustomerByReference`, `ListCustomerSubscriptions` |
| 6 | Add JWT-required PublicApi routes `GET /api/subscription-plans`, `POST /api/subscriptions`, and `GET /api/my-subscriptions`; never take the eShop user ID or email from the request as identity. | Steps 3–5 |
| 7 | Add tests for JWT authorization, plan-family validation, concurrent duplicate claims, customer/subscription write reconciliation, response fields, and sandbox end-to-end behavior. | Same calls, through the service boundary |

## 2. CONTRACT SHEET

Every operation that takes input takes **one request record as its first parameter**, constructed with an object initializer whose property names are the record's own; an operation with no inputs takes none.

Every SDK type below is fully qualified with the namespace of the source path named by the map, never inferred from a neighboring type.

| Controller property · method signature | Request record + members | Body model + fields used | Response envelope + fields read | Error case and pagination | Source |
|---|---|---|---|---|---|
| `client.ProductFamilies` · `ListProductsForProductFamily(MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest`: `ProductFamilyId: string` required; `Page: int = 1`; `PerPage: int = 20` (maximum 200); `IncludeArchived: bool?`; other date/filter/include members are omitted. Supply `ProductFamilyId` as `handle:` plus `Maxio:ProductFamilyHandle`; `IncludeArchived = false`. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.ProductResponse>`, one envelope per product. Read `ProductResponse.Product` (`MaxioAdvancedBilling.Models.Product`): `Id` (`id`, int?), `Name` (`name`, string?), `Handle` (`handle`, string?), `PriceInCents` (`price_in_cents`, long?), `Interval` (`interval`, int?), `IntervalUnit` (`interval_unit`, `MaxioAdvancedBilling.Models.Enums.IntervalUnit?`), `RequireCreditCard` (`require_credit_card`, bool?), `ArchivedAt` (`archived_at`, DateTimeOffset?). Use handles, never catalog IDs, to enroll. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.ListProductsForProductFamilyError>`; `TryGetString([NotNullWhen(true)] out string? value)` [404], `TryGetRawError` fallback. Page-based request; SDK has no page walker. Read through page 50 at `PerPage = 200`; if page 50 is full, set the PublicApi response's `IsTruncated = true`. | `map/operations/ProductFamilies.md`; request `src/MaxioAdvancedBilling/Requests/ProductFamilies/ListProductsForProductFamilyRequest.cs`; `ProductResponse.cs`; `Product.cs`; `ListProductsForProductFamilyError.cs`; `Api/ProductFamilies.cs` (family handle prefix and page semantics). |
| `client.Customers` · `CreateCustomer(MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.CreateCustomerOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateCustomerRequest?`. Set the body. | `MaxioAdvancedBilling.Models.CreateCustomerRequest.Customer` (`customer`, required `MaxioAdvancedBilling.Models.CreateCustomer`): `FirstName` (`first_name`, string) required; `LastName` (`last_name`, string) required; `Email` (`email`, string) required; `Reference` (`reference`, string?) set to stable eShop user ID. Do not include payment data. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer` (`customer`, required `MaxioAdvancedBilling.Models.Customer`): read `Id` (`id`, int?) and `Reference` (`reference`, string?). | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateCustomerError>`; `TryGetCustomerErrorResponseModel([NotNullWhen(true)] out MaxioAdvancedBilling.Models.CustomerErrorResponseModel? value)` [422], `TryGetRawError` fallback. No pagination. | `map/operations/Customers.md`; request `src/MaxioAdvancedBilling/Requests/Customers/CreateCustomerOperationRequest.cs`; `CreateCustomerRequest.cs`; `CreateCustomer.cs`; `CustomerResponse.cs`; `Customer.cs`; `CreateCustomerError.cs`; `Api/Customers.cs`. |
| `client.Customers` · `ReadCustomerByReference(MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ReadCustomerByReferenceRequest`: `Reference: string` required; use the stored stable eShop user ID. | None. | `MaxioAdvancedBilling.Models.CustomerResponse.Customer`: read `Id` and `Reference` to repair/confirm the mapping. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. No pagination. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ReadCustomerByReferenceRequest.cs`; `CustomerResponse.cs`; `Customer.cs`; `Api/Customers.cs`. |
| `client.Subscriptions` · `CreateSubscription(MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest`: `Body: MaxioAdvancedBilling.Models.CreateSubscriptionRequest?`. Set the body. | `MaxioAdvancedBilling.Models.CreateSubscriptionRequest.Subscription` (`subscription`, required `MaxioAdvancedBilling.Models.CreateSubscription`): `ProductHandle` (`product_handle`, string?) required unless `product_id` is supplied; `CustomerId` (`customer_id`, int?) required unless `customer_reference` or customer attributes are supplied; `Reference` (`reference`, string?) set to the stored app-generated subscription reference. Supply the validated product handle, resolved Maxio customer ID, stored subscription reference, and `PaymentCollectionMethod` (`payment_collection_method`, `MaxioAdvancedBilling.Models.Enums.CollectionMethod?`) set to `CollectionMethod.Invoice` so signup does not attempt an automatic card charge. Omit `NextBillingAt` so normal signup timing applies; send no card details. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription` (`subscription`, `MaxioAdvancedBilling.Models.Subscription?`): read `Id`, `State`, `ProductPriceInCents` (`product_price_in_cents`), `Currency`, `CurrentPeriodEndsAt` (`current_period_ends_at`), `Product.Handle`/`Product.Name`, `Reference`. `CurrentPeriodEndsAt` is the next scheduled period-end charge date in the model docs; expose it as the next billing date. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.CreateSubscriptionError>`; `TryGetErrorListResponseModel([NotNullWhen(true)] out MaxioAdvancedBilling.Models.ErrorListResponseModel? value)` [422], `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`; request `src/MaxioAdvancedBilling/Requests/Subscriptions/CreateSubscriptionOperationRequest.cs`; `CreateSubscriptionRequest.cs`; `CreateSubscription.cs`; `SubscriptionResponse.cs`; `Subscription.cs`; `Product.cs`; `Models/Enums/CollectionMethod.cs`; `CreateSubscriptionError.cs`; `Api/Subscriptions.cs`. |
| `client.Subscriptions` · `FindSubscription(MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Subscriptions.FindSubscriptionRequest`: `Reference: string` required; use the reference persisted before the create call. | None. | `MaxioAdvancedBilling.Models.SubscriptionResponse.Subscription`: read `Id`, `State`, `ProductPriceInCents`, `Currency`, `CurrentPeriodEndsAt`, `Product`, and `Reference`. | Case A `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Errors.FindSubscriptionError>`; `TryGetNoContent([NotNullWhen(true)] out MaxioAdvancedBilling.Core.ErrorResponse.RawError? value)` [404], `TryGetRawError` fallback. No pagination. | `map/operations/Subscriptions.md`; `src/MaxioAdvancedBilling/Requests/Subscriptions/FindSubscriptionRequest.cs`; `SubscriptionResponse.cs`; `Subscription.cs`; `FindSubscriptionError.cs`; `Api/Subscriptions.cs`. |
| `client.Customers` · `ListCustomerSubscriptions(MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest request, MaxioAdvancedBilling.Core.RequestOptions? requestOptions = null, System.Threading.CancellationToken cancellationToken = default)` | `MaxioAdvancedBilling.Requests.Customers.ListCustomerSubscriptionsRequest`: `CustomerId: int` required. | None. | `IReadOnlyList<MaxioAdvancedBilling.Models.SubscriptionResponse>`; each optional `Subscription` envelope may be null. Read the same subscription fields listed for `FindSubscription`, and handle null envelopes. | Case B `MaxioAdvancedBilling.Core.Exceptions.ApiException<MaxioAdvancedBilling.Core.ErrorResponse.RawError>`. No pagination. | `map/operations/Customers.md`; `src/MaxioAdvancedBilling/Requests/Customers/ListCustomerSubscriptionsRequest.cs`; `SubscriptionResponse.cs`; `Subscription.cs`; `Api/Customers.cs`. |

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
|---|---|---|
| A posted `planHandle` must exactly match an active handle returned from the configured family list. | `CreateSubscription` ← `ListProductsForProductFamily` | Before any Maxio write in the subscription service; reject unknown, archived, or other-family handles. |

### Enums used

| Type | Known values / handling | Source |
|---|---|---|
| `MaxioAdvancedBilling.Models.Enums.IntervalUnit` | `Day = "day"`, `Month = "month"`; other wire values must be preserved as open-string values. | `src/MaxioAdvancedBilling/Models/Enums/IntervalUnit.cs` |
| `MaxioAdvancedBilling.Models.Enums.SubscriptionState` | `Pending`, `FailedToCreate`, `Trialing`, `Assessing`, `Active`, `SoftFailure`, `PastDue`, `Suspended`, `Canceled`, `Expired`, `Paused`, `Unpaid`, `TrialEnded`, `OnHold`, `AwaitingSignup`; preserve unknown values. | `src/MaxioAdvancedBilling/Models/Enums/SubscriptionState.cs` |
| `MaxioAdvancedBilling.Models.Enums.CollectionMethod` | `Invoice` is sent for no-card subscriptions so signup does not try an automatic charge; other declared values are `Automatic`, `Remittance`, and `Prepaid`. | `src/MaxioAdvancedBilling/Models/Enums/CollectionMethod.cs` |

### Client construction, auth, and server

| Concern | Contract |
|---|---|
| Client | `MaxioAdvancedBilling.MaxioAdvancedBillingClient(HttpClient, MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions)`; construct the SDK singleton over the named `IHttpClientFactory` client, with the billing service scoped per request. The bundled SDK project is at `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` and is not a NuGet package. Its project reference points into this plugin installation, so builds on another machine need the plugin installed and the reference repointed. |
| Credentials | `MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions.BasicAuth` is `MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials`: Maxio API key as username and `x` as password. Bind the key from `Maxio:ApiKey`. PublicApi JWT identity is separate from this server-side Maxio credential. |
| Environment/server | All scoped operations use server group `Production`. Parse `MAXIO_ENVIRONMENT` as the SDK region (`US` or `EU`); when unset, default to the SDK's US region. Set the selected region's `{site}` from `Maxio:Subdomain`. When `Maxio:BaseUrl` is non-empty, set the selected Production region base URL to that value verbatim. The SDK map exposes no sandbox-specific `ServerEnvironment`; development calls use the supplied sandbox key and sandbox site subdomain. |
| Config/secrets | Configuration keys are exactly `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and optional `Maxio:BaseUrl`; no catalog numeric IDs or site names are constants. Seed the first three values from `MAXIO_API_KEY`, `MAXIO_SITE_SUBDOMAIN`, and `MAXIO_DEFAULT_PRODUCT_FAMILY` into PublicApi user-secrets locally. Keep values out of repository files and command output. |

## 3. Trap notes / REQUIRED READING

| Step | Hazard and cost |
|---|---|
| Client and DI | The generated client has explicit options, auth, server-group, and lifetime requirements; an incorrectly scoped client can lose configuration or churn transports. **MUST load `maxio-advanced-billing:dotnet-client-initialization`** |
| Credentials | The SDK uses Basic auth while the endpoint's caller uses JWT; mixing the two could expose the provider credential or skip caller authorization. **MUST load `maxio-advanced-billing:dotnet-authentication`** |
| List, create, and reconciliation calls | Each operation receives a request record, request and response bodies have envelopes, and write idempotency headers generated by the SDK are not caller keys. **MUST load `maxio-advanced-billing:dotnet-calling-endpoints`** |
| Body and response models | Required nested models and nullable/unknown enum values affect whether customer creation succeeds and whether plan/state data is safely represented. **MUST load `maxio-advanced-billing:dotnet-models`** |
| Provider errors | Typed 422 bodies, raw errors, and SDK connection/time-out exceptions have different shapes; losing those distinctions hides a provider refusal or ambiguous write. **MUST load `maxio-advanced-billing:dotnet-error-handling`** |
| Base URL, logging, paging, retries, and ambiguous outcomes | Writes have no caller-supplied provider idempotency key; request-body logging can expose customer data, and paging can silently truncate the plans list. **MUST load `maxio-advanced-billing:dotnet-configuration-resilience`** |
| Adapter and integration tests | Stubbing the SDK incorrectly can miss real serialization, transport, and error behavior. **MUST load `maxio-advanced-billing:dotnet-testing`** |

## 4. Sensitive data

Customer first name, last name, email, stable user reference, and the Maxio API key are sensitive. Configure SDK JSON request-body logging off, assign `Logging.LoggerFactory` explicitly so `MAXIO_ADVANCED_BILLING_LOG` cannot switch body logging on unexpectedly, and keep request/response bodies and credentials out of application logs. No card or bank fields are sent in this scope; form-body deny-list entries are therefore not applicable. Do not add secret values to settings, tests, source, launch profiles, or plan text.

## 5. Environment selection

| Environment | Server group(s) | Selection |
|---|---|---|
| Local development / sandbox verification | `Production` | Use only the sandbox API key and sandbox site subdomain delivered in the environment, loaded to PublicApi user-secrets. `MAXIO_ENVIRONMENT` selects the SDK region; the SDK map has no separate sandbox enum. Use `Maxio:BaseUrl` verbatim when set; otherwise derive the URL from that region's SDK site template and `Maxio:Subdomain`. |
| Other deployment/site | `Production` | Supply that site's key and subdomain through the same configuration keys. Set `Maxio:BaseUrl` when the deployment requires a different host. |

## 6. Assumptions & blockers

| Kind | Item |
|---|---|
| Minor assumption | The current `ApplicationUser` inherits `IdentityUser` and has no first/last-name properties; the JWT only carries the username. Since Maxio's mapped customer model requires first name, last name, and email, the subscribe request must collect first/last name for a new Maxio customer while its email and user ID are resolved from the authenticated Identity record. These profile fields never select the user. |
| Minor assumption | A user can have at most one subscription per plan handle in this additive flow. The local user/plan key makes repeated subscribe requests return the same provider subscription, including after cancellation; resubscribe lifecycle support is outside the three requested routes. |
| Minor assumption | The user-provided sandbox site subdomain and API key identify the sandbox site. The SDK map describes the production host template but does not declare an environment named Sandbox. |
| Blockers | None in the mapped SDK surface. |

## 7. DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
|---|---|---|---|---|
| `CreateCustomer` | `AppIdentityDbContext.BillingClaims` keyed by `{UserId, Kind, PlanHandle}` before the SDK write. | The composite primary key rejects a competing claim. | `InsertClaimAsync` catches SQL EF errors and the InMemory provider's duplicate-key `ArgumentException`, detaches the failed insert, and loads the existing claim; `GetOrCreateCustomerAsync` reconciles it before another create. | `GetOrCreateCustomerAsync` → `InsertClaimAsync` → `CreateCustomerAsync` |
| `CreateSubscription` | `AppIdentityDbContext.BillingClaims` keyed by `{UserId, Kind, PlanHandle}` before the SDK write. | The composite primary key rejects a competing claim. | `InsertClaimAsync` catches SQL EF errors and the InMemory provider's duplicate-key `ArgumentException`, detaches the failed insert, and loads the existing claim; `GetOrCreateSubscriptionAsync` reconciles it by reference before another create. | `GetOrCreateSubscriptionAsync` → `InsertClaimAsync` → `CreateSubscriptionAsync` |

Each path is claim → SDK call → record result. Release a claim only after a definite provider refusal; retain unresolved claims after connection loss to prevent an unsafe second POST. The primary key must be enforced by SQL Server and the in-memory EF provider.

## 8. PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
|---|---|---|---|
| `ListProductsForProductFamily` | 50 pages × 200 products; stop at the first short page or the cap. | PublicApi plans response has `IsTruncated`; it is `true` only when page 50 is full. | `GetPlansCoreAsync` sets `IsTruncated` when all 50 pages are full. |

`ListCustomerSubscriptions` is one provider response and is not paged by the SDK map.

## 9. UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
|---|---|---|---|---|
| `CreateCustomer` | `ReadCustomerByReference` | The stable eShop user ID stored in `Customer.Reference` before the create. | `CreateCustomerAsync` catches connection, response-deserialization, and timeout failures and calls `SettleUnknownCustomerAsync`; that calls `ReconcileCustomerAsync`, then `ReadCustomerByReferenceAsync`, persisting a found ID with `MarkCompletedAsync` or retaining an unknown claim with `MarkUnknownAsync`. | Fake transport accepts the customer create and drops the response; assert the reference read repairs the claim and only one create was sent. |
| `CreateSubscription` | `FindSubscription` | The stored app-generated value in `Subscription.Reference`, written to the claim before the create. | `CreateSubscriptionAsync` catches connection, response-deserialization, and timeout failures and calls `SettleUnknownSubscriptionAsync`; that calls `ReconcileSubscriptionAsync`, then `FindSubscriptionByReferenceAsync`, persisting a found ID with `MarkCompletedAsync` or retaining an unknown claim with `MarkUnknownAsync`. | Fake transport accepts the subscription create and drops the response; assert the reference read repairs the claim and only one create was sent. |

## 10. Missing local records

For `GET /api/my-subscriptions`, a missing eShop-user-to-Maxio-customer mapping triggers `ReadCustomerByReference` with the eShop user ID. A found customer repairs the local mapping before `ListCustomerSubscriptions`; only a provider 404 means there are no Maxio subscriptions. A missing subscription claim on a duplicate write is settled by `FindSubscription` with its persisted provider reference before answering.

## 11. App boundary and response contract

| Route | Request | Identity / response |
|---|---|---|
| `GET /api/subscription-plans` | None | JWT required. Return only current-family, non-archived products with handles and live name/price/interval from Maxio. Include `IsTruncated`. |
| `POST /api/subscriptions` | `planHandle`, `firstName`, `lastName` | JWT required. Resolve email and eShop user ID from the token's authenticated Identity user. Validate the handle before any write. Return plan, recurring amount/currency, subscription state, and `CurrentPeriodEndsAt` as the next scheduled billing date. |
| `GET /api/my-subscriptions` | None | JWT required. Return the authenticated user's Maxio subscriptions with plan, price/currency, state, and next scheduled billing date. |

