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
/// Shows the metered usage of a subscription on one day
/// </summary>
public record UsageRequest(ClaimsPrincipal User, int Id, string? Date, CancellationToken Ct);

public class SubscriptionUsageEndpoint : IEndpoint<IResult, UsageRequest, MaxioBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, string? date, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
            {
                return await HandleAsync(new UsageRequest(user, subscriptionId, date, ct), svc);
            })
            .Produces<UsageForDayResponse>()
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(UsageRequest r, MaxioBillingService svc)
    {
        return Results.Ok(await svc.UsageAsync(r.User, r.Id, r.Date, r.Ct));
    }
}
