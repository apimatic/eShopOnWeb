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

public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                async (SubscribeRequest request, ISubscriptionBillingService billingService, HttpContext httpContext, CancellationToken cancellationToken) =>
                {
                    return await HandleAsync(request, billingService, httpContext, cancellationToken);
                })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billingService)
    {
        return HandleAsync(
            request,
            billingService,
            _httpContextAccessor.HttpContext ?? new DefaultHttpContext(),
            CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionBillingService billingService,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var userName = httpContext.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return SubscriptionEndpointResults.Unauthorized();
        }

        var response = new SubscribeResponse(request.CorrelationId());
        try
        {
            var result = await billingService.SubscribeAsync(
                userName,
                request.ProductHandle,
                response.CorrelationId(),
                cancellationToken);
            response.Subscription = result.Subscription;
            response.Replayed = result.Replayed;
            return Results.Created($"api/subscriptions/{result.Subscription.Id}", response);
        }
        catch (SubscriptionBillingException ex)
        {
            return SubscriptionEndpointResults.FromException(ex);
        }
    }
}
