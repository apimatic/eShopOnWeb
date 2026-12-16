using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public CreatePaymentMethodEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreatePaymentMethodRequest request, HttpContext httpContext) =>
                await HandleAsync(request, httpContext))
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var card = OrderPaymentRequestMapper.ToCard(request) ?? new PaymentCardInput();
        var alias = request.Alias ?? request.Label;

        var paymentMethod = await _paymentService.SavePaymentMethodAsync(ownerId, card, alias,
            httpContext.RequestAborted);

        var dto = new PaymentMethodDto
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? "UNKNOWN",
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            Alias = paymentMethod.Alias,
            CreatedAt = paymentMethod.CreatedAt
        };
        var response = new CreatePaymentMethodResponse(dto);
        return Results.Created($"/api/payment-methods/{dto.PaymentMethodId}", response);
    }
}
