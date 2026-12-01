namespace hive.io.conversion;

/// <summary>
/// Marks a type as eligible for serialization by an <see cref="Engine{DataType}"/>.
/// </summary>
/// <typeparam name="ObjectType">The implementing type.</typeparam>
public interface Serialisable<ObjectType>: BaseConvertible<ObjectType>
	where ObjectType : Serialisable<ObjectType>
{
}

/// <summary>
/// Marks a type as eligible for deserialization by an <see cref="Engine{DataType}"/>.
/// </summary>
/// <typeparam name="ObjectType">The implementing type.</typeparam>
public interface Deserialisable<ObjectType>: BaseConvertible<ObjectType>
	where ObjectType : Deserialisable<ObjectType>
{
}

/// <summary>
/// Marks a type as eligible for both serialization and deserialization.
/// </summary>
/// <typeparam name="ObjectType">The implementing type.</typeparam>
public interface Convertible<ObjectType>: Serialisable<ObjectType>, Deserialisable<ObjectType>
	where ObjectType : Convertible<ObjectType>
{
}

/// <summary>
/// Serializes and deserializes values using a particular data representation.
/// </summary>
/// <typeparam name="DataType">The representation produced and consumed by the engine.</typeparam>
/// <remarks>
/// This contract does not require the native representation to be bytes or define how it maps to bytes.
/// Byte-oriented APIs can consume <see cref="Engine{DataType}"/> instances directly when
/// <typeparamref name="DataType"/> is <see cref="byte[]"/>. If an engine also implements
/// <see cref="ByteArrayCapableEngine{DataType}"/>, its byte-array mapping takes precedence.
/// </remarks>
public interface Engine<DataType>
{
	/// <summary>
	/// Serializes an instance to the engine's data representation.
	/// </summary>
	/// <typeparam name="ObjectType">The type of the value to serialize.</typeparam>
	/// <param name="instance">The value to serialize.</param>
	/// <returns>The serialized representation.</returns>
	DataType serialise<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>;

	/// <summary>
	/// Deserializes data into an instance of the requested type.
	/// </summary>
	/// <typeparam name="ObjectType">The type to deserialize.</typeparam>
	/// <param name="data">The serialized representation.</param>
	/// <returns>The deserialized value.</returns>
	ObjectType deserialise<ObjectType>(DataType data)
		where ObjectType : Deserialisable<ObjectType>;
}

/// <summary>
/// An engine that maps its object serialization to and from byte arrays for byte-oriented APIs.
/// </summary>
/// <remarks>
/// This interface adds an explicit object-to-byte mapping to an engine. The mapping is used in preference
/// to the native representation, including when that representation is <see cref="byte[]"/>.
/// </remarks>
public interface ByteArrayCapableEngine<DataType>: Engine<DataType>
{
	/// <summary>
	/// Serializes a value to the byte representation used by byte-oriented streams.
	/// </summary>
	/// <typeparam name="ObjectType">The value type.</typeparam>
	/// <param name="instance">The value to serialize.</param>
	/// <param name="encoding">The encoding used by the engine when representing data as text.</param>
	/// <returns>The serialized bytes.</returns>
	byte[] serialiseToBytes<ObjectType>(ObjectType instance, System.Text.Encoding encoding)
		where ObjectType : Serialisable<ObjectType>;

	/// <summary>
	/// Deserializes a value from the byte representation used by byte-oriented streams.
	/// </summary>
	/// <typeparam name="ObjectType">The target value type.</typeparam>
	/// <param name="data">The serialized bytes.</param>
	/// <param name="encoding">The encoding used by the engine when representing data as text.</param>
	/// <returns>The deserialized value.</returns>
	ObjectType deserialiseFromBytes<ObjectType>(byte[] data, System.Text.Encoding encoding)
		where ObjectType : Deserialisable<ObjectType>;
}

