using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling.Endpoints;

public class CreateCurrencyPriceEndpoint : IEndpoint<IResult, CreateCurrencyPriceRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateCurrencyPriceEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing) =>
            {
                request.PlanId = planId;
                return await HandleAsync(request, billing);
            })
            .Produces<List<CurrencyPriceDto>>()
            .WithTags("MaxioBillingEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateCurrencyPriceRequest request, MaxioBillingService billing)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = CallerIdentity.Username(httpContext?.User ?? new ClaimsPrincipal());
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;

        var prices = await billing.CreateCurrencyPriceAsync(
            username,
            request.PlanId,
            request,
            cancellationToken);

        return Results.Ok(prices);
    }
}
