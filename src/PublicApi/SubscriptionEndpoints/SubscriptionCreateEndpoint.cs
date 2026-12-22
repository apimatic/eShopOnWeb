using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan.
/// <para>
/// The flow is idempotent: a Maxio customer is looked up (or created) by a reference derived
/// deterministically from the user's identity id, and an already-live subscription to the
/// requested plan is returned as-is instead of creating a duplicate. A per-user lock
/// serializes concurrent requests (e.g. a double-clicked button) so neither the customer nor
/// the subscription can be created twice.
/// </para>
/// </summary>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioClient, UserManager<ApplicationUser>>
{
    /// <summary>
    /// Subscription plans on this site are billed by invoice (no card capture at signup),
    /// which is what allows subscription without collecting a payment method up front.
    /// </summary>
    private const string PaymentCollectionMethod = "remittance";

    // One lock per eShopOnWeb user id. Entries are intentionally kept for the lifetime of
    // the process: removing them after use would reopen a race where two threads acquire
    // different semaphore instances for the same user.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new();

    private readonly IOptions<MaxioOptions> _maxioOptions;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionCreateEndpoint(IOptions<MaxioOptions> maxioOptions, IHttpContextAccessor httpContextAccessor)
    {
        _maxioOptions = maxioOptions;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, IMaxioClient maxioClient, UserManager<ApplicationUser> userManager) =>
            {
                return await HandleAsync(request, maxioClient, userManager);
            })
           .Produces<CreateSubscriptionResponse>()
           .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        IMaxioClient maxioClient,
        UserManager<ApplicationUser> userManager)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new { message = "A product handle is required. Use GET /api/subscription-plans to list the available plans." });
        }

        var user = await SubscriptionUserResolver.ResolveAsync(Principal, userManager);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        // Serialize subscribe requests per user so concurrent calls cannot create
        // duplicate Maxio customers or subscriptions.
        var userLock = UserLocks.GetOrAdd(user.Id, _ => new SemaphoreSlim(1, 1));
        await userLock.WaitAsync();
        try
        {
            var product = await ResolveProductAsync(maxioClient, request.ProductHandle);
            if (product == null)
            {
                return Results.NotFound(new { message = $"The plan '{request.ProductHandle}' does not exist in the configured Maxio product family." });
            }

            var customerReference = SubscriptionCustomerReference.ForUser(user.Id);

            var customer = await maxioClient.FindCustomerByReferenceAsync(customerReference);
            if (customer == null)
            {
                customer = await CreateCustomerIdempotentlyAsync(maxioClient, user, customerReference);
            }

            var existingSubscription = (await maxioClient.ListCustomerSubscriptionsAsync(customer.Id))
                .Where(subscription => subscription.IsLive()
                    && string.Equals(subscription.Product?.Handle, product.Handle, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(subscription => subscription.Id)
                .FirstOrDefault();

            if (existingSubscription != null)
            {
                // Already subscribed: return the existing subscription instead of creating a second one.
                return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId())
                {
                    Subscription = existingSubscription.ToDto(),
                });
            }

            var subscription = await maxioClient.CreateSubscriptionAsync(
                customerReference,
                product.Handle ?? request.ProductHandle,
                PaymentCollectionMethod);

            return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = subscription.ToDto(),
            });
        }
        finally
        {
            userLock.Release();
        }
    }

    private ClaimsPrincipal Principal => _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(new ClaimsIdentity());

    private async Task<MaxioProduct?> ResolveProductAsync(IMaxioClient maxioClient, string productHandle)
    {
        var productFamilyHandle = _maxioOptions.Value.EnsureProductFamilyConfigured();

        var productFamily = await maxioClient.FindProductFamilyByHandleAsync(productFamilyHandle);
        if (productFamily == null)
        {
            throw new MaxioConfigurationException(
                $"The Maxio product family '{productFamilyHandle}' configured in '{MaxioOptions.SectionName}:ProductFamilyHandle' does not exist on the Maxio site.");
        }

        var products = await maxioClient.ListProductsForFamilyAsync(productFamily.Id);

        return products.FirstOrDefault(product =>
            product.ArchivedAt == null
            && string.Equals(product.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates the Maxio customer for the user. If a concurrent request already created it
    /// (Maxio enforces reference uniqueness with a 422), the existing customer is fetched
    /// instead of failing.
    /// </summary>
    private static async Task<MaxioCustomer> CreateCustomerIdempotentlyAsync(
        IMaxioClient maxioClient,
        ApplicationUser user,
        string customerReference)
    {
        var email = user.Email ?? user.UserName ?? $"user-{user.Id}@eshop.local";

        // Maxio requires a first and last name on the customer record. eShopOnWeb's identity
        // only carries a user name (which doubles as the e-mail address here), so the names
        // are derived from it deterministically.
        var accountName = (user.Email ?? user.UserName ?? user.Id).Split('@')[0];

        try
        {
            return await maxioClient.CreateCustomerAsync(
                customerReference,
                firstName: accountName,
                lastName: "User",
                email: email,
                organization: null);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
        {
            var existing = await maxioClient.FindCustomerByReferenceAsync(customerReference);
            if (existing != null)
            {
                return existing;
            }

            throw;
        }
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (see GET /api/subscription-plans).
    /// </summary>
    public string? ProductHandle { get; set; }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public CreateSubscriptionResponse()
    {
    }

    public CreateSubscriptionResponse(Guid correlationId) : base(correlationId)
    {
    }

    public SubscriptionDto? Subscription { get; set; }
}