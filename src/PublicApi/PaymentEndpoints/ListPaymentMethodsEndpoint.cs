using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService) =>
            {
                return await HandleAsync(new ListPaymentMethodsRequest
                {
                    ShopperId = PaymentEndpointHelpers.GetShopperId(httpContext.User)
                }, paymentService);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, PaymentService paymentService)
    {
        var methods = await paymentService.GetPaymentMethodsAsync(request.ShopperId);
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = methods.Select(PaymentResponseMapper.ToResponse).ToList()
        };
        return Results.Ok(response);
    }
}
