using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;
using Admin = BlazorShared.Authorization.Constants.Roles;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

/// <summary>Operator: PayPal's own transaction record for a date range lined up against eShop orders.</summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = Admin.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (DateTimeOffset from, DateTimeOffset to, PaymentService payments, CancellationToken ct) =>
                Results.Ok(await payments.ReconcileAsync(from, to, ct)))
            .WithTags("ReconciliationEndpoints");
    }
}
