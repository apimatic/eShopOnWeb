using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public interface IUserReferenceProvider
{
    /// <summary>The JWT subject (the "name" claim) that identifies the caller.</summary>
    string GetUserReference();
}

public sealed class UserReferenceProvider : IUserReferenceProvider
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public UserReferenceProvider(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public string GetUserReference()
    {
        var name = _httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new UnauthorizedAccessException("A valid JWT bearer token is required.");
        }

        return name;
    }
}
