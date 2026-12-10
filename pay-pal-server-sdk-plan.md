# PayPal Server SDK integration plan — eShopOnWeb payments

Project root: `D:\claude-runs\t3mehnoor-t3cg2-pr-oc-ds41fhigh-001\repo`
SDK root (plugin-relative): `.opencode/skills/dotnet/../../marketplace/plugins/paypal-server-sdk/sdk/dotnet`
(local absolute: `D:\claude-runs\t3mehnoor-t3cg2-pr-oc-ds41fhigh-001\marketplace\plugins\paypal-server-sdk\sdk\dotnet`)

> Note: the `paypal-sdk`/planner subagent is not exposed by this host's subagent tool, so this plan was written by the main agent per `dotnet-integrate-pay-pal-server-sdk` fallback rule 2. All contract facts below were read from the map and the map-named source files this session.

## 1. Scope & sequence

| # | Step | Operations used |
| --- | --- | --- |
| 1 | Persistence: add `Payment`, `RefundRecord`, `SavedCard`, `PaymentClaim` entities + EF config + DbSets; add payment/order status to `Order`. | — |
| 2 | PayPal gateway abstraction (`IPaymentGateway` + DTOs) in ApplicationCore; `PayPalPaymentGateway` in Infrastructure using SDK. | CreateOrder, AuthorizeOrder, CaptureAuthorizedPayment, ReauthorizePayment, VoidPayment, RefundCapturedPayment, CreateSetupToken, CreatePaymentToken, DeletePaymentToken, SearchTransactions |
| 3 | `PaymentService` orchestration: authorize/capture/void/refund/vault + duplicate claims + unknown-outcome reconciliation. | above |
| 4 | PublicApi DI: bind `PayPal:` settings, fail-fast credential check, register SDK client (base URL override, logging off, retry policy), register services. | — |
| 5 | PublicApi endpoints: `POST /api/orders`, `POST /api/orders/{orderId}/pay`, `POST /api/orders/{orderId}/fulfil`, `POST /api/orders/{orderId}/cancel`, `POST /api/orders/{orderId}/refunds`, `GET /api/my-orders`, `GET /api/reconciliation`, `POST/GET/DELETE /api/payment-methods`. | — |
| 6 | User-secrets for PublicApi from env vars; update `global.json` roll-forward; build; run; end-to-end sandbox verification; unit tests for local logic. | — |

## 2. CONTRACT SHEET

> ⚠ Signatures below are generated code, verbatim. Every operation that takes input takes ONE request record as its first parameter (an operation with no inputs takes none), built with an object initializer whose property names are the record's own, never flat arguments.
> ⚠ Every SDK type is written fully-qualified with the namespace its source path implies, taken from the path the map gives for THAT type, never from where a neighbouring type sits.

