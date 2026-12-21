# Spinwheel API integration plan — eShopOnWeb debt manager

Driving skill: `dotnet-integrate-spinwheel-api`. SDK source (map + source) read from the plugin-relative root `sdk/dotnet/` (resolved this session at `marketplace/plugins/spinwheel-api/sdk/dotnet/`). Every contract fact below cites a map page or a source file under that root. Target project: `src/PublicApi` (`Microsoft.eShopWeb.PublicApi`).

---

## 0. Feature → operation mapping (the load-bearing decision)

The task's four features are **reads and writes over the linked user's existing bureau liabilities**, not a bring-your-own-liability flow. Grounded in the business rules and the capabilities-matrix docs:

| Feature | Route | Spinwheel operation(s) |
| --- | --- | --- |
| Link | `PUT /api/debts/link` | none (app-local store of the shopper → Spinwheel `userId` mapping) |
| 1 Debts list | `GET /api/debts` | `UserManagement.GetUser` (reads cached liabilities + capabilities; never triggers a bureau pull — `getUser.5`) |
| 2 Save account details | `PUT /api/debts/{debtId}/details` | one of `UserManagement.UpdateCreditCard` / `UpdateStudentLoan` / `UpdateAutoLoan` / `UpdateHomeLoan` / `UpdatePersonalLoan` / `UpdateMiscellaneousLiability`, chosen by the debt's type |
| 3 Make payable | `POST /api/debts/payable` | the same `Update*` op per debt, then **one** `GetUser` to re-read `billPayment` capability (`updateCreditCard.8`, `updateCreditCard.7`) |
| 4 Refresh balances | `POST /api/debts/refresh` | `RealTimeData.RequestLiabilityRefresh` (start) → poll `RealTimeData.GetRefreshStatus` → `GetUser` (read refreshed `balanceDetails`) |

**`MatchLiabilities` is deliberately NOT used.** Its `<remarks>` (`Api/DebtProfileApi.cs:196`) and rules (`matchLiabilities.*`) show it validates *partner-submitted* liabilities (bring-your-own: up to 75 items, each requiring `creditLimit`/`highCreditAmount` + `accountOriginationDateWithFormat`), is one-time-per-user (`409 CONFLICT` on a second call — `matchLiabilities.2`), and requires a partner flag `liabilityMatchApiEnabled` (`403` — `matchLiabilities.24`). That is a different product surface from "save the account number the shopper typed for a debt already on their profile, then re-check payability." Feature 3 is served by the per-liability `Update*` ops + a capability re-read. See Assumptions.

**`RequestDebtProfile` is NOT used for reads.** It is a billable, rate-limited (`429 DAILY_USER_REQUEST_LIMIT_REACHED` — `requestDebtProfile.19`) fresh bureau pull. Feature 1 "a shopper sees every debt Spinwheel holds" is a read of cached data → `GetUser`.

---

## 1. Scope & sequence

