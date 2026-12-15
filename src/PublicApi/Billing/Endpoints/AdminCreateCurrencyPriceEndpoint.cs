using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Billing.Endpoints;

public sealed class AdminCreateCurrencyPriceEndpoint : BillingEndpoint<CreateCurrencyPriceRequest>, IEndpoint<IResult, CreateCurrencyPriceRequest, ClaimsPrincipal>
{
    private readonly MaxioBillingService _billing;

    public AdminCreateCurrencyPriceEndpoint(MaxioBillingService billing)
    {
        _billing = billing;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId:int}/currency-prices",
                [Authorize(
                    Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                (int planId, CreateCurrencyPriceRequest request, ClaimsPrincipal user) =>
                {
                    request.PlanId = planId;
                    return await HandleAsync(request, user);
                })
            .Produces<CurrencyPriceDto>()
            .WithTags("Billing");
    }
    public async Task<IResult> HandleAsync(CreateCurrencyPriceRequest request, ClaimsPrincipal user) => await ExecuteAsync(request, user);


    protected override async Task<IResult> HandleCoreAsync(CreateCurrencyPriceRequest request, ClaimsPrincipal user)
    {
        if (request is null)
        {
            throw new MaxioBillingException(400, "A request body with a currency and price is required.");
        }

        var price = await _billing.CreateCurrencyPriceAsync(request.PlanId, request);
        return Results.Ok(price);
    }
}
