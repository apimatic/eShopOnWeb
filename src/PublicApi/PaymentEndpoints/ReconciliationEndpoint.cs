using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's own transaction record for a date range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = EndpointAuth.Admins, AuthenticationSchemes = EndpointAuth.Scheme)] async
            (string? from, string? to, ReconciliationService reconciliation, CancellationToken ct) =>
            {
                if (!ReconciliationService.TryParseRange(from, to, out var start, out var end, out var error))
                    return Results.BadRequest(new BlazorShared.Models.ErrorDetails { StatusCode = 400, Message = error });
                return Results.Ok(await reconciliation.ReconcileAsync(start, end, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }
}
