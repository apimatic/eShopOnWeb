using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Sets the date a subscription is next billed.
/// </summary>
public class AdminSubscriptionNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, NextBillingDateRequest request, MaxioBillingService billing, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var date = BillingEndpointHelpers.FirstNonEmpty(request.Date, request.NextBillingDate);
                return Results.Ok(await billing.SetNextBillingDateAsync(user, subscriptionId, date, cancellationToken));
            })
            .Produces<SubscriptionDto>()
            .WithTags("AdminBillingEndpoints");
    }
}
