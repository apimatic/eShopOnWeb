using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class DeletePaymentMethodEndpoint : IEndpoint<IResult, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapDelete("api/payment-methods/{paymentMethodId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int paymentMethodId, HttpContext httpContext, PaymentService paymentService) =>
            {
                var buyerId = PaymentInputParser.GetBuyerId(httpContext.User);
                return await HandleAsync(buyerId, paymentMethodId, paymentService);
            })
            .Produces<DeletePaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(PaymentService paymentService)
    {
        throw new System.InvalidOperationException("Use the buyer-scoped overload.");
    }

    public async Task<IResult> HandleAsync(string buyerId, int paymentMethodId, PaymentService paymentService)
    {
        var result = await paymentService.DeletePaymentMethodAsync(buyerId, paymentMethodId, default);
        return Results.Ok(result);
    }
}
