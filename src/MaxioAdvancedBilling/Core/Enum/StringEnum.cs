namespace MaxioAdvancedBilling.Core.Enum;

public abstract class StringEnum<TEnum> : TypedEnum<string, TEnum> where TEnum : StringEnum<TEnum>
{
    private protected StringEnum(string value) : base(value) { }
}

public abstract class OpenStringEnum<TEnum> : StringEnum<TEnum> where TEnum : OpenStringEnum<TEnum>
{
    private protected OpenStringEnum(string value) : base(value) { }
}

public abstract class ClosedStringEnum<TEnum> : StringEnum<TEnum>, IClosedEnum where TEnum : ClosedStringEnum<TEnum>
{
    private protected ClosedStringEnum(string value) : base(value) { }
}
