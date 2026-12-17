using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

public interface IKeyedLockProvider
{
    Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default);
}
