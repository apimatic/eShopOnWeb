using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class AdminSetNextBillingDateEndpoint : BillingEndpoint<SetNextBillingDateRequest>, IEndpoint<IResult, SetNextBillingDateRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public AdminSetNextBillingDateEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(
                    Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, SetNextBillingDateRequest request, ClaimsPrincipal user) =>
                {
                    request.SubscriptionId = subscriptionId;
                    return await HandleAsync(request, user);
                })
            .Produces<SubscriptionDto>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(SetNextBillingDateRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(SetNextBillingDateRequest request, ClaimsPrincipal user)
    {
        if (request is null)
        {
            throw new MaxioBillingException(400, "A request body with a next billing date is required.");
        }

        var date = ParseDate(request.ResolveDate(), "date");
        var when = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        var subscription = await _billing.SetNextBillingDateAsync(request.SubscriptionId, when);
        return Results.Ok(subscription);
    }
}
