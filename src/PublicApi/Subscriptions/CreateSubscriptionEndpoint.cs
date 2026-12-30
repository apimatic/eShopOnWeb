using System.Threading;
using System.Threading.Tasks;
using Ardalis.ApiEndpoints;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (SubscribeRequest request, ISubscriptionBillingService billing,
                CancellationToken cancellationToken) =>
                await HandleAsync(request, billing, cancellationToken))
            .RequireAuthorization(new AuthorizeAttribute
            {
                AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme
            })
            .Produces<SubscriptionResponse>()
            .Produces<SubscribeResult>(202)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionBillingService billing) =>
        HandleAsync(request, billing, CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        ISubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        SubscribeResult result = await billing.SubscribeAsync(request, cancellationToken);
        if (result.IsPending)
        {
            return Results.Accepted("api/my-subscriptions", new { isPending = true });
        }

        return Results.Ok(result.Subscription);
    }
}