/// <summary>
/// An engine that can translate its object serialization to and from a string representation.
/// </summary>
/// <typeparam name="DataType">The engine's native data representation.</typeparam>
/// <remarks>
/// The default <see cref="serialiseToString{ObjectType}(ObjectType)"/> and
/// <see cref="deserialiseFromString{ObjectType}(string)"/> implementations use the native serialization
/// methods together with <see cref="parseAsString(DataType)"/> and <see cref="parseAsDataType(string)"/>.
/// </remarks>
public interface StringCapableEngine<DataType>: Engine<DataType>
{
	/// <summary>
	/// Parses a string representation into the engine's native data representation.
	/// </summary>
	/// <param name="data">The string representation.</param>
	/// <returns>The native data representation.</returns>
	DataType parseAsDataType(string data);

	/// <summary>
	/// Formats the engine's native data representation as a string.
	/// </summary>
	/// <param name="data">The native data representation.</param>
	/// <returns>The string representation.</returns>
	string parseAsString(DataType data);

	/// <summary>
	/// Serializes a value to the string representation used by string-oriented streams.
	/// </summary>
	/// <typeparam name="ObjectType">The value type.</typeparam>
	/// <param name="instance">The value to serialize.</param>
	/// <returns>The serialized string.</returns>
	string serialiseToString<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
		=> parseAsString(serialise(instance))
			?? throw new InvalidDataException("The serialization engine returned a null string representation.");

	/// <summary>
	/// Deserializes a value from the string representation used by string-oriented streams.
	/// </summary>
	/// <typeparam name="ObjectType">The target value type.</typeparam>
	/// <param name="data">The serialized string.</param>
	/// <returns>The deserialized value.</returns>
	ObjectType deserialiseFromString<ObjectType>(string data)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		return deserialise<ObjectType>(parseAsDataType(data));
	}
}

/// <summary>
/// Provides convenient serialization and deserialization entry points for convertible types.
/// </summary>
public static class Conversions
{
	extension<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
	{
		/// <summary>
		/// Serializes this value using the specified engine.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <returns>The serialized representation.</returns>
		public DataType serialise<DataType>(Engine<DataType> engine)
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.serialise(instance);
		}

		/// <summary>
		/// Serializes this value using an engine with an explicitly selected implementation type.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <typeparam name="EngineType">The engine implementation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <returns>The serialized representation.</returns>
		public DataType serialise<DataType, EngineType>(EngineType engine)
			where EngineType : Engine<DataType>
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.serialise(instance);
		}

		/// <summary>
		/// Serializes the supplied value using the specified engine.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <param name="objectInstance">The value to serialize.</param>
		/// <returns>The serialized representation.</returns>
		public static DataType serialiseType<DataType>(Engine<DataType> engine, ObjectType objectInstance)
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.serialise(objectInstance);
		}

		/// <summary>
		/// Serializes the supplied value using an engine with an explicitly selected implementation type.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <typeparam name="EngineType">The engine implementation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <param name="objectInstance">The value to serialize.</param>
		/// <returns>The serialized representation.</returns>
		public static DataType serialiseType<DataType, EngineType>(EngineType engine, ObjectType objectInstance)
			where EngineType : Engine<DataType>
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.serialise(objectInstance);
		}
	}

	extension<ObjectType>(ObjectType instance)
		where ObjectType : Deserialisable<ObjectType>
	{
		/// <summary>
		/// Deserializes data into this extension's type using the specified engine.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <param name="data">The serialized representation.</param>
		/// <returns>The deserialized value.</returns>
		public static ObjectType deserialiseType<DataType>(Engine<DataType> engine, DataType data)
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.deserialise<ObjectType>(data);
		}

		/// <summary>
		/// Deserializes data using an engine with an explicitly selected implementation type.
		/// </summary>
		/// <typeparam name="DataType">The engine's native data representation.</typeparam>
		/// <typeparam name="EngineType">The engine implementation.</typeparam>
		/// <param name="engine">The engine to use.</param>
		/// <param name="data">The serialized representation.</param>
		/// <returns>The deserialized value.</returns>
		public static ObjectType deserialiseType<DataType, EngineType>(EngineType engine, DataType data)
			where EngineType : Engine<DataType>
		{
			ArgumentNullException.ThrowIfNull(engine);
			return engine.deserialise<ObjectType>(data);
		}
	}
}
