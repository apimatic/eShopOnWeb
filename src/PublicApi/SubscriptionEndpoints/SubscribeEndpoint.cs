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
/// Subscribe the calling user to a plan: ensures a Maxio customer exists for the user
/// (idempotently) and enrolls them. Repeating the call for the same user returns the
/// existing subscription instead of creating another customer or subscription.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request, IMaxioSubscriptionService service) =>
            {
                return await HandleAsync(request, service);
            })
           .Produces<SubscribeResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService service)
    {
        var context = _httpContextAccessor.HttpContext;
        var cancellationToken = context?.RequestAborted ?? CancellationToken.None;

        var username = context is null ? null : SubscriptionUser.GetUsername(context.User);
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        var result = await service.SubscribeAsync(username!, request.ProductHandle, cancellationToken);

        if (!result.IsSuccess)
        {
            return SubscriptionErrorResults.Failure(result);
        }

        var response = new SubscribeResponse(request.CorrelationId())
        {
            Subscription = new CustomerSubscriptionDto
            {
                Id = result.Value.Id,
                State = result.Value.State,
                Reference = result.Value.Reference,
                CreatedAt = result.Value.CreatedAt,
                CurrentPeriodEndsAt = result.Value.CurrentPeriodEndsAt,
                NextBillingAt = result.Value.NextBillingAt,
                ProductPriceInCents = result.Value.ProductPriceInCents,
                ProductHandle = result.Value.ProductHandle,
                ProductName = result.Value.ProductName
            }
        };

        return Results.Ok(response);
    }
}