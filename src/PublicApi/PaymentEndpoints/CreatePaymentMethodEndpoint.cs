using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class CreatePaymentMethodEndpoint : IEndpoint<IResult, CreatePaymentMethodRequest, IPaymentService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreatePaymentMethodEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreatePaymentMethodRequest request, IPaymentService paymentService) =>
            {
                return await HandleAsync(request, paymentService);
            })
            .Produces<CreatePaymentMethodResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(CreatePaymentMethodRequest request, IPaymentService paymentService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var buyerId = httpContext?.User.GetBuyerId();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var idempotencyKey = request.IdempotencyKey
            ?? httpContext?.Request.Headers["Idempotency-Key"].FirstOrDefault()
            ?? httpContext?.Request.Headers["PayPal-Request-Id"].FirstOrDefault();

        var card = PaymentRequestMapping.ResolveCard(request);
        var command = new SaveCardCommand
        {
            Card = PaymentRequestMapping.ToCardCommand(card),
            IdempotencyKey = idempotencyKey
        };

        var method = await paymentService.SaveCardAsync(buyerId!, command, cancellationToken);
        var dto = PaymentDtoMapper.ToDto(method);
        var response = new CreatePaymentMethodResponse(request.CorrelationId())
        {
            PaymentMethodId = dto.PaymentMethodId,
            Id = dto.Id,
            Brand = dto.Brand,
            Last4 = dto.Last4,
            Expiry = dto.Expiry,
            CardholderName = dto.CardholderName,
            PaymentMethod = dto
        };
        return Results.Created($"api/payment-methods/{dto.PaymentMethodId}", response);
    }
}
