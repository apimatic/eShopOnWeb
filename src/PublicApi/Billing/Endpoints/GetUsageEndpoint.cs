using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class GetUsageEndpoint : BillingEndpoint<UsageRequest>, IEndpoint<IResult, UsageRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public GetUsageEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int subscriptionId, string? date, ClaimsPrincipal user) =>
                    await HandleAsync(new UsageRequest { SubscriptionId = subscriptionId, Date = date }, user))
            .Produces<UsageDayDto>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(UsageRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(UsageRequest request, ClaimsPrincipal user)
    {
        var date = ParseDate(request.Date, "date");
        var username = RequireUsername(user);
        var usage = await _billing.GetUsageAsync(username, request.SubscriptionId, date);
        return Results.Ok(usage);
    }
}