| Controller property | Method signature | Request record + members | Body model + fields | Response envelope + inner fields read | Error case / accessors / payload | Pagination | Source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `client.Orders` | `CreateOrder(CreateOrderRequest, RequestOptions? = null, CancellationToken = default)` | `CreateOrderRequest`: `Body: OrderRequest, required`; `PayPalRequestId: string?` | `OrderRequest`: `Intent (intent): CheckoutPaymentIntent, required`; `PurchaseUnits (purchase_units): IReadOnlyList<PurchaseUnitRequest>, required`; `PaymentSource (payment_source): PaymentSource?` | `Order`: `Id (id): string?`; `Status (status): OrderStatus?`; `PurchaseUnits[].Payments.Authorizations[].Id/Status` | A: `ApiException<CreateOrderError>`; `TryGetError(out Error)` [400,401,422]; `TryGetRawError(out RawError)` | none | `map/operations/Orders.md`; `Models/OrderRequest.cs`, `Models/Order.cs`, `Models/PurchaseUnitRequest.cs`, `Models/PaymentSource.cs` |
| `client.Orders` | `AuthorizeOrder(AuthorizeOrderRequest, RequestOptions? = null, CancellationToken = default)` | `AuthorizeOrderRequest`: `Id: string, required`; `Body: OrderAuthorizeRequest?`; `PayPalRequestId: string?` | `OrderAuthorizeRequest`: `PaymentSource (payment_source): OrderAuthorizeRequestPaymentSource?` → `.Card: CardRequest?`, `.Token: Token?` | `OrderAuthorizeResponse`: `Id`, `Status`, `PurchaseUnits[].Payments.Authorizations[].Id/Status/Amount/ExpirationTime` | A: `ApiException<AuthorizeOrderError>`; `TryGetError(out Error)` [400,401,403,404,422,500]; `TryGetRawError` | none | `Orders.md`; `Requests/Orders/AuthorizeOrderRequest.cs`, `Models/OrderAuthorizeRequest.cs`, `Models/OrderAuthorizeResponse.cs` |
| `client.Payments` | `CaptureAuthorizedPayment(CaptureAuthorizedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `CaptureAuthorizedPaymentRequest`: `AuthorizationId: string, required`; `Body: CaptureRequest?`; `PayPalRequestId: string?` | `CaptureRequest`: `Amount (amount): Money?`; `FinalCapture (final_capture): bool? = false`; `InvoiceId`, `NoteToPayer` | `CapturedPayment`: `Id`, `Status`, `Amount`, `SellerReceivableBreakdown.GrossAmount/PaypalFee/NetAmount` | A: `ApiException<CaptureAuthorizedPaymentError>`; `TryGetError(out Error)` [400,401,403,404,409,422]; `TryGetNoContent(out RawError)` [500]; `TryGetRawError` | none | `map/operations/Payments.md`; `Requests/Payments/CaptureAuthorizedPaymentRequest.cs`, `Models/CaptureRequest.cs`, `Models/CapturedPayment.cs` |
| `client.Payments` | `ReauthorizePayment(ReauthorizePaymentRequest, RequestOptions? = null, CancellationToken = default)` | `ReauthorizePaymentRequest`: `AuthorizationId: string, required`; `Body: ReauthorizeRequest?`; `PayPalRequestId: string?` | `ReauthorizeRequest`: `Amount (amount): Money?` | `PaymentAuthorization`: `Id`, `Status`, `ExpirationTime` | A: `ApiException<ReauthorizePaymentError>`; `TryGetError(out Error)` [400,401,403,404,422]; `TryGetNoContent(out RawError)` [500]; `TryGetRawError` | none | `Payments.md`; `Requests/Payments/ReauthorizePaymentRequest.cs`, `Models/ReauthorizeRequest.cs` |
| `client.Payments` | `VoidPayment(VoidPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `VoidPaymentRequest`: `AuthorizationId: string, required`; `PayPalRequestId: string?` | none | `PaymentAuthorization`: `Id`, `Status` | A: `ApiException<VoidPaymentError>`; `TryGetError(out Error)` [401,403,404,409,422]; `TryGetNoContent(out RawError)` [500]; `TryGetRawError` | none | `Payments.md`; `Requests/Payments/VoidPaymentRequest.cs` |
| `client.Payments` | `RefundCapturedPayment(RefundCapturedPaymentRequest, RequestOptions? = null, CancellationToken = default)` | `RefundCapturedPaymentRequest`: `CaptureId: string, required`; `Body: RefundRequest?`; `PayPalRequestId: string?` | `RefundRequest`: `Amount (amount): Money?`; `CustomId (custom_id): string?`; `InvoiceId`, `NoteToPayer` | `Refund`: `Id`, `Status`, `Amount`, `SellerPayableBreakdown.GrossAmount/NetAmount/TotalRefundedAmount` | A: `ApiException<RefundCapturedPaymentError>`; `TryGetError(out Error)` [400,401,403,404,409,422]; `TryGetNoContent(out RawError)` [500]; `TryGetRawError` | none | `Payments.md`; `Requests/Payments/RefundCapturedPaymentRequest.cs`, `Models/RefundRequest.cs`, `Models/Refund.cs` |
| `client.Vault` | `CreateSetupToken(CreateSetupTokenRequest, RequestOptions? = null, CancellationToken = default)` | `CreateSetupTokenRequest`: `Body: SetupTokenRequest, required`; `PayPalRequestId: string?` | `SetupTokenRequest`: `Customer (customer): Customer?`; `PaymentSource (payment_source): SetupTokenRequestPaymentSource, required` → `.Card: SetupTokenRequestCard?` | `SetupTokenResponse`: `Id`, `Status`, `PaymentSource.Card.LastDigits/Brand/Expiry` | A: `ApiException<CreateSetupTokenError>`; `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens)` [400,403,422,500]; `TryGetRawError` | none | `map/operations/Vault.md`; `Requests/Vault/CreateSetupTokenRequest.cs`, `Models/SetupTokenRequest.cs`, `Models/SetupTokenResponse.cs` |
| `client.Vault` | `CreatePaymentToken(CreatePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `CreatePaymentTokenRequest`: `Body: PaymentTokenRequest, required`; `PayPalRequestId: string?` | `PaymentTokenRequest`: `Customer (customer): Customer?`; `PaymentSource (payment_source): PaymentTokenRequestPaymentSource, required` → `.Token: VaultTokenRequest?`, `.Card: PaymentTokenRequestCard?` | `PaymentTokenResponse`: `Id`, `PaymentSource.Card.LastDigits/Brand/Expiry` | A: `ApiException<CreatePaymentTokenError>`; `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens)` [400,403,404,422,500]; `TryGetRawError` | none | `Vault.md`; `Requests/Vault/CreatePaymentTokenRequest.cs`, `Models/PaymentTokenRequest.cs`, `Models/PaymentTokenResponse.cs` |
| `client.Vault` | `DeletePaymentToken(DeletePaymentTokenRequest, RequestOptions? = null, CancellationToken = default)` | `DeletePaymentTokenRequest`: `Id: string, required` | none | `void` | A: `ApiException<DeletePaymentTokenError>`; `TryGetErrorPaymentMethodTokens(out ErrorPaymentMethodTokens)` [400,403,500]; `TryGetRawError` | none | `Vault.md`; `Requests/Vault/DeletePaymentTokenRequest.cs` |
| `client.TransactionSearch` | `SearchTransactions(SearchTransactionsRequest, RequestOptions? = null, CancellationToken = default)` | `SearchTransactionsRequest`: `StartDate: string, required`; `EndDate: string, required`; `PageSize: int = 100`; `Page: int = 1`; `Fields: string = "transaction_info"`; `BalanceAffectingRecordsOnly: string = "Y"`; `TransactionCurrency: string?` | none | `SearchResponse`: `TransactionDetails[].TransactionInfo.{TransactionId, PaypalReferenceId, PaypalReferenceIdType, TransactionEventCode, TransactionInitiationDate, TransactionAmount, FeeAmount, TransactionStatus, InvoiceId, CustomField}`, `TotalItems`, `TotalPages`, `Page` | B: `ApiException<RawError>`; `RawError.StatusCode`, `ReadAsString()`, `ReadAsJson<T>()` | page/page_size; loop until `Page >= TotalPages` | `map/operations/TransactionSearch.md`; `Requests/TransactionSearch/SearchTransactionsRequest.cs`, `Models/SearchResponse.cs`, `Models/TransactionDetails.cs`, `Models/TransactionInformation.cs` |

Enum values needed (read from `Models/Enums/`):
- `CheckoutPaymentIntent.Authorize` (`AUTHORIZE`), `.Capture` (`CAPTURE`).
- `CardBrand.Visa` (`VISA`), `.Mastercard`, `.Amex`, `.Discover`, `.Unknown`.
- `VaultTokenRequestType.SetupToken` (`SETUP_TOKEN`).
- `VaultCardVerificationMethod.ScaWhenRequired` (`SCA_WHEN_REQUIRED`), `.ScaAlways` (`SCA_ALWAYS`).
- `PaymentInitiator.Customer`/`Merchant`; `StoredPaymentSourcePaymentType.OneTime`/`Unscheduled`; `StoredPaymentSourceUsageType.First`/`Subsequent`/`Derived`.
- `TokenType.BillingAgreement` (not used; saved cards pay via `CardRequest.VaultId`).
- Statuses are open string enums; compare with `==` against static members, never parse from string.

Client construction / auth / server:
- `new PayPalServerSdkClient(HttpClient, PayPalServerSdkClientOptions)` or DI `services.AddPayPalServerSdkClient(...)` (source `ServiceCollectionExtensions.cs`).
- `Oauth2 = new OAuth2ClientCredentials { ClientId, ClientSecret }`; `Environment = ServerEnvironment.Sandbox`; only `Sandbox` exists.
- Token URL is `server.Default("/v1/oauth2/token")` (`AuthSchemes.cs`), so `options.Server.Default.Sandbox.BaseUrl` overrides the token request too. This is the `PayPal:BaseUrl` hook.
- `options.Timeout` is per-attempt (`PayPalServerSdkClientOptions.Timeout`, default 100 s).
- `RetryOptions.IdempotentMethods` default excludes POST → SDK does not resend writes.

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A vault id used to pay must be a payment token this app created for this shopper and still holds | `AuthorizeOrder` ← `CreatePaymentToken` (+ local `SavedCard` lookup) | `PaymentService.PayAsync` loads `SavedCard` by `(Id, BuyerId)` before calling gateway; deleted rows are gone |
| A capture id refunded must be the capture this app recorded for that order | `RefundCapturedPayment` ← `CaptureAuthorizedPayment` | `PaymentService.RefundAsync` reads `Payment.CaptureId`; rejects if no capture |
| A refund amount may not exceed captured minus already-refunded | `RefundCapturedPayment` ← prior `RefundCapturedPayment` results stored locally | `PaymentService.RefundAsync` sums local `RefundRecord` rows under a per-order lock before calling PayPal |
| A reconciliation PayPal transaction matches an eShop order by the app-supplied reference (`CustomId`/`InvoiceId`) or PayPal capture/authorization id | `SearchTransactions` ← `CreateOrder`/`CaptureAuthorizedPayment` | `ReconciliationService` matches on local `Payment.PayPalOrderId`, `AuthorizationId`, `CaptureId`, and order id embedded in `CustomId`/`InvoiceId` |

## 3. Trap notes

- The SDK logs JSON request bodies verbatim when `Logging.LogRequestBody` is on, and an unset `LoggerFactory` arms `PAY_PAL_SERVER_SDK_LOG`, whose `trace` level forces body logging on; card numbers must never reach logs. **MUST load dotnet-configuration-resilience** (and dotnet-getting-started *Sensitive data*).
- `options.Timeout` is per-attempt, not the whole call; a retried call can exceed it. **MUST load dotnet-configuration-resilience**.
- Only `IdempotentMethods` are retried; POST is not by default, so write duplication is ours to prevent. **MUST load dotnet-configuration-resilience**.
- The injected `Idempotency-Key` header is a fresh GUID per call and is not a real key; `PayPalRequestId` on the request record is the provider-side key (retention differs per operation). **MUST load dotnet-getting-started** (*Idempotency*).
- A 2xx body that does not match its declared type, or a non-2xx body that does not match the operation's typed error, throws `ResponseDeserializationException`, which is an `ApiException` but not an `ApiException<TError>`. **MUST load dotnet-error-handling**.
- `OneOf`/`AnyOf` unions and open string enums do not have public factories; resolve raw values with `TryGetKnownValue`/`Match`. **MUST load dotnet-models**.
- Every SDK type lives in its own child namespace; a missing `using` produces CS0246/CS0103. **MUST load dotnet-getting-started** (*Namespaces*).
- Vault card creation can return `PAYER_ACTION_REQUIRED` (3DS/SCA). A browser approval round-trip is explicitly out of scope; surface it as an actionable error. **MUST load dotnet-calling-endpoints** (reading response/status) and dotnet-models.
- Registering the client through `AddPayPalServerSdkClient` builds options once when the singleton is first resolved; a rotated secret needs a process restart. **MUST load dotnet-client-initialization** and dotnet-authentication.
- SearchTransactions needs RFC3339 with seconds, max 31-day range, and reporting lags up to 3 hours; an empty recent range is not a gap. **MUST load dotnet-configuration-resilience** (*Pagination*).

## 4. REQUIRED READING

Load all before implementation starts:
- `dotnet-client-initialization` · client/DI registration and HttpClient lifetime
- `dotnet-authentication` · OAuth2 client credentials, fail-fast
- `dotnet-calling-endpoints` · request records, call surface, cancellation
- `dotnet-models` · model/enum/union shapes and required members
- `dotnet-error-handling` · Case A/B, `SdkException` ladder, deserialization errors
- `dotnet-configuration-resilience` · retries, timeouts, base URL, pagination, logging
- `dotnet-testing` · stubbing the SDK seam

Always: a body that does not match its declared type — a drifted or malformed **2xx** response (a missing `required` member) or a **non-2xx** body that does not match its operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** an `ApiException<TError>`; a catch ladder that handles only `ApiException<TError>` lets it escape, so it must also catch `ResponseDeserializationException` (or `ApiException`).

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `PayPal:ClientId/ClientSecret/Environment/Currency/BaseUrl` from `IConfiguration`; a startup validator throws if ClientId, ClientSecret, Environment or Currency is missing/blank (BaseUrl optional). No SDK env-var fallback is relied on. In-memory test/dev runs without credentials are allowed to boot so the existing API test suite is unaffected; non-in-memory runs always fail fast. |
| 2 | Secret sourcing & rotation | Values come from env vars loaded into PublicApi user-secrets (or deployment secret store). DI builds `PayPalServerSdkClientOptions` once in the singleton factory; rotation requires process restart. |
| 3 | Total timeout budget | `options.Timeout = 30 s` per attempt; a whole write is bounded by the app's own request lifetime plus at most the SDK's non-retried POST attempt. GET/TransactionSearch retries use the SDK default (3) → worst case documented in code comment. |
| 4 | Write-retry ownership | SDK retries only idempotent methods (GET/HEAD/PUT/DELETE/OPTIONS); all POST writes (authorize/capture/refund/void/vault) are not auto-retried; the app owns duplicate prevention and unknown-outcome settling. |
| 5 | Idempotency & ambiguous writes | CreateOrder/Authorize/Capture/Refund accept `PayPalRequestId` (provider key); the app also stores its own claim (`PaymentClaim` PK / `RefundRecord.IdempotencyKey` unique). Ambiguous writes are settled by re-reading (GetOrder/GetAuthorizedPayment/GetCapturedPayment/GetRefund or SearchTransactions). |
| 6 | Observability | Log order id, PayPal order/auth/capture/refund id, and PayPal `Error.DebugId` at Warning/Information; never log card fields. |
| 7 | Sensitive data | `Logging.LogRequestBody = false`, `LoggerFactory` set explicitly, `LogRequestHeaders/LogResponseHeaders = false`; card number/CVV/expiry never persisted or logged; only brand/last4/expiry stored. |
| 8 | Environment selection | One server group `Default`; only `ServerEnvironment.Sandbox`. `PayPal:Environment` must resolve to sandbox; `PayPal:BaseUrl` when set overrides `options.Server.Default.Sandbox.BaseUrl` for every call including token. |
| 9 | Duplicate prevention under concurrency | `PaymentClaim` (string PK) inserted before each PayPal write; duplicate PK is refused by the store (in-memory and SQL primary key). See DUPLICATE CLAIMS. |
| 10 | Partial results | `SearchResponse.TotalPages/TotalItems` drive the page loop; the report includes `truncated=false` only when every page was read; a provider page cap or error surfaces `truncated=true` + error. |
| 11 | Unknown outcomes | Writes whose connection can fail after PayPal acted are settled in `catch` by re-reading by the stored provider reference (order id / authorization id / capture id / refund key via SearchTransactions), then persisting the observed state. See UNKNOWN OUTCOMES. |

### DUPLICATE CLAIMS

| Write | Where the claim is stored | What rejects the second one | Where that rejection is caught | Where in the code |
| --- | --- | --- | --- | --- |
| Authorize order | `PaymentClaims` row keyed `pay:{orderId}` in `CatalogContext` | PK insert conflict (`DbUpdateException`, `InvalidOperationException`, or in-memory `ArgumentException`) | `PaymentService.PayAsync` → `ResolveExistingClaimAsync<PaymentStateDto>` (existing result or 409) | `PaymentClaimStore.TryClaimAsync` then `PaymentService.PayAsync` |
| Capture at fulfilment | `PaymentClaims` row keyed `capture:{orderId}` | PK insert conflict | `PaymentService.FulfilAsync` → `ResolveExistingClaimAsync<PaymentStateDto>` | `PaymentClaimStore.TryClaimAsync` then `PaymentService.FulfilAsync` |
| Void/cancel | `PaymentClaims` row keyed `void:{orderId}` | PK insert conflict | `PaymentService.CancelAsync` → `ResolveExistingClaimAsync<PaymentStateDto>` | `PaymentClaimStore.TryClaimAsync` then `PaymentService.CancelAsync` |
| Refund | `PaymentClaims` row keyed `refund:{orderId}:{idempotencyKey}` + unique `RefundRecords.IdempotencyKey` | PK/unique insert conflict | `PaymentService.RefundAsync` → existing `RefundRecord` lookup or `ResolveExistingClaimAsync<RefundDto>` | `PaymentClaimStore.TryClaimAsync` + `RefundRecordConfiguration` unique index, then `PaymentService.RefundAsync` |
| Save card | none — duplicate saves create distinct vault tokens; no money moves | n/a | n/a | `PaymentService.SaveCardAsync` |

### PAGED READS

| Read | What caps it | How the caller learns the answer was cut short | Where in the code |
| --- | --- | --- | --- |
| `SearchTransactions` | `page_size` max 500, PayPal max 31-day range | `TransactionSearchResult.Truncated` (true when `TransactionSearchMaxPages` is hit before `Page >= TotalPages`), mapped to `ReconciliationReport.Truncated`; `PagesRead`/`TotalPages` returned | `PayPalPaymentGateway.SearchTransactionsAsync` sets the result; `PaymentService.ReconcileAsync` maps it |

### UNKNOWN OUTCOMES

| Write | The operation you re-read with | The reference you search by | Where in the code | The test that fails the connection |
| --- | --- | --- | --- | --- |
| Authorize order | `Orders.GetOrder` | stored PayPal order id | `PayPalPaymentGateway.AuthorizeAsync` catch → `SettleAuthorizationAsync` | Not automated (fault injection not added); settlement path is `SettleAuthorizationAsync` |
| Capture | `Orders.GetOrder` | stored PayPal order id | `PayPalPaymentGateway.CaptureAsync` catch → `SettleCaptureAsync` (also used for `AUTHORIZATION_ALREADY_CAPTURED`) | Not automated; settlement path is `SettleCaptureAsync` |
| Void | `Payments.GetAuthorizedPayment` | stored authorization id | `PayPalPaymentGateway.VoidAsync` catch → `SettleVoidAsync` | Not automated; settlement path is `SettleVoidAsync` |
| Refund | re-send `RefundCapturedPayment` with the same scoped `PayPal-Request-Id` | provider request id derived from capture id + caller key | `PayPalPaymentGateway.RefundAsync` catch | Not automated; verified idempotent refunds end-to-end in sandbox |

## 6. Assumptions & Blockers

- Assumption: the caller identity is `ClaimTypes.Name` (JWT), matching `IdentityTokenClaimService`; `Order.BuyerId` is set from it. This matches the existing Web buyer-id convention.
- Assumption: shipping address is optional in `POST /api/orders`; when omitted a valid placeholder is used so the existing `Order` aggregate remains valid.
- Assumption: saved cards are paid through `payment_source.card.vault_id` (the vault payment-token id) with stored-credential metadata. This was verified end-to-end on the sandbox.
- Assumption: card vaulting uses setup-token to payment-token (`SETUP_TOKEN`), with `SCA_WHEN_REQUIRED`. A returned `PAYER_ACTION_REQUIRED` is reported as a challenge, not handled with a browser round-trip. The sandbox did not challenge the test card.
- Finding: sending PayPal `customer.merchant_customer_id` (an email) on the setup-token request made the sandbox return 500. The setup-token and payment-token requests therefore omit the `customer` object; saved cards are scoped to the shopper by `SavedCard.BuyerId` and every read/use/delete checks that owner.
- Finding: the first sandbox attempt reused the PayPal `PayPal-Request-Id` across in-memory restarts (order ids reset), which made PayPal return the old order and then reject its invoice. `Payment.RequestKey` is now a per-local-order GUID used for both the create-order and authorize request ids.
- Finding: `invoice_id` is unique per merchant account, so the create-order request no longer sends one; reconciliation matches on `custom_id` (the eShop order id) and PayPal reference ids.
- Finding: refund provider request ids are scoped to `captureId` + caller key (hashed when longer than 108 chars), so the same caller key on a different capture cannot collide. The caller key remains the local idempotency key.
- Finding: reconciliation excludes eShop payments newer than three hours from the eShop-only side, because PayPal transaction reporting lags live activity by up to three hours. A recent range may legitimately show no rows; that is not a gap.
- Deployment note: the PayPal SDK `ProjectReference` points at the plugin copy on this machine (`..\..\..\marketplace\plugins\paypal-server-sdk\sdk\dotnet\src\PayPalServerSdk\PayPalServerSdk.csproj`). A teammate/CI needs the plugin installed and the reference re-pointed; the SDK source is not copied into this repository.
- Deployment note: the new tables are covered by the `20261210074607_AddPayments` migration (generated with a design-time factory; unrelated nullable-to-required alterations from older snapshots were removed from `Up`/`Down` to avoid data loss). The verified run uses the in-memory provider, which ignores migrations.
- No blocker found in the map for any required capability. Reconciliation relies on `SearchTransactions` (present).

## 7. Source labels

Every contract row above cites its map page or map-named source file. The `YOUR CALL — not in the map` decisions made at implementation time are:
- Persistence shape (`Payment`, `RefundRecord`, `SavedCard`, `PaymentClaim`) — `ApplicationCore/Entities/PaymentAggregate` + `Infrastructure/Data/Config`.
- Endpoint DTO shapes — `PublicApi/OrderEndpoints` and `PublicApi/PaymentMethodEndpoints`.
- Claim keys — `PaymentClaimStore` + `PaymentService`.
- Reconciliation matching rules and the three-hour reporting-lag exclusion — `PaymentService.ReconcileAsync`.
- Shipping placeholder — `PaymentService.BuildAddress`.
- Saved-card payment shape (`card.vault_id` + stored credential) — `PayPalPaymentGateway.BuildCardRequest`.
- Omission of PayPal `customer` on vault requests — `PayPalPaymentGateway.SaveCardAsync`.
- Refund provider request-id scoping — `PayPalPaymentGateway.BuildRefundRequestId`.
- In-memory credential-validation skip (tests) — `Program.ValidatePayPalSettings`.
- `PayPal:BaseUrl` override — `Program` sets `options.Server.Default.Sandbox.BaseUrl`.
