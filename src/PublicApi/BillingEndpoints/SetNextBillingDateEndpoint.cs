using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Sets the date a subscriber is next billed (staff)
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequestBody request, BillingService billing, CancellationToken ct) => await HandleAsync(subscriptionId, request, billing, ct))
            .Produces<SubscriptionDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, NextBillingDateRequestBody request, BillingService billing, CancellationToken ct)
    {
        return Results.Ok(await billing.SetNextBillingDate(subscriptionId, request.Resolve(), ct));
    }
}
