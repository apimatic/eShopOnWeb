using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Operator: PayPal's own transaction record for a range, lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, OrderPaymentService service, CancellationToken ct) =>
            {
                static DateTimeOffset? Parse(string? s) =>
                    // an unescaped '+' in a query string arrives as a space
                    s is not null && DateTimeOffset.TryParse(s.Trim().Replace(' ', '+'), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
                var f = Parse(from);
                var t = Parse(to);
                if (f is null || t is null)
                    throw new PaymentException(400, "invalid_request", "from and to are required ISO-8601 date-times.");
                return Results.Ok(await service.ReconcileAsync(f.Value, t.Value, ct));
            })
            .Produces<ReconciliationReport>()
            .WithTags("PaymentEndpoints");
    }
}
