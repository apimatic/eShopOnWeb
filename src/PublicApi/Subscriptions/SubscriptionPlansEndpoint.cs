using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, MaxioSubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlansEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (MaxioSubscriptionBillingService billing) => await HandleAsync(billing))
            .Produces<SubscriptionPlansResponse>()
            .ProducesProblem(401)
            .ProducesProblem(502)
            .ProducesProblem(503)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioSubscriptionBillingService billing)
    {
        try
        {
            return Results.Ok(await billing.GetSubscriptionPlansAsync(_httpContextAccessor.HttpContext!.RequestAborted));
        }
        catch (MaxioBillingException exception)
        {
            return Results.Problem(statusCode: exception.HttpStatusCode, title: exception.Message);
        }
    }
}
