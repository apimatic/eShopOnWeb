namespace Microsoft.eShopWeb.UnitTests.Builders;

/// <summary>
/// Makes delays elapse at once, so that retry and polling code can be tested quickly.
/// </summary>
public class ImmediateTimeProvider : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => base.CreateTimer(callback, state, TimeSpan.Zero, period);
}
