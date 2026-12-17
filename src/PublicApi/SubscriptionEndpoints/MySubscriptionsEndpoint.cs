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

public class MySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
                async (ISubscriptionBillingService billingService, HttpContext httpContext, CancellationToken cancellationToken) =>
                {
                    return await HandleAsync(billingService, httpContext, cancellationToken);
                })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionBillingService billingService)
    {
        return HandleAsync(
            billingService,
            _httpContextAccessor.HttpContext ?? new DefaultHttpContext(),
            CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        ISubscriptionBillingService billingService,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var userName = httpContext.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return SubscriptionEndpointResults.Unauthorized();
        }

        var response = new ListMySubscriptionsResponse();
        try
        {
            var result = await billingService.GetMySubscriptionsAsync(
                userName,
                response.CorrelationId(),
                cancellationToken);
            response.Subscriptions.AddRange(result.Subscriptions);
            response.CustomerId = result.CustomerId;
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
