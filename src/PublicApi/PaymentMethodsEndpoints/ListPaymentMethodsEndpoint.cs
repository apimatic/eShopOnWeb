using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodsEndpoints;

/// <summary>
/// Lists the signed-in shopper's saved cards.
/// </summary>
public class ListPaymentMethodsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(user, paymentService);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodsEndpoints");
    }

    private static async Task<IResult> HandleAsync(ClaimsPrincipal user, IPaymentService paymentService)
    {
        var methods = await paymentService.GetPaymentMethodsAsync(user.GetBuyerId(), CancellationToken.None);
        return Results.Ok(new ListPaymentMethodsResponse
        {
            PaymentMethods = new List<SavedPaymentMethodView>(methods)
        });
    }
}

public class ListPaymentMethodsResponse
{
    public List<SavedPaymentMethodView> PaymentMethods { get; set; } = new();
}
