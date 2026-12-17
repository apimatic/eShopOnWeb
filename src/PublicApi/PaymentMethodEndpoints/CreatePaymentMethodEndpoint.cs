using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, PaymentEndpoints.CreatePaymentMethodRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePaymentMethodEndpoint(PaymentService payments, IHttpContextAccessor httpContextAccessor)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (PaymentEndpoints.CreatePaymentMethodRequest request) =>
            {
                return await HandleAsync(request);
            })
            .Produces<PaymentEndpoints.PaymentMethodResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(PaymentEndpoints.CreatePaymentMethodRequest request)
    {
        var buyerId = PaymentEndpoints.EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var card = PaymentEndpoints.PaymentApiMapping.ToCardPaymentInput(request, request.Card);
        if (card is null)
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required to save a payment method.");
        }

        var method = await _payments.SavePaymentMethodAsync(
            buyerId,
            card,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Created(
            $"api/payment-methods/{method.Id}",
            PaymentEndpoints.PaymentApiMapping.ToPaymentMethodResponse(method));
    }
}