1. **Client & DI.** Register `SpinwheelApiClient` as a singleton via `services.AddSpinwheelApiClient(...)`; bind `BearerAuth` from config `Spinwheel:ApiKey`, `Environment = Sandbox`, and the two optional base-URL overrides (§5, PROD- READINESS row 8). Add a startup fail-fast check on `Spinwheel:ApiKey` (row 1).
2. **Link store.** Add a durable store mapping the shopper's JWT identity → Spinwheel `userId` (`PUT /api/debts/link`). Every other endpoint resolves the caller's linked `userId` from it; a caller with no link gets `4xx`. (Application decision — §6.)
3. **Feature 1** `GET /api/debts` → `GetUser` with `UserId` = linked id. Project each liability array into the debt list (`debtId`, `type`, `balance`, `canBePaid`, `missing`).
4. **Feature 2** `PUT /api/debts/{debtId}/details` → resolve the debt (and its type) via `GetUser`; route to the matching `Update*` op; `404` with a reason when the debt is unknown.
5. **Feature 3** `POST /api/debts/payable` → for each debt in the list, call its `Update*` op independently (one debt's rejection does not stop the others); then one `GetUser` to read each debt's `billPayment` availability; answer per debt with `debtId` / `saved` / `reason` / `canBePaid`.
6. **Feature 4** `POST /api/debts/refresh` → read `GetUser`, collect credit cards whose `data.realtimeBalance.availability == SUPPORTED`; if none → `409` "nothing to refresh"; else `Converge` on the user key (§5 REPEATS) to either pick up an in-flight refresh or start one with a fresh unique `extRequestId`; poll `GetRefreshStatus` until every transaction is terminal or 60 s elapses; on timeout → `409` "still running" (keeping the stored `extRequestId` so the next request polls it); on completion → `GetUser` and return the feature-1 shape.

Business rules that shape the plan: `getUser.3` (send exactly one of `userId`/`extUserId`), `getUser.5` (cached read, no pull), `requestLiabilityRefresh.1`/`.5` (only request `SUPPORTED` capabilities; body needs ≥1 of creditCards/autoLoans/studentLoans), `requestLiabilityRefresh.4` (`extRequestId` must be unique — duplicate → `400`), `requestLiabilityRefresh.3` (ids must belong to the user → else `400`), `getRefreshStatus.2` (poll only an `extRequestId` the refresh accepted), `requestLiabilityRefresh.8`/`getRefreshStatus.1` (a `200` means *started*; poll for `COMPLETED`/`FAILED`; statuses never carry the refreshed values — re-read via `GetUser`), `updateCreditCard.2`/`.3`/`.5` (card body needs accountNumber or expiry; account number ≥6 digits; unknown card → `404 CREDIT_CARD_NOT_FOUND`), `updateCreditCard.1` (credit-card update MUST go to the **secure** host).

---

## 2. CONTRACT SHEET

> ⚠ **Signatures are generated code, verbatim.** Each operation that takes input takes **ONE request record as its first parameter**, built with an object initializer whose property names are the record's own (e.g. `new GetUserRequest { UserId = ... }`) — never flat positional arguments. An operation with no inputs takes no request record. The second/third params are always `RequestOptions? requestOptions = null, CancellationToken cancellationToken = default`.
>
> ⚠ **Every SDK type is fully qualified by the namespace its source path implies**, taken from the path the map gives for THAT type (`Models/` → `SpinwheelApi.Models`; `Models/Enums/` → `SpinwheelApi.Models.Enums`; `Requests/<Controller>/` → `SpinwheelApi.Requests.<Controller>`; `Errors/` → `SpinwheelApi.Errors`; client/options → `SpinwheelApi`; `ServerEnvironment` → `SpinwheelApi.Servers`). Do not infer a type's namespace from a neighbouring type.

### Per-operation rows

| Operation (controller.method) | Signature (request record · required members) | Body model + fields read/written | Response envelope → inner fields read | Error case · accessors · payload | Server group | Source |
| --- | --- | --- | --- | --- | --- | --- |
| `UserManagement.GetUser` | `GetUser(GetUserRequest request, …)` — **no required members**; all are optional query params: `UserId: string?`, `ExtUserId: string?`, `LiabilityType: LiabilityTypeStudentloanCreditcard?`. Send **exactly one** of `UserId`/`ExtUserId` (`getUser.3`). | — (GET, no body) | `UserProfileResponse` → `Status: ResponseStatus`, `Data: UserProfile`. `UserProfile` liability arrays (all `IReadOnlyList<…>?`): `CreditCards: CreditCardResponse[]`, `StudentLoans: StudentLoanResponse[]`, `AutoLoans`, `HomeLoans`, `PersonalLoans`, `MiscellaneousLiabilities`. | Case A · `TryGetBadRequestResponse`[400] · `TryGetUnauthorizedResponse`[401] · `TryGetNotFoundResponse`[404] · `TryGetInternalServerErrorResponse`[500] · `TryGetRawError`[fallback] | `Default` | `map/operations/UserManagement.md` (GetUser); `Models/UserProfileResponse.cs`, `Models/UserProfile.cs` |
| `UserManagement.UpdateCreditCard` | `UpdateCreditCard(UpdateCreditCardOperationRequest request, …)` — required: `UserId: string`, `CreditCardId: string`, `Body: UpdateCreditCardRequest` | `UpdateCreditCardRequest.CardProfile (cardProfile): UpdateCreditCardProfile` (required) → `AccountNumber (accountNumber): string?` (digits only, `^[0-9]+$`, ≥6 digits), `ExpirationDate (expirationDate): UpdateCreditCardExpirationDate?` {`Month (month): string` req `^(0[1-9]|1[0-2])$`, `Year (year): string` req `^[0-9]{4}$`}. At least one of accountNumber/expiry (`updateCreditCard.2`). | `UpdateCreditCardResponse` (read success only) | Case A · `TryGetBadRequestResponse`[400] · `…Unauthorized`[401] · `…NotFound`[404]=unknown card · `…InternalServerError`[500] · `TryGetRawError` | **`Secure`** | `UserManagement.md` (UpdateCreditCard); `Models/UpdateCreditCardRequest.cs`, `Models/UpdateCreditCardProfile.cs`, `Models/UpdateCreditCardExpirationDate.cs` |
| `UserManagement.UpdateStudentLoan` | `UpdateStudentLoan(UpdateStudentLoanOperationRequest request, …)` — required: `UserId`, `StudentLoanId: string`, `Body: UpdateStudentLoanRequest` | `UpdateStudentLoanRequest` (flat body): `AccountNumber (accountNumber): string?`, `Creditor (creditor): CreditorBillingAddress?` → `BillingAddress (billingAddress): Address?`. `Address`: `AddressLine1 (addressLine1): string` req, `AddressLine2 (addressLine2): string?`, `City (city): string` req, `State (state): State` req (**enum**), `Zip (zip): string` req (exactly 5), `ZipExtension (zipExtension): string?` (4). | `UserProfileResponse` (full profile; may reuse for feature-1 shape) | Case A · same 400/401/404/500 + `TryGetRawError` | `Default` | `UserManagement.md` (UpdateStudentLoan); `Models/UpdateStudentLoanRequest.cs`, `Models/CreditorBillingAddress.cs`, `Models/Address.cs` |
| `UserManagement.UpdateAutoLoan` | `UpdateAutoLoan(UpdateAutoLoanRequest request, …)` — required: `UserId`, `AutoLoanId`, `Body: UpdateLiabilityRequest` | `UpdateLiabilityRequest.LiabilityProfile (liabilityProfile): LiabilityProfileRequest` (required) → `AccountNumber (accountNumber): string` **required**. **Account number only — no billing address, no expiry.** | `UpdateAutoLoanResponse` | Case A · 400/401/404/500 + `TryGetRawError` | `Default` | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs`, `Models/LiabilityProfileRequest.cs` |
| `UserManagement.UpdateHomeLoan` | `UpdateHomeLoan(UpdateHomeLoanRequest request, …)` — required: `UserId`, `HomeLoanId`, `Body: UpdateLiabilityRequest` | same `UpdateLiabilityRequest` (accountNumber only) | `UpdateHomeLoanResponse` | Case A · 400/401/404/500 + `TryGetRawError` | `Default` | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `UserManagement.UpdatePersonalLoan` | `UpdatePersonalLoan(UpdatePersonalLoanRequest request, …)` — required: `UserId`, `PersonalLoanId`, `Body: UpdateLiabilityRequest` | same `UpdateLiabilityRequest` (accountNumber only) | `UpdatePersonalLoanResponse` | Case A · 400/401/404/500 + `TryGetRawError` | `Default` | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `UserManagement.UpdateMiscellaneousLiability` | `UpdateMiscellaneousLiability(UpdateMiscellaneousLiabilityRequest request, …)` — required: `UserId`, `MiscellaneousLiabilityId`, `Body: UpdateLiabilityRequest` | same `UpdateLiabilityRequest` (accountNumber only) | `UpdateMiscellaneousLiabilityResponse` | Case A · 400/401/404/500 + `TryGetRawError` | `Default` | `UserManagement.md`; `Models/UpdateLiabilityRequest.cs` |
| `RealTimeData.RequestLiabilityRefresh` | `RequestLiabilityRefresh(RequestLiabilityRefreshRequest request, …)` — required: `UserId`, `Body: RefreshLiabilitiesRequest` | `RefreshLiabilitiesRequest`: `ExtRequestId (extRequestId): string` **required** (must be unique per refresh — `requestLiabilityRefresh.4`); `CreditCards (creditCards): RefreshCreditCards[]?`, `AutoLoans (autoLoans): RefreshAutoLoans[]?`, `StudentLoans (studentLoans): RefreshStudentLoans[]?` — send ≥1 list. For balance refresh send only `CreditCards`, each `RefreshCreditCards {Id (id): string req, Capabilities (capabilities): CapabilityRefreshCreditCards[] req}` with `[CapabilityRefreshCreditCards.RealtimeBalance]`. | `RefreshLiabilitiesResponse` → `Status: ResponseStatus`, `Data: RefreshLiabilitiesTransaction[]`. Each txn: `RefreshTransactionStatus: RefreshTransactionStatus`, `RefreshTransactionId: string`, `CreditCardId: string?`, `Capability: CapabilityRefreshLiabilitiesTransaction?`, `NextEligibleRefreshOn: double?`. | Case A · `TryGetLiabilitiesErrorResponse`[400] · `…Unauthorized`[401] · `…NotFound`[404] · `…InternalServerError`[500] · `TryGetRawError` | `Default` | `map/operations/RealTimeData.md` (RequestLiabilityRefresh); `Models/RefreshLiabilitiesRequest.cs`, `Models/RefreshCreditCards.cs`, `Models/RefreshLiabilitiesResponse.cs`, `Models/RefreshLiabilitiesTransaction.cs` |
| `RealTimeData.GetRefreshStatus` | `GetRefreshStatus(GetRefreshStatusRequest request, …)` — required: `UserId`, `ExtRequestId: string` | — (GET, both are path params) | `RefreshLiabilitiesResponse` → `Data[].RefreshTransactionStatus` (`IN_PROGRESS`/`COMPLETED`/`FAILED`). | Case A · `TryGetBadRequestResponse`[400] · `…Unauthorized`[401] · `…NotFound`[404]=no such refresh · `…InternalServerError`[500] · `TryGetRawError` | `Default` | `RealTimeData.md` (GetRefreshStatus); `Requests/RealTimeData/GetRefreshStatusRequest.cs` |

**Read-shape facts for feature 1/4 projection (from the liability response files):**
- `debtId` is the type-specific id field: `CreditCardResponse.CreditCardId (creditCardId)`, `StudentLoanResponse.StudentLoanId (studentLoanId)`, and `AutoLoanId`/`HomeLoanId`/`PersonalLoanId`/`MiscellaneousLiabilityId` on their responses (the path-param names on each `Update*` op confirm these exist; read the exact JSON names from each response file at edit time). Source: `Models/CreditCardResponse.cs`, `Models/StudentLoanResponse.cs`.
- `canBePaid` ← `capabilities.payments.billPayment.availability == Availability.Supported`. `CreditCardResponse.Capabilities: CapabilityMatrix?` (nullable); `StudentLoanResponse.Capabilities: CapabilityMatrix` (required). `CapabilityMatrix.Payments (payments): PaymentsCapability?` → `BillPayment (billPayment): Capability` (required). `Capability.Availability (availability): Availability` (required). Source: `Models/CapabilityMatrix.cs`, `Models/PaymentsCapability.cs`, `Models/Capability.cs`.
- `missing` ← when `billPayment.Availability == FieldError`, project `billPayment.FieldErrors (fieldErrors): FieldError[]?` → each `FieldError.Field (field): string` mapped to the feature-2 names. See UNVERIFIED note below and §3.
- `balance` ← credit card: `CreditCardResponse.BalanceDetails (balanceDetails): CreditCardBalanceDetails?.OutstandingBalance (outstandingBalance): double?`; loans: `<Loan>Response.BalanceDetails: LiabilityBalanceDetails.OutstandingBalance: double?`. Value is dollars (double). Source: `Models/CreditCardBalanceDetails.cs`, `Models/LiabilityBalanceDetails.cs`.
- Real-time **balance** refresh capability (`REALTIME_BALANCE`) exists **only on credit cards**: `CapabilityRefreshCreditCards` = {`RealtimeBalance`=`REALTIME_BALANCE`, `StatementSummary`, `AnnualPercentageRate`}; `CapabilityRefreshAutoLoans` = only `PayoffSummary`=`PAYOFF_SUMMARY`; `CapabilityRefreshStudentLoans` = only `LiabilityGroupPayoffQuote`. So "every debt that supports a balance refresh" = cards with `data.realtimeBalance.availability == SUPPORTED`. Source: `Models/Enums/CapabilityRefresh*.cs`, doc `business-rules/business-context/docs/real-time-balance.md`.

### Enum value tables (only those needed)

| Enum (source) | Members (C# → wire) |
| --- | --- |
| `Availability` (`Models/Enums/Availability.cs`) | `NotSupported`→`NOT_SUPPORTED`, `Supported`→`SUPPORTED`, `FieldError`→`FIELD_ERROR` |
| `RefreshTransactionStatus` (`Models/Enums/RefreshTransactionStatus.cs`) | `InProgress`→`IN_PROGRESS`, `Completed`→`COMPLETED`, `Failed`→`FAILED` |
| `CapabilityRefreshCreditCards` (`Models/Enums/CapabilityRefreshCreditCards.cs`) | `RealtimeBalance`→`REALTIME_BALANCE`, `StatementSummary`→`STATEMENT_SUMMARY`, `AnnualPercentageRate`→`ANNUAL_PERCENTAGE_RATE` |
| `State` (`Models/Enums/State.cs`) | US-state enum (open string enum). The app receives the billing-address state as a string and must resolve it to a `State` member via `TryGetKnownValue`; reject an unresolvable state with a `4xx` reason. Read members at edit time. |

All enums are `OpenStringEnum<T>` — not C# enums: compare with the static members (`== Availability.Supported`), resolve raw strings with `TryGetKnownValue`, branch with the generated `Match` (open `otherwise`/`TryGetUnknown`). See `dotnet-models`.

**UNVERIFIED — `missing` field-code catalogue.** `FieldError.Field` is a free-form `string`; the generated source does not enumerate the billPayment field codes (the docs show `CREDIT_CARD_NUMBER` only, for the `realtimeBalance` capability — `real-time-balance.md`). The exact codes a `billPayment` `FIELD_ERROR` emits, and their 1:1 correspondence to `accountNumber` / `billingAddress` / `cardExpiry`, can only be confirmed against sandbox traffic. **Defensive directive:** build an explicit, extensible code→name map (treat account-number-shaped codes, e.g. `CREDIT_CARD_NUMBER`/`ACCOUNT_NUMBER`, as `accountNumber`; address-shaped as `billingAddress`; expiry-shaped as `cardExpiry`); for any **unrecognised** code, surface the raw field string in `missing` rather than dropping it, and log it once so the map can be extended. Never present an empty `missing` for a debt whose `billPayment.availability == FIELD_ERROR`.

### Client construction / auth / servers

- **Auth: Bearer.** `options.BearerAuth = <Spinwheel:ApiKey>` sent as `Authorization: Bearer <key>` (`sdk-map.md` Servers & auth). Set in code → always wins over the SDK's env-var fallback.
- **Environment:** `options.Environment = ServerEnvironment.Sandbox` (test target).
- **2 server groups** (`sdk-map.md` Servers & auth). `Default`: `https://sandbox-api.spinwheel.io`; `Secure`: `https://secure-sandbox-api.spinwheel.io`. In scope, **only `UpdateCreditCard` resolves through `Secure`**; everything else through `Default`. The SDK picks the group per operation automatically.
- **Base-URL overrides (verbatim when set):** `Spinwheel:BaseUrl` → `options.Server.Default.Sandbox.BaseUrl`; `Spinwheel:SecureBaseUrl` → `options.Server.Secure.Sandbox.BaseUrl`. Apply each only when the config value is present; otherwise leave the SDK's sandbox default.
- **Construction:** `services.AddSpinwheelApiClient(options => { … })` (singleton). HttpClient ownership/lifetime → see trap note (load `dotnet-client-initialization`).

### CROSS-OPERATION INVARIANTS

| Invariant | Operations | Enforced where |
| --- | --- | --- |
| A `debtId` accepted by a detail/payable write must be a liability id the user actually holds (and its **type** decides which `Update*` op and which fields are legal) | `UpdateCreditCard`/`UpdateStudentLoan`/`UpdateAutoLoan`/`UpdateHomeLoan`/`UpdatePersonalLoan`/`UpdateMiscellaneousLiability` ← `GetUser` | In the feature-2 and feature-3 handlers: call `GetUser`, index the liability arrays by id to find the debt and its type, before issuing the write; unknown id → `404` with a reason (also enforced server-side, e.g. `updateCreditCard.5` `404 CREDIT_CARD_NOT_FOUND`). |
| Credit-card id sent for a balance refresh must be one of the user's own card ids with `realtimeBalance == SUPPORTED` | `RequestLiabilityRefresh` ← `GetUser` | In the feature-4 handler: build the `RefreshCreditCards` list solely from `GetUser` card ids whose `data.realtimeBalance.availability == Supported` (ids not belonging to the user → `400`, `requestLiabilityRefresh.3`; unsupported capability → `400 NOT_SUPPORTED`, `requestLiabilityRefresh.1`). |
| The linked Spinwheel `userId` must be a real user for this partner | all ops ← link store | Resolve the caller's linked `userId` from the store on every endpoint; optionally validate at link time by calling `GetUser` (a bad id → `404 User not found` on every op otherwise). (`getRefreshSubscriptions.1`.) |

---

## 3. Trap notes

- **Client/DI — HttpClient ownership & singleton lifetime.** Getting HttpClient lifetime or the DI registration wrong leaks sockets or captures a stale options object across weeks of uptime. State only that it matters here. **MUST load `dotnet-client-initialization`**.
- **Auth — missing/blank credential surfaces late.** An unset or blank `BearerAuth` throws `AuthSchemeException` on the *first call*, not at startup, unless you fail fast. **MUST load `dotnet-authentication`**.
- **Error boundary — which exceptions actually reach the catch, and Case A vs RawError accessors.** Every op here is Case A except nothing in scope is Case B; reading the typed payload wrong silently loses the server's reason. **MUST load `dotnet-error-handling`**.
- **Models — open enums, `OneOf`/unknown fields, nullable capability objects.** `Availability`/`State`/capability enums are open string enums (not C# enums); `CapabilityMatrix.Payments` and `CreditCardResponse.Capabilities` are nullable — a naive `.Payments.BillPayment` NREs. **MUST load `dotnet-models`**.
- **Resilience — what `Timeout` bounds, which verbs auto-retry, how to loop the refresh poll, and logging of bodies.** The 60-second refresh budget, the per-attempt timeout, and the fact that `POST` is not auto-retried while `GET`/`PUT` are, all live here; also which knob arms body logging. **MUST load `dotnet-configuration-resilience`**.
- **Calling endpoints — the per-op request record and the `…AsResult` sibling for reading status.** Feature 3 needs the non-throwing `…AsResult` form (or a per-call try/catch) so one debt's failure does not abort the batch. **MUST load `dotnet-calling-endpoints`**.
- **Testing — stub the HttpClient seam, fake the clock for the 60 s poll, construct SDK exceptions.** **MUST load `dotnet-testing`**.

Hazard (always listed): a body that does not match its declared type — a drifted/malformed **2xx** (a missing `required` member) or a **non-2xx** body that does not match the operation's generated `{Operation}Error` shape — surfaces as `ResponseDeserializationException`, an `ApiException` that keeps the HTTP status and names the target type but is **not** `ApiException<TError>`. A catch ladder that handles only `ApiException<TError>` lets it escape; it must also catch `ResponseDeserializationException` (or `ApiException`).

---

## 4. REQUIRED READING (load all before implementing)

- `spinwheel-api:dotnet-client-initialization` — step 1 (client & DI).
- `spinwheel-api:dotnet-authentication` — step 1 (bearer credential, fail-fast).
- `spinwheel-api:dotnet-calling-endpoints` — steps 3–6 (per-op request records, `…AsResult`).
- `spinwheel-api:dotnet-models` — steps 3–6 (open enums, nullable capability objects, address `State`).
- `spinwheel-api:dotnet-error-handling` — all write/read boundaries (Case A, `ResponseDeserializationException`). **Always required.**
- `spinwheel-api:dotnet-configuration-resilience` — steps 4,6 (timeout budget, retry verbs, poll loop, base-URL overrides, logging).
- `spinwheel-api:dotnet-testing` — test step.

---

## 5. PRODUCTION READINESS

| # | Concern | Decision |
| --- | --- | --- |
| 1 | Credential fail-fast | Bind `options.BearerAuth` from config `Spinwheel:ApiKey`. Add a startup guard (in `Program.cs` after config load, or in the DI extension) that throws if `Spinwheel:ApiKey` is null/blank, so the host refuses to start rather than throwing `AuthSchemeException` on the first call. Single-part credential — one non-blank check suffices. Source: `sdk-map.md` Servers & auth; `YOUR CALL — not in the map` for placement. |
| 2 | Secret sourcing & rotation | `SPINWHEEL_API_KEY` env var → loaded into .NET **user-secrets** under key `Spinwheel:ApiKey` (never written to any repo file — see Constraints). DI builds the options once when the singleton client is first resolved, so a rotated key takes effect only on process restart. Weeks-long uptime is acceptable per the task; no hot-rotation required. `YOUR CALL — not in the map`. |
| 3 | Total timeout budget | Feature 4 must answer within a bounded wall-clock: the poll loop is capped at **60 s** (task) via a `CancellationTokenSource` / clock, independent of the SDK per-attempt `options.Timeout`. The per-request `options.Timeout` bounds one HTTP attempt only — confirm what it bounds before setting the 60 s budget. Enforced in the feature-4 handler's poll loop. `MUST load dotnet-configuration-resilience`. |
| 4 | Write-retry ownership | SDK default `IdempotentMethods` = GET/HEAD/PUT/DELETE/OPTIONS. **`PATCH` (`Update*`) and `POST` (`RequestLiabilityRefresh`) are NOT auto-retried.** `Update*` are naturally idempotent (set a value); `RequestLiabilityRefresh` is guarded by the per-user `Converge` (row 9). Do not add the verbs to the retry set — a retried `RequestLiabilityRefresh` with a reused `extRequestId` → `400` (`requestLiabilityRefresh.4`). Source: `sdk-map.md` RetryOptions. |
| 5 | Idempotency & ambiguous writes | The SDK injects a fresh-GUID `Idempotency-Key` header on every non-GET (it is **not** a dedup key — `Api/*.cs`). The only real key is `RequestLiabilityRefresh`'s `extRequestId` (a request-record member), app-generated and app-stored. `Update*` ops carry no idempotency member; their reconciliation is that re-applying the same account number is a no-op, and `GetUser` reflects the result. Source: `dotnet-getting-started` Idempotency; `Models/RefreshLiabilitiesRequest.cs`. |
| 6 | Observability | Log each Spinwheel call at Information (operation, linked `userId`, outcome) and failures at Warning/Error with the status code and the server's reason read via the Case-A `TryGet…` accessor / `RawError.ReadAsString()`; capture `extRequestId` + `refreshTransactionId` for refreshes (`real-time-balance.md` checklist). `YOUR CALL — not in the map`. |
| 7 | Sensitive data | **In scope.** Feature 2/3 request bodies carry full card numbers (`UpdateCreditCardProfile.AccountNumber`), loan account numbers, and billing addresses — never log them. Keep `options.Logging.LogRequestBody` **off**, set `options.Logging.LoggerFactory` explicitly (so the `SPINWHEEL_API_LOG=trace` env var cannot arm body logging), and never echo a request body in app diagnostics on these paths. Source: `dotnet-getting-started` Sensitive data; `MUST load dotnet-configuration-resilience`. |
| 8 | Environment selection | Two server groups, each with Sandbox/Production. Deployments set `Spinwheel:ApiKey` (environment-specific) and `options.Environment`; sandbox is the SDK default and is a **declared** environment, so test traffic is kept off production by `Environment = Sandbox` plus sandbox keys. Optional `Spinwheel:BaseUrl`/`Spinwheel:SecureBaseUrl` override the `Default`/`Secure` sandbox base URLs verbatim. Source: `sdk-map.md` Servers & auth. |
| 9 | Repeats & races | See REPEATS. The one provider write that must converge is `RequestLiabilityRefresh`, keyed by the user; `Update*` are idempotent value-sets; the link `PUT` is an idempotent upsert. |
| 10 | Partial results | **N/A** — no paged read in scope. `GetUser` returns all liabilities in one response; `GetRefreshStatus` returns all transactions in one response. See PAGED READS. |
| 11 | Unknown outcomes | A `RequestLiabilityRefresh` whose connection drops after the server may have started the refresh is settled by the stored `extRequestId`: the next feature-4 request for that user polls `GetRefreshStatus` with it (finding the in-flight/started refresh) instead of starting a second one. See REPEATS. |

**REPEATS**

| Write | The key | How the provider shows it is done | Where in the code |
| --- | --- | --- | --- |
| `RequestLiabilityRefresh` (feature 4) | the Spinwheel `userId` (one in-flight balance refresh per user); carried on the wire as the app-generated, app-stored `extRequestId` for that user | `GetRefreshStatus(userId, extRequestId)` returns the refresh's transactions; a stored, non-terminal `extRequestId` means one is in progress — poll it rather than start another. A reused `extRequestId` on a fresh start → `400` duplicate. | `SpinwheelDebtService.StartOrAdoptRefreshAsync` (per-user `SemaphoreSlim` from `DebtLinkStore.GetRefreshTurn`; stores the `extRequestId` via `SetInFlightRefresh` **before** the write; on failure re-finds via `GetRefreshStatusAsync`) |
| `Update*` detail write (feature 2 & per-debt in feature 3) | (user, debtId, submitted field values) | `GetUser` reflects the stored account number / the recomputed `billPayment` capability; re-applying the same values is a no-op. | `SpinwheelDebtService.SaveOneAsync` → `SaveCreditCardAsync` / `SaveStudentLoanAsync` / `SaveLiabilityAsync` |
| `PUT /api/debts/link` (app-local, not a Spinwheel write) | the shopper's JWT identity | the link store row for that shopper; upsert is idempotent. | `LinkDebtsEndpoint` → `SpinwheelDebtService.LinkUser` → `DebtLinkStore.Link` (idempotent upsert) |

Run each through the `Converge` order (find-by-key → record found is success → else write → on refusal/transport-fail/timeout, find again). For feature 4 specifically: find = `GetRefreshStatus` with the stored `extRequestId`; a non-terminal result is the in-flight refresh; only when no stored id exists do you start a new refresh. **No claim row / lock / marker may outlive the request** beyond the stored `extRequestId`, which is itself reconciled against `GetRefreshStatus` (a stale stored id whose refresh is terminal → start a fresh one). `MUST load dotnet-configuration-resilience` (Converge helper).

**PAGED READS**

`none` — no operation in scope paginates.

---

## 6. Assumptions & Blockers

**Assumptions**

1. **Feature 3 = per-liability `Update*` + capability re-read, not `MatchLiabilities`.** The task's candidate list suggested `MatchLiabilities`, but its contract (bring-your-own liabilities, one-time-per-user `409`, `liabilityMatchApiEnabled` partner flag, a large required field set per item) does not fit "save the account number/address/expiry the shopper typed for a debt already on their profile, then re-check payability." I mapped feature 3 to the six `Update*` ops + one `GetUser`. If the brand actually intends bring-your-own-liability matching, this is a scope change requiring re-planning.
2. **Debt `type` is derived from which `UserProfile` array the liability sits in** (`creditCards`→`creditCard`, `studentLoans`→`studentLoan`, `autoLoans`→`autoLoan`, `homeLoans`→`homeLoan`, `personalLoans`→`personalLoan`, `miscellaneousLiabilities`→`other`). The liability's own `type` enum (`LiabilityType`) is about fund allocation, not the debt kind, so it is not used. Application mapping — `YOUR CALL — not in the map`.
3. **Field applicability by type (important).** The SDK only accepts: `cardExpiry` on **credit cards** (`UpdateCreditCardProfile.ExpirationDate`); `billingAddress` on **student loans** (`UpdateStudentLoanRequest.Creditor.BillingAddress`); `accountNumber` on **all** types. A feature-2/3 request that sends `cardExpiry` for a non-card, or `billingAddress` for a non-student-loan, has no SDK home. Assumed behaviour: apply the fields the debt's type supports and answer `4xx`/a per-debt `reason` for fields the type cannot carry. `YOUR CALL — not in the map`.
4. **"Refresh balances" means the `REALTIME_BALANCE` capability, which exists only on credit cards.** Auto/student-loan refreshes are payoff quotes, not balances. So feature 4 refreshes cards with `data.realtimeBalance.availability == SUPPORTED`; "none supports a refresh → 409" = the user has no such card. If the brand wants loan payoff refreshes too, that is additional scope. Grounded in `CapabilityRefresh*` enums + `real-time-balance.md`.
5. **`balance` in dollars** is taken from `balanceDetails.outstandingBalance` (double), falling back to statement data where `balanceDetails` is absent. Exact precedence is `YOUR CALL — not in the map`.
6. **The shopper → Spinwheel `userId` link is stored in a new durable store** (a small EF Core entity in `ApplicationCore/Entities` persisted via `CatalogContext` + `IRepository<T>`, keyed by the JWT identity). It must survive restarts (weeks of uptime), so it is persisted, not in-memory. The per-user in-flight `extRequestId` for feature 4 is likewise stored durably (same mechanism or a cache with a bounded TTL). `YOUR CALL — not in the map`; the main agent picks the exact entity/table against the repo's conventions (exemplar: `src/Infrastructure/Data/CatalogContext.cs`, `src/ApplicationCore/Entities/BuyerAggregate/Buyer.cs`, `src/PublicApi/CatalogItemEndpoints/CreateCatalogItemEndpoint.cs` for the `MinimalApi.Endpoint` `IEndpoint<…>` pattern).
7. **Caller identity** comes from the validated JWT `ClaimsPrincipal` on `HttpContext` (the project uses `AddJwtBearer`); the handler reads the subject/name claim to key the link store. Confirmed auth wiring in `src/PublicApi/Program.cs`; the exact claim is `YOUR CALL — not in the map`.

**Blockers**

None that stop planning. All four features map to shipped operations with no capability gap. The only live-traffic-dependent item is the `missing` field-code catalogue (§2 UNVERIFIED), handled defensively rather than left open.

---

## 7. Source labels

Every §2 row cites its map page and the source file(s) read. `UNVERIFIED`: the `missing` field-code→name mapping (§2) — implemented defensively in `SpinwheelDebtService.MapFieldToDetailName` (shape-matched; unrecognised codes surfaced verbatim and logged once).

The `YOUR CALL — not in the map` items, now settled against the task and the code:

- **Link store & its persistence, and the in-flight-refresh store** → a process-wide in-memory singleton, `DebtLinkStore` (`ConcurrentDictionary` for links; per-user `SemaphoreSlim` + stored `extRequestId` for refresh coordination). Chosen over a durable EF store because the task states the app runs for weeks without a restart (so in-process state fits "link once"), the refresh pick-up is inherently per-process coordination a database would not improve for a single process, and the app applies EF migrations at startup (`CatalogContextSeed` calls `Database.Migrate()`) so a new `DbSet` would need a generated migration against a SQL Server the sandbox test path cannot provision. Registered in `SpinwheelServiceCollectionExtensions`.
- **Debt `type` derivation** → from which `UserProfile` array the liability sits in; `SpinwheelDebtService.ProjectDebts` / `BuildTypeIndex`.
- **Field-applicability-by-type** → apply the fields a type supports; reject an unsupported field with a `400` + reason before any write; `SaveCreditCardAsync` / `SaveStudentLoanAsync` / `SaveLiabilityAsync`.
- **`balance` precedence** → `balanceDetails.outstandingBalance` in dollars, `0` when absent (statement fallback deliberately not used — `outstandingBalance` is the current balance); `SpinwheelDebtService.ToView`.
- **Credential fail-fast placement** → `AddOptions<SpinwheelSettings>().ValidateDataAnnotations().Validate(...).ValidateOnStart()` in `SpinwheelServiceCollectionExtensions` (the host refuses to start on a missing/blank `Spinwheel:ApiKey`).
- **JWT claim** → `ClaimTypes.Name` (the username the app's `IdentityTokenClaimService` puts in the token); `DebtEndpointHelpers.GetCallerId`.
- **Logging posture** → Information for calls/outcomes, Warning/Error with status + server reason on failure; `options.Logging.LogRequestBody` kept off (card/bank numbers travel in request bodies); `SpinwheelServiceCollectionExtensions` + the per-method logging in `SpinwheelDebtService`.

**Sandbox verification note (recorded at implementation time):** the provided sandbox key does **not** have the Secure API enabled (the secure host answers `403 "Secure endpoint access denied"`), so `UpdateCreditCard` returns `403`, which the error boundary maps to a caller-facing `502` (our-config fault, not the caller's). Populated-liability and successful-refresh paths require an OTP-verified user with an ordered debt profile, which cannot be provisioned headlessly (the OTP is delivered by SMS); those paths are covered by `SpinwheelDebtServiceTests` against the SDK's HTTP stub seam, while `DebtManagerSandboxTests` exercises every endpoint end-to-end against the real sandbox (auth, wiring, empty-liability projection, 404/409/400 paths) with a freshly connected sandbox user.
