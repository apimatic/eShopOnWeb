using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio.Endpoints;

public class SetNextBillingDateEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, NextBillingDateRequest request, ClaimsPrincipal user, MaxioBillingService billing, CancellationToken ct) =>
                await MaxioEndpointResults.ExecuteAsync(ct, async token =>
                {
                    MaxioEndpointResults.RequireUsername(user);
                    var date = string.IsNullOrWhiteSpace(request.Date) ? request.NextBillingDate : request.Date;
                    if (string.IsNullOrWhiteSpace(date))
                    {
                        throw new MaxioOperationException(400, "date is required in YYYY-MM-DD format.");
                    }

                    var subscription = await billing.SetNextBillingDateAsync(subscriptionId, date, token);
                    return Results.Ok(subscription);
                }))
            .Produces<SubscriptionDto>()
            .WithTags("AdminEndpoints");
    }
}
