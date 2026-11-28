namespace hive.data;

using hive.data.constants;

public interface ConvertibleTo<Type>
{
	Type convert<T>()
		where T : Type;
}

public static class Conversions
{
	extension<Type>(Type instance)
		where Type : ConvertibleTo<byte[]>
	{
		public byte[] asByteArray
			=> instance.convert<byte[]>();
	}

	extension(string instance)
	{
		public char[] asCharArray
			=> instance.ToCharArray();
	}

	extension<Type>(Type? instance)
	{
		public string asString
			=> instance is { } value
				? value is ConvertibleTo<string> convertible
					? convertible.convert<string>()
					: value.ToString()
						?? Loggable.nullIndicator
				: Loggable.nullIndicator;

		public string asLogString
			=> instance is { } value
				? value is Loggable loggable
					? loggable.asLogString
					: value.asString
				: Loggable.nullIndicator;
	}
}

public interface Loggable
{
	string asLogString
	{
		get => this is { } value
			? this is ConvertibleTo<string> convertible
				? convertible.asString
				: this.ToString()
					?? nullIndicator
			: nullIndicator;
	}

	public static string nullIndicator = $"{TextConstant.empty}";
}
