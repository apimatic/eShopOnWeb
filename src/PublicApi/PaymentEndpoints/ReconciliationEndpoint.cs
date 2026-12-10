using System;
using System.Globalization;
using System.Threading;
using BlazorShared.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's own transaction record for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
                [Authorize(Roles = Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (string from, string to, ReconciliationService service, CancellationToken ct) =>
                {
                    if (!TryParse(from, out var f) || !TryParse(to, out var t))
                    {
                        throw PaymentException.BadRequest("'from' and 'to' must be ISO-8601 date-times.");
                    }

                    return Results.Ok(await service.BuildAsync(f, t, ct));
                })
            .Produces<ReconciliationReport>()
            .WithTags("OrderPaymentEndpoints");
    }

    private static bool TryParse(string? value, out DateTimeOffset result) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);
}
