using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The app cannot carry out a request. <see cref="StatusCode"/> is the 4xx/5xx the caller sees,
/// the message is the reason. <see cref="UpstreamStatus"/> is the Maxio status behind it, when there is one.
/// </summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public int? UpstreamStatus { get; }

    /// <summary>The write may have been carried out although the call failed (timeout, dropped connection).</summary>
    public bool OutcomeUnknown { get; init; }

    public BillingException(int statusCode, string message, int? upstreamStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
    }

    public static BillingException NotFound(string message = "Not found.") => new(404, message);
    public static BillingException Conflict(string message) => new(409, message);
    public static BillingException Invalid(string message) => new(422, message);
    public static BillingException BadRequest(string message) => new(400, message);
}

/// <summary>
/// Settles repeats, races and dropped calls against the provider's own record:
/// callers of one key take turns in this process, find first, write, and on a refusal or an unknown
/// outcome find again. Nothing is stored that could outlive a request.
/// </summary>
public sealed class Converge
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _turns = new();

    public async Task<T> Once<T>(string key, Func<Task<T?>> find, Func<Task<T>> write) where T : class
    {
        var turn = _turns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync();
        try
        {
            if (await find() is { } done)
                return done;
            try
            {
                return await write();
            }
            catch (BillingException ex) when (ex.OutcomeUnknown || ex.UpstreamStatus is >= 400 and < 500)
            {
                if (await find() is { } landed)
                    return landed;
                throw;
            }
        }
        finally
        {
            turn.Release();
        }
    }
}
