using MaxioAdvancedBilling.Core.Enum;

namespace MaxioAdvancedBilling.Core.Webhooks;

public abstract class WebhookEvent<TPayload>
{
    internal WebhookEvent(TPayload payload)
    {
        Payload = payload;
    }

    public TPayload Payload { get; }
}

public abstract class WebhookEvent<TType, TPayload> : WebhookEvent<TPayload>
    where TType : StringEnum<TType>
{
    internal WebhookEvent(TType type, TPayload payload) : base(payload)
    {
        Type = type;
    }

    public TType Type { get; }
}
