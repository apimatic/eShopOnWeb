using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentMethodsRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                return await HandleAsync(new PaymentMethodsRequest
                {
                    BuyerId = httpContext.User.Identity?.Name ?? string.Empty
                }, paymentService);
            })
            .Produces<PaymentMethodsResponse>()
            .Produces(401)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(PaymentMethodsRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            return Results.Unauthorized();
        }

        var result = await paymentService.GetPaymentMethodsAsync(request.BuyerId);
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var response = new PaymentMethodsResponse(request.CorrelationId())
        {
            PaymentMethods = result.Value
        };
        return Results.Ok(response);
    }
}
