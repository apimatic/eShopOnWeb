using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, DeletePaymentMethodRequest, PaymentMethodService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, ClaimsPrincipal user, PaymentMethodService service) =>
            {
                return await HandleAsync(new DeletePaymentMethodRequest
                {
                    PaymentMethodId = paymentMethodId,
                    BuyerId = user.GetCallerId()
                }, service);
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(DeletePaymentMethodRequest request, PaymentMethodService service)
    {
        await service.DeletePaymentMethodAsync(request.PaymentMethodId, request.BuyerId!);
        return Results.Ok(new DeletePaymentMethodResponse
        {
            PaymentMethodId = request.PaymentMethodId,
            Deleted = true
        });
    }
}
