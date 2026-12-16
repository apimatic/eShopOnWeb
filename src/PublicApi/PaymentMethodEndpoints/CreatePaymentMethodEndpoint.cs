using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint
{
    private readonly IPaymentService _paymentService;

    public CreatePaymentMethodEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SavePaymentMethodRequest request, HttpContext context) =>
            {
                var buyerId = context.User.GetShopperId();
                var card = request.ResolveCard().ToDomain();
                var result = await _paymentService.SaveCardAsync(buyerId, card, context.RequestAborted);
                return Results.Created(
                    $"api/payment-methods/{result.PaymentMethodId}",
                    SavedPaymentMethodResponse.From(result, request.CorrelationId()));
            })
            .Produces<SavedPaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }
}
