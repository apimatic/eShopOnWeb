using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's record of transactions for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation", [Authorize(Roles = PaymentHttp.Admin, AuthenticationSchemes = PaymentHttp.Scheme)] async
            (string? from, string? to, ReconciliationService svc, ILogger<ReconciliationEndpoint> log) =>
            await PaymentHttp.Run(log, async () =>
            {
                if (!DateTimeOffset.TryParse(from, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var f) ||
                    !DateTimeOffset.TryParse(to, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
                    throw new PaymentRuleException(400, "'from' and 'to' are required ISO-8601 date-times.");
                return Results.Ok(await svc.RunAsync(f.ToUniversalTime(), t.ToUniversalTime()));
            }))
            .WithTags("ReconciliationEndpoint");
    }
}
