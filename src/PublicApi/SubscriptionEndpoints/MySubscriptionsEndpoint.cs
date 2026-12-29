using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the caller's subscriptions
/// </summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, BaseRequest, ISubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal principal, ISubscriptionService service, UserManager<ApplicationUser> userManager, CancellationToken ct) =>
            {
                var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, userManager);
                return await HandleAsync(new ListRequest(), service, user, ct);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service, UserManager<ApplicationUser> userManager) =>
        Task.FromResult(Results.Unauthorized());

    public async Task<IResult> HandleAsync(BaseRequest request, ISubscriptionService service, BillingUser? user, CancellationToken ct)
    {
        if (user is null)
            return Results.Unauthorized();
        try
        {
            var response = new MySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(await service.ListAsync(user, ct));
            return Results.Ok(response);
        }
        catch (BillingException ex)
        {
            return SubscriptionEndpointSupport.ToResult(ex);
        }
    }

    private sealed class ListRequest : BaseRequest { }
}
