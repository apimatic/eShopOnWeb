using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Interfaces;

/// <summary>
/// Store-backed claim used to make payment writes single-flight across callers and processes.
/// </summary>
public interface IPaymentClaimStore
{
    Task<bool> TryClaimAsync(string key, string operation, int orderId, CancellationToken cancellationToken);

    Task CompleteAsync(string key, string resultJson, CancellationToken cancellationToken);

    Task ReleaseAsync(string key, CancellationToken cancellationToken);

    Task<string?> GetResultAsync(string key, CancellationToken cancellationToken);
}
