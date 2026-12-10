using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Staff: set the date a subscriber is next billed
/// </summary>
public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateRequest request, IBillingService billing, CancellationToken ct) =>
                await BillingEndpointSupport.ExecuteAsync(async () => BillingEndpointSupport.TryParseDate(request?.Date, out var day) ? Results.Ok(await billing.SetNextBillingDateAsync(subscriptionId, day, ct)) : BillingEndpointSupport.Problem(400, "date is required, as YYYY-MM-DD.")))
           .Produces<NextBillingDateDto>()
           .WithTags("BillingEndpoints");
    }
}
