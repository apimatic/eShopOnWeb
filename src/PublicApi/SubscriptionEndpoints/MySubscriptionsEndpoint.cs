using System.Threading;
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
/// List the calling user's subscriptions (their account view of Maxio subscription state)
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioSubscriptionService service) =>
            {
                return await HandleAsync(service);
            })
           .Produces<ListMySubscriptionsResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext;
        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;

        var username = context is null ? null : SubscriptionUser.GetUsername(context.User);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var result = await service.GetMySubscriptionsAsync(username!, cancellationToken);

        if (!result.IsSuccess)
        {
            return SubscriptionErrorResults.Failure(result);
        }

        var response = new ListMySubscriptionsResponse();

        foreach (var subscription in result.Value)
        {
            response.Subscriptions.Add(new CustomerSubscriptionDto
            {
                Id = subscription.Id,
                State = subscription.State,
                Reference = subscription.Reference,
                CreatedAt = subscription.CreatedAt,
                CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
                NextBillingAt = subscription.NextBillingAt,
                ProductPriceInCents = subscription.ProductPriceInCents,
                ProductHandle = subscription.ProductHandle,
                ProductName = subscription.ProductName
            });
        }

        return Results.Ok(response);
    }
}