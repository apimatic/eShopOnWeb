using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio answered 422 Unprocessable Entity to a write.
/// </summary>
internal class MaxioValidationException : Exception
{
    public MaxioValidationException(string errors) : base(errors)
    {
    }
}
