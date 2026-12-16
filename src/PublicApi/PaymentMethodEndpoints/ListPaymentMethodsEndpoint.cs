using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService) =>
            {
                var buyerId = PaymentInputParser.GetBuyerId(httpContext.User);
                return await HandleAsync(buyerId, paymentService);
            })
            .Produces<PaymentMethodListResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public Task<IResult> HandleAsync(PaymentService paymentService)
    {
        throw new System.InvalidOperationException("Use the buyer-scoped overload.");
    }

    public async Task<IResult> HandleAsync(string buyerId, PaymentService paymentService)
    {
        var methods = await paymentService.ListPaymentMethodsAsync(buyerId, default);
        return Results.Ok(new PaymentMethodListResponse { PaymentMethods = methods.ToList() });
    }
}
