using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class GetMySubscriptionsEndpoint : IEndpoint<IResult, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(service, cancellationToken);
            })
            .Produces<IReadOnlyList<MySubscriptionResponse>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("Subscriptions");
    }

    public Task<IResult> HandleAsync(IMaxioSubscriptionService service) =>
        HandleAsync(service, CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        IMaxioSubscriptionService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(cancellationToken));
        }
        catch (SubscriptionIdentityException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioBillingException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription billing is unavailable.");
        }
    }
}
