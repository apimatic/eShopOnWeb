using System;
using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.OrderEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (string? from, string? to, PaymentService svc) =>
                ApiResults.Run(async () =>
                {
                    const DateTimeStyles styles = DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal;
                    if (!DateTimeOffset.TryParse(from, CultureInfo.InvariantCulture, styles, out var f) ||
                        !DateTimeOffset.TryParse(to, CultureInfo.InvariantCulture, styles, out var t))
                        throw new PaymentException(400, "invalid_range", "'from' and 'to' must be ISO-8601 date-times.");
                    return await svc.ReconcileAsync(f, t, default);
                }))
            .WithTags("ReconciliationEndpoints");
    }
}
