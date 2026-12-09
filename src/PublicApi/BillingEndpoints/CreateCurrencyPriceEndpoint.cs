using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public record CreateCurrencyPriceRequest(string? Currency, decimal Price);

/// <summary>Staff price a plan in another currency.</summary>
public class CreateCurrencyPriceEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/admin/plans/{planId}/currency-prices",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int planId, CreateCurrencyPriceRequest request, MaxioBillingService billing, CancellationToken ct) =>
            {
                var price = await billing.CreateCurrencyPriceAsync(planId, request.Currency ?? string.Empty, request.Price, ct);
                return Results.Created("api/plans", price);
            })
            .Produces<CurrencyPriceDto>(201)
            .WithTags("BillingEndpoints");
    }
}
