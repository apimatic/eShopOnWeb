using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class SavePaymentMethodEndpoint : IEndpoint<IResult, SavePaymentMethodRequest>
{
    private readonly IPaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SavePaymentMethodEndpoint(IPaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/payment-methods",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    (SavePaymentMethodRequest request) => await HandleAsync(request))
            .Produces<SavePaymentMethodResponse>(StatusCodes.Status201Created)
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(SavePaymentMethodRequest request)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = httpContext?.User.GetRequiredUsername();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var cardRequest = request.Card ?? request;
        var card = cardRequest.ToPayPalCard(request.BillingAddress)
            ?? throw new ValidationException("Card details are required.");

        var summary = await _paymentService.SavePaymentMethodAsync(username!, card, cancellationToken);
        var response = SavePaymentMethodResponse.FromSummary(summary, request.CorrelationId());
        return Results.Created($"api/payment-methods/{summary.PaymentMethodId}", response);
    }
}
