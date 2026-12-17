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

public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListSubscriptionPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
                async (ISubscriptionBillingService billingService, HttpContext httpContext, CancellationToken cancellationToken) =>
                {
                    return await HandleAsync(billingService, httpContext, cancellationToken);
                })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<ListSubscriptionPlansResponse>()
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
        if (string.IsNullOrWhiteSpace(httpContext.User?.Identity?.Name))
        {
            return SubscriptionEndpointResults.Unauthorized();
        }

        var response = new ListSubscriptionPlansResponse();
        try
        {
            var result = await billingService.ListPlansAsync(response.CorrelationId(), cancellationToken);
            response.Plans.AddRange(result.Plans);
            response.Truncated = result.Truncated;
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
