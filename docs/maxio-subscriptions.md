# Maxio subscriptions — how to verify

Settings (`Maxio:` section; secrets via user-secrets or `Maxio__*` env vars — never in the repo):
`Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, optional `Maxio:BaseUrl` (used verbatim),
optional `Maxio:PaymentCollectionMethod` (default `remittance`), `Maxio:CallBudgetSeconds` (default 30).
The host refuses to start if a required one is blank.

1. `cd src/PublicApi`; load secrets once:
   `dotnet user-secrets set Maxio:ApiKey "$MAXIO_API_KEY"` (same for `Maxio:Subdomain` ← `MAXIO_SITE_SUBDOMAIN`, `Maxio:ProductFamilyHandle` ← `MAXIO_DEFAULT_PRODUCT_FAMILY`).
2. Run (no SQL Server needed): `DOTNET_ROLL_FORWARD=Major UseOnlyInMemoryDatabase=true ASPNETCORE_ENVIRONMENT=Development dotnet run --urls "https://localhost:59463"` (detached).
3. Token: `POST https://localhost:59463/api/authenticate` `{"username":"demouser@microsoft.com","password":"Pass@word1"}`.
4. `GET /api/subscription-plans` → plans of the family (`eshop-pro`, `basic-plan`, …).
5. `POST /api/subscriptions` `{"planHandle":"eshop-pro"}` (send it twice / concurrently: same subscription id each time).
6. `GET /api/my-subscriptions` → plan, price, state, next billing date.
7. `POST /api/subscriptions/{id}/switch` `{"planHandle":"basic-plan"}`; `POST /api/subscriptions/{id}/cancel`.
8. Another user's id → 404; unknown plan → 400; no token → 401.
