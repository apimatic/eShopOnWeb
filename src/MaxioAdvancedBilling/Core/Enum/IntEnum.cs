namespace MaxioAdvancedBilling.Core.Enum;

public abstract class IntEnum<TEnum> : TypedEnum<long, TEnum> where TEnum : IntEnum<TEnum>
{
    private protected IntEnum(long value) : base(value) { }
}

public abstract class OpenIntEnum<TEnum> : IntEnum<TEnum> where TEnum : OpenIntEnum<TEnum>
{
    private protected OpenIntEnum(long value) : base(value) { }
}

public abstract class ClosedIntEnum<TEnum> : IntEnum<TEnum>, IClosedEnum where TEnum : ClosedIntEnum<TEnum>
{
    private protected ClosedIntEnum(long value) : base(value) { }
}
