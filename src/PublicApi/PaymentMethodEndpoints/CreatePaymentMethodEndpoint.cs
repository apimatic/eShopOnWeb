using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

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
        var ownerId = _httpContextAccessor.HttpContext?.User.GetRequiredCallerIdentity()
            ?? throw new PaymentOperationException(401, "UNAUTHENTICATED", "A signed-in shopper is required.");

        if (!request.HasCardData())
        {
            throw new PaymentOperationException(400, "CARD_REQUIRED", "Card details are required.");
        }

        var paymentMethod = await paymentService.SavePaymentMethodAsync(ownerId, request.ToCardInput());
        var response = new CreatePaymentMethodResponse
        {
            PaymentMethodId = paymentMethod.Id,
            Brand = paymentMethod.Brand ?? string.Empty,
            Last4 = paymentMethod.Last4 ?? string.Empty,
            Expiry = paymentMethod.Expiry ?? string.Empty,
            Alias = paymentMethod.Alias ?? string.Empty,
            CreatedAt = paymentMethod.CreatedAt
        };

        return Results.Created($"api/payment-methods/{paymentMethod.Id}", response);
    }
}
