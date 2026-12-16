using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, HttpContext httpContext, IPaymentService paymentService) =>
            {
                request.CallerId = httpContext.User.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, paymentService);
            })
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var card = request.ResolveCard();
        var paymentMethod = await paymentService.SavePaymentMethodAsync(request.CallerId, card, request.Alias);

        var response = new CreatePaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Alias = paymentMethod.Alias,
            Last4 = paymentMethod.Last4,
            Brand = paymentMethod.Brand,
            Expiry = paymentMethod.Expiry,
            CardholderName = paymentMethod.CardholderName,
            CreatedAt = paymentMethod.CreatedAt
        };

        return Results.Created($"api/payment-methods/{paymentMethod.Id}", response);
    }
}
