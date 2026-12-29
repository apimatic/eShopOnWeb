using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Lists the subscription plans on offer</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct) =>
        SubscriptionEndpointSupport.Run(async () =>
        {
            var catalog = await service.ListPlansAsync(ct);
            return Results.Ok(new ListSubscriptionPlansResponse(System.Guid.NewGuid())
            {
                Truncated = catalog.Truncated,
                Plans = catalog.Plans.Select(p => new SubscriptionPlanDto
                {
                    Handle = p.Handle, Name = p.Name, Description = p.Description, PriceInCents = p.PriceInCents,
                    Price = p.Price, Interval = p.Interval, IntervalUnit = p.IntervalUnit,
                }).ToList(),
            });
        });
}
