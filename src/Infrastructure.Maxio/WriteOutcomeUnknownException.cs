using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A write ended without telling us whether Maxio acted on it. Never leaves this project: it is always
/// settled by looking the record up again, or kept as an open claim.
/// </summary>
internal sealed class WriteOutcomeUnknownException : Exception
{
    public WriteOutcomeUnknownException(string operation, Exception? innerException = null)
        : base($"The outcome of {operation} is unknown.", innerException)
    {
    }
}
