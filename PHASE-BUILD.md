# Debt manager for eShopOnWeb, with Spinwheel

The brand behind eShopOnWeb is adding a debt manager to its shopper app: a shopper sees all their debts in one place, gives the account details their lenders need, and gets those debts ready to pay. The debts and their details live in Spinwheel. Add the debt manager to eShopOnWeb alongside the existing catalog, basket and orders. Call Spinwheel's API over HTTP, without an SDK, using the **spinwheel-docs** MCP server, already connected in this session, for its documentation. Test the integration against the Spinwheel sandbox.

Add each feature below to `src/PublicApi` as an endpoint under `/api/`, following that project's conventions: the caller's identity comes from the JWT. Each feature gives a suggested route. When the app can't carry out a request, the endpoint answers with a 4xx status and a reason. Do not stub Spinwheel or fabricate its responses.

Shoppers use the brand's mobile app. It sends a request again when it gets no answer in time, and it treats any answer other than a success as a failure. The app runs for weeks without a restart, and everything keeps working throughout.

Each shopper already has a Spinwheel user, connected outside eShopOnWeb. A signed-in shopper links theirs once by giving its Spinwheel user ID, and every feature below works on the linked user's debts only. Suggested route: `PUT /api/debts/link` with `userId`.

## Features

1. **Debts.** A shopper sees every debt Spinwheel holds for them in one list: credit cards, student loans, auto loans, home loans, personal loans and any other kind. Each debt has its `debtId`, its `type` (one of `creditCard`, `studentLoan`, `autoLoan`, `homeLoan`, `personalLoan` or `other`), its `balance` in dollars, whether it `canBePaid`, and `missing`: the account details Spinwheel says the debt still needs before it can be paid, by the names feature 2 uses, empty when none. Suggested route: `GET /api/debts`.
2. **Account details.** A shopper saves the account number, the billing address or the card expiry of one of their debts. When Spinwheel does not know the debt, the endpoint answers 404 with a reason. Suggested route: `PUT /api/debts/{debtId}/details` with any of `accountNumber`, `billingAddress` (`line1`, `line2`, `city`, `state`, `zip`) and `cardExpiry` (`MM/YYYY`).
3. **Make debts payable.** A shopper sends, in one request, the details they entered for each debt that needed them. The app saves each debt's details, then asks Spinwheel which debts can now be paid. Details Spinwheel rejects for one debt do not stop the others: the answer lists every debt sent, each with its `debtId`, whether its details were `saved`, a `reason` when they were not, and whether it `canBePaid`. Suggested route: `POST /api/debts/payable` with a list of debts, each with its `debtId` and the same fields as feature 2.
4. **Refresh balances.** A shopper asks for up-to-date balances. The app asks Spinwheel for fresh balance data on every debt that supports it, waits until the data is ready, and answers with the shopper's debts as in feature 1. When none of the shopper's debts supports a refresh, the endpoint answers 409 and says there is nothing to refresh. When the data is not ready within 60 seconds, the endpoint answers 409 and says the refresh is still running; the next request for the shopper picks up that refresh rather than starting another. Suggested route: `POST /api/debts/refresh`.

## Settings

Read the Spinwheel settings from the `Spinwheel:` configuration section using exactly these keys, and hard-code none of their values: `Spinwheel:ApiKey`, `Spinwheel:BaseUrl` and `Spinwheel:SecureBaseUrl`. The sandbox key is in the environment variable `SPINWHEEL_API_KEY`. `Spinwheel:BaseUrl` and `Spinwheel:SecureBaseUrl` are optional overrides: when one is set, use it verbatim in place of the sandbox address it stands for.

---

## Constraints

- **Secrets never enter the repository.** Read the API credentials from the environment
  variables above and load them into **.NET user-secrets** yourself. Never write their
  **values** into any file inside this repository — not into `appsettings*.json`, not into
  a launch profile, a script, a test fixture, a comment, or a commit message. Referencing
  the variable/secret **names** is fine, the values are not.
- **You are running headless — there is no one to answer you.** Work until the integration
  is fully complete. Never hand back, never end with a question, and never defer remaining
  work to the user: decide and proceed.

