using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, [FromBody] CreatePaymentMethodRequest request, IPaymentService paymentService) =>
            {
                request.BuyerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<PaymentMethodResponse>(201)
            .Produces(400)
            .Produces(401)
            .WithTags("PaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.BuyerId))
        {
            return Results.Unauthorized();
        }

        var result = await paymentService.SavePaymentMethodAsync(request.BuyerId, request.ResolveCard());
        if (!result.Success || result.Value is null)
        {
            return PaymentEndpointResults.Error(result);
        }

        var method = result.Value;
        var response = new PaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = method.PaymentMethodId,
            Id = method.PaymentMethodId,
            Brand = method.Brand,
            Last4 = method.Last4,
            Expiry = method.Expiry,
            CardholderName = method.CardholderName,
            CreatedAt = method.CreatedAt,
            PaymentMethod = method
        };
        return Results.Created($"api/payment-methods/{method.PaymentMethodId}", response);
    }
}
