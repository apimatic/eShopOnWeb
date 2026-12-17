using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.Payments;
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
            (CreatePaymentMethodRequest request, ClaimsPrincipal user, CancellationToken cancellationToken) =>
            {
                var ownerId = PaymentRequestMapping.GetUserName(user);
                if (string.IsNullOrWhiteSpace(ownerId))
                {
                    return Results.Unauthorized();
                }

                var card = PaymentRequestMapping.ToCardDetails(request);
                if (card is null)
                {
                    throw new ValidationException("Card details are required.");
                }

                var paymentMethod = await _paymentService.SavePaymentMethodAsync(ownerId, card, cancellationToken);
                var response = new CreatePaymentMethodResponse
                {
                    PaymentMethodId = paymentMethod.Id,
                    Brand = paymentMethod.Brand,
                    Last4 = paymentMethod.Last4,
                    CardholderName = paymentMethod.CardholderName,
                    ExpiryMonth = paymentMethod.ExpiryMonth,
                    ExpiryYear = paymentMethod.ExpiryYear,
                    CreatedAt = paymentMethod.CreatedAt
                };
                return Results.Created($"api/payment-methods/{paymentMethod.Id}", response);
            })
            .Accepts<CreatePaymentMethodRequest>("application/json")
            .Produces<CreatePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }
}
