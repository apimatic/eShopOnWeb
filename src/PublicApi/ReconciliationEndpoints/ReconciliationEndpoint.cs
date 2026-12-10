using System;
using System.Globalization;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.PayPal;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

/// <summary>Operator: PayPal's own record of transactions for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = PaymentAuth.Admin, AuthenticationSchemes = PaymentAuth.Scheme)] async (string? from, string? to,
                ReconciliationService service, CancellationToken ct) =>
            {
                if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    throw PaymentException.BadRequest("from and to are required ISO-8601 date-times.");
                return Results.Ok(await service.ReconcileAsync(f, t, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("ReconciliationEndpoints");
    }

    private static bool TryParse(string? s, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
}
