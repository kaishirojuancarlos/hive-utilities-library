namespace hive.data;

using hive.data.constants;

/// <summary>
/// Defines a conversion from an implementing value to a requested target type.
/// </summary>
/// <typeparam name="Type">The target type supported by the conversion.</typeparam>
public interface ConvertibleTo<Type>
{
	/// <summary>
	/// Converts this value to a supported target type.
	/// </summary>
	/// <typeparam name="T">The requested type, which must be compatible with <typeparamref name="Type"/>.</typeparam>
	/// <returns>The converted value.</returns>
	Type convert<T>()
		where T : Type;
}

/// <summary>
/// Provides extension properties for common data conversions and logging representations.
/// </summary>
public static class Conversions
{
	extension<Type>(Type instance)
		where Type : ConvertibleTo<byte[]>
	{
		/// <summary>
		/// Converts the value to a byte array.
		/// </summary>
		public byte[] asByteArray
			=> instance.convert<byte[]>();
	}

	extension(string instance)
	{
		/// <summary>
		/// Returns the string as a character array.
		/// </summary>
		public char[] asCharArray
			=> instance.ToCharArray();
	}

	extension<Type>(Type? instance)
	{
		/// <summary>
		/// Returns a string representation of the value, using its conversion implementation when available.
		/// </summary>
		public string asString
			=> instance is { } value
				? value is ConvertibleTo<string> convertible
					? convertible.convert<string>()
					: value.ToString()
						?? Loggable.nullIndicator
				: Loggable.nullIndicator;

		/// <summary>
		/// Returns the value's log representation when it implements <see cref="Loggable"/>; otherwise returns its string representation.
		/// </summary>
		public string asLogString
			=> instance is { } value
				? value is Loggable loggable
					? loggable.asLogString
					: value.asString
				: Loggable.nullIndicator;
	}
}

/// <summary>
/// Provides a customizable string representation for logging.
/// </summary>
public interface Loggable
{
	/// <summary>
	/// Gets the value's log representation, using its string conversion or <see cref="object.ToString"/> by default.
	/// </summary>
	string asLogString
	{
		get => this is { } value
			? this is ConvertibleTo<string> convertible
				? convertible.asString
				: this.ToString()
					?? nullIndicator
			: nullIndicator;
	}

	/// <summary>
	/// Represents the fallback value used when a value has no available string representation.
	/// </summary>
	public static string nullIndicator = $"{TextConstant.empty}";
}
