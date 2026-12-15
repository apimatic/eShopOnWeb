using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.AdminPlanEndpoints;

/// <summary>
/// Staff set the date a subscriber is next billed.
/// </summary>
public class AdminSubscriptionNextBillingDateEndpoint
    : IEndpoint<IResult, SetNextBillingDateRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SetNextBillingDateRequest request, MaxioBillingService billing, CancellationToken cancellationToken) =>
            {
                request.SubscriptionId = subscriptionId;
                return await HandleAsync(request, billing, cancellationToken);
            })
            .Produces<SubscriptionViewResponse>()
            .WithTags("AdminPlanEndpoints");
    }

    public Task<IResult> HandleAsync(SetNextBillingDateRequest request, MaxioBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    public async Task<IResult> HandleAsync(
        SetNextBillingDateRequest request,
        MaxioBillingService billing,
        CancellationToken cancellationToken)
    {
        if (request.Date == default)
        {
            return Results.BadRequest(new { message = "A billing date in YYYY-MM-DD format is required." });
        }

        try
        {
            var subscription = await billing.SetNextBillingDateAsync(
                request.SubscriptionId,
                request.Date,
                cancellationToken);
            return Results.Ok(new SubscriptionViewResponse { Subscription = subscription });
        }
        catch (MaxioApiException ex)
        {
            return MaxioEndpointResults.FromException(ex);
        }
    }
}
