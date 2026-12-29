using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's transactions for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = ApiResults.Admins, AuthenticationSchemes = ApiResults.Scheme)] (DateTimeOffset? from, DateTimeOffset? to, ReconciliationService svc) =>
                ApiResults.Run(async () =>
                {
                    if (from is null || to is null) throw PaymentException.Invalid("'from' and 'to' (ISO-8601 date-times) are required.");
                    return Results.Ok(await svc.ReconcileAsync(from.Value, to.Value));
                }))
            .WithTags("PaymentEndpoints");
    }
}
