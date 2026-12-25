# API Endpoints

This folder demonstrates how to configure API endpoints as individual classes. You can compare it to the traditional controller-based approach found in /Web/Controllers/Api.


## Recurring subscriptions

PublicApi exposes JWT-protected `GET /api/subscription-plans`, `POST /api/subscriptions` and `GET /api/my-subscriptions`. POST accepts `{"planHandle":"..."}`. Products come from the configured family, not numeric IDs in this repository. The plan response reports `truncated` if its bounded page scan is incomplete. A repeated request for the same user and plan returns the existing subscription. An HTTP 202 means the outcome is still being reconciled; the account endpoint also reports `pending` while any claim remains unresolved.

Enrollment uses invoice collection: remittance for relationship-invoicing sites and invoice for legacy sites. The provider creates an invoice rather than collecting a card at signup. Automatic invoice emails are disabled on the subscription. The API shows the provider's state, recurring price and next period end; active does not mean the invoice has been paid. This flow intentionally does not collect payment details. Development and Testing require a Maxio site marked as a test site.

Configuration is bound from `Maxio:ApiKey`, `Maxio:Subdomain`, `Maxio:ProductFamilyHandle`, and the optional `Maxio:BaseUrl` (an absolute API base URL used verbatim). Set these through user-secrets or the equivalent double-underscore environment keys. `Jwt:SigningKey` must contain at least 32 UTF-8 bytes and must be shared with the Web host if its token endpoint is used; configure it independently in each deployment's secret store. Existing tokens signed with the old published reference-app key are invalid. Credentials are captured at startup; restart after rotation. Demo accounts are created only in Development and Testing. Existing production databases must be checked for previously seeded demo accounts.

The included SDK is referenced in place from the installed Maxio plugin; set the MSBuild property `MaxioSdkProject` to that installation's `sdk/dotnet/src/MaxioAdvancedBilling/MaxioAdvancedBilling.csproj` if it is elsewhere. CI and deployment build hosts need the plugin SDK source installed. Do not commit secrets.

The identity database stores a claim before each provider write; the migration creates `BillingClaims`. A background worker and subsequent requests look up unresolved references. A claim can remain pending indefinitely if the provider cannot prove the outcome, including if the process stops immediately before sending a write. Operators must investigate the provider reference before any manual repair; blindly deleting claims can create duplicate subscriptions. Use a durable shared SQL identity database for real deployments. In-memory mode loses users and claims on restart and cannot protect against duplicates across restarts or instances.

### Local sandbox check (PowerShell)

The current machine's Maxio environment variables have been copied into PublicApi user-secrets; a separate generated JWT key has been stored for both hosts. From the repository root:

```powershell
$env:UseOnlyInMemoryDatabase = 'true'
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project src/PublicApi --launch-profile PublicApi
```

In another PowerShell session (trust the development certificate or use `-SkipCertificateCheck` only for this local check):

```powershell
$base = 'https://localhost:57623'
$login = Invoke-RestMethod -SkipCertificateCheck -Method Post "$base/api/authenticate" -ContentType 'application/json' -Body (@{ username='demouser@microsoft.com'; password='Pass@word1' } | ConvertTo-Json)
$headers = @{ Authorization = "Bearer $($login.token)" }
Invoke-RestMethod -SkipCertificateCheck "$base/api/subscription-plans" -Headers $headers
Invoke-RestMethod -SkipCertificateCheck -Method Post "$base/api/subscriptions" -Headers $headers -ContentType 'application/json' -Body '{"planHandle":"eshop-pro"}'
Invoke-RestMethod -SkipCertificateCheck "$base/api/my-subscriptions" -Headers $headers
```

Repeat the POST in the same run to confirm it returns the same subscription. This creates a sandbox subscription and invoice. Stop the host with Ctrl+C when finished. Existing reference-app NuGet packages have vulnerability warnings and should be updated before production deployment.
