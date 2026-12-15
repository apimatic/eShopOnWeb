using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBillingEndpoints;

/// <summary>
/// Staff set the date a subscriber is next billed.
/// </summary>
public class AdminSubscriptionNextBillingDateEndpoint
    : IEndpoint<IResult, int, NextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing) =>
                    await HandleAsync(subscriptionId, request, billing))
            .Produces<SubscriptionDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing)
    {
        var subscription = await billing.SetNextBillingDateAsync(
            subscriptionId, request.Date, billing.RequestAborted);
        return Results.Ok(subscription);
    }
}
