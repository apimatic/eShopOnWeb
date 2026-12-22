using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the subscription plans — the products of the configured Maxio product family
/// (<c>Maxio:ProductFamilyHandle</c>), read live from Maxio.
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListSubscriptionPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (MaxioSubscriptionService service) =>
            {
                return await HandleAsync(service);
            })
           .Produces<ListSubscriptionPlansResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionService service)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null || UserIdentity.GetUserName(httpContext.User) is not { } userName)
        {
            return Results.Unauthorized();
        }

        var response = new ListSubscriptionPlansResponse();

        try
        {
            response.SubscriptionPlans.AddRange(await service.ListPlansAsync(httpContext.RequestAborted));
        }
        catch (MaxioBillingException ex)
        {
            return MaxioBillingErrorResults.Map(ex);
        }

        return Results.Ok(response);
    }
}