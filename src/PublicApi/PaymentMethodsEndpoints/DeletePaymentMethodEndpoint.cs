using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodsEndpoints;

/// <summary>
/// Removes one of the signed-in shopper's saved cards.
/// </summary>
public class DeletePaymentMethodEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, IPaymentService paymentService) =>
            {
                return await HandleAsync(paymentMethodId, user, paymentService);
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentMethodsEndpoints");
    }

    private static async Task<IResult> HandleAsync(int paymentMethodId, ClaimsPrincipal user,
        IPaymentService paymentService)
    {
        await paymentService.DeletePaymentMethodAsync(user.GetBuyerId(), paymentMethodId, CancellationToken.None);
        return Results.Ok(new DeletePaymentMethodResponse
        {
            PaymentMethodId = paymentMethodId,
            Status = "Deleted"
        });
    }
}

public class DeletePaymentMethodResponse
{
    public int PaymentMethodId { get; set; }
    public string Status { get; set; } = "Deleted";
}
