using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the authenticated shopper's subscriptions as reported by Maxio.
/// </summary>
public class MySubscriptionListEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    private readonly SubscriptionOwnerResolver _ownerResolver;

    public MySubscriptionListEndpoint(SubscriptionOwnerResolver ownerResolver)
    {
        _ownerResolver = ownerResolver;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (IMaxioBillingService billingService) => await HandleAsync(billingService))
            .Produces<MySubscriptionListResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioBillingService billingService)
    {
        var owner = await _ownerResolver.ResolveAsync();
        var subscriptions = await billingService.GetSubscriptionsAsync(owner);

        var response = new MySubscriptionListResponse();
        response.Subscriptions.AddRange(subscriptions.Select(s => new SubscriptionDto
        {
            Id = s.Id,
            Reference = s.Reference,
            State = s.State,
            PlanHandle = s.PlanHandle,
            PlanName = s.PlanName,
            Price = s.Price,
            Interval = s.Interval,
            IntervalUnit = s.IntervalUnit,
            PricePointName = s.PricePointName,
            NextBillingDate = s.NextBillingDate,
            CurrentPeriodEndsAt = s.CurrentPeriodEndsAt,
            ActivatedAt = s.ActivatedAt,
            CustomerId = s.CustomerId
        }));

        return Results.Ok(response);
    }
}
