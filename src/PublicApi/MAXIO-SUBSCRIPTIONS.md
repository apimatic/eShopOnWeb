# Maxio subscription billing (PublicApi)

Endpoints (JWT; identity from the token): `GET /api/subscription-plans`, `POST /api/subscriptions` (`{"planHandle":"..."}`),
`GET /api/my-subscriptions`, `POST /api/subscriptions/{id}/switch` (`{"planHandle":"..."}`), `POST /api/subscriptions/{id}/cancel`.

Configuration (section `Maxio`): `ApiKey`, `Subdomain`, `ProductFamilyHandle` (required; the host refuses to start without them),
`BaseUrl` (optional, used verbatim), `AttemptTimeoutSeconds`, `RequestBudgetSeconds`.

```
cd src/PublicApi
dotnet user-secrets set "Maxio:ApiKey" "<from MAXIO_API_KEY>"
dotnet user-secrets set "Maxio:Subdomain" "<from MAXIO_SITE_SUBDOMAIN>"
dotnet user-secrets set "Maxio:ProductFamilyHandle" "<from MAXIO_DEFAULT_PRODUCT_FAMILY>"
```

The Maxio SDK is a machine-local `ProjectReference` into the maxio plugin install; re-point it on another machine.
