using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's transaction record for a range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (System.DateTimeOffset? from, System.DateTimeOffset? to, ReconciliationService reconciliation, CancellationToken ct) =>
                await PaymentEndpointSupport.RunAsync(async () =>
                {
                    if (from is null || to is null) return Results.BadRequest(new { statusCode = 400, message = "'from' and 'to' (ISO-8601 date-times) are required." });
                    return Results.Ok(await reconciliation.ReportAsync(from.Value, to.Value, ct));
                }))
            .WithTags("PaymentEndpoints");
    }
}
