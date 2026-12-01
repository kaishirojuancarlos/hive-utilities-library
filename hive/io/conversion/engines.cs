namespace hive.io.conversion;

using System.Buffers;
using System.Formats.Cbor;
using System.Text.Json;

/// <summary>
/// Serializes JSON-compatible types as JSON text.
/// </summary>
public sealed class JsonEngine: StringCapableEngine<string>, ByteArrayCapableEngine<string>
{
	/// <summary>
	/// Creates a JSON engine that includes public fields and uses the default JSON settings.
	/// </summary>
	public JsonEngine() : this(createDefaultOptions())
	{
	}

	/// <summary>
	/// Creates a JSON engine with the supplied serializer settings.
	/// </summary>
	/// <param name="options">The serializer settings to copy and use.</param>
	/// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
	public JsonEngine(JsonSerializerOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		this.options = TransientJsonOptions.withTransientSupport(options);
	}

	/// <summary>
	/// Gets the settings used for JSON serialization and deserialization.
	/// </summary>
	public JsonSerializerOptions options { get; }

	/// <inheritdoc />
	public string serialise<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(instance);
		return JsonSerializer.Serialize(instance, options);
	}

	/// <inheritdoc />
	public ObjectType deserialise<ObjectType>(string data)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		return JsonSerializer.Deserialize<ObjectType>(data, options)
			?? throw new JsonException($"The JSON data did not contain a value for {typeof(ObjectType)}.");
	}

	/// <inheritdoc />
	public string parseAsString(string data)
	{
		ArgumentNullException.ThrowIfNull(data);
		return data;
	}

	/// <inheritdoc />
	public string parseAsDataType(string data)
	{
		ArgumentNullException.ThrowIfNull(data);
		return data;
	}

	/// <inheritdoc />
	public byte[] serialiseToBytes<ObjectType>(ObjectType instance, System.Text.Encoding encoding)
		where ObjectType : Serialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(encoding);
		return encoding.GetBytes(serialise(instance));
	}

	/// <inheritdoc />
	public ObjectType deserialiseFromBytes<ObjectType>(byte[] data, System.Text.Encoding encoding)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		ArgumentNullException.ThrowIfNull(encoding);
		return deserialise<ObjectType>(encoding.GetString(data));
	}

	private static JsonSerializerOptions createDefaultOptions()
		=> new() { IncludeFields = true };
}

/// <summary>
/// Serializes JSON-compatible types as CBOR byte arrays.
/// </summary>
/// <remarks>
/// CBOR string representations use Base64. The object model is mapped through JSON, so the engine
/// supports JSON-compatible values and maps CBOR byte strings to Base64 JSON strings.
/// </remarks>
public sealed class CborEngine: StringCapableEngine<byte[]>, ByteArrayCapableEngine<byte[]>
{
	/// <summary>
	/// Creates a CBOR engine that includes public fields and uses the default JSON settings.
	/// </summary>
	public CborEngine() : this(createDefaultOptions())
	{
	}

	/// <summary>
	/// Creates a CBOR engine with the supplied JSON serializer settings.
	/// </summary>
	/// <param name="options">The serializer settings to copy and use.</param>
	/// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
	public CborEngine(JsonSerializerOptions options)
	{
		ArgumentNullException.ThrowIfNull(options);
		this.options = TransientJsonOptions.withTransientSupport(options);
	}

	/// <summary>
	/// Gets the settings used to map values to and from the JSON-compatible CBOR model.
	/// </summary>
	public JsonSerializerOptions options { get; }

	/// <inheritdoc />
	public byte[] serialise<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(instance);
		byte[] json = JsonSerializer.SerializeToUtf8Bytes(instance, options);
		using JsonDocument document = JsonDocument.Parse(json);
		CborWriter writer = new(CborConformanceMode.Lax);
		writeJsonValue(writer, document.RootElement);
		return writer.Encode();
	}

	/// <inheritdoc />
	public ObjectType deserialise<ObjectType>(byte[] data)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		CborReader reader = new(data, CborConformanceMode.Lax);
		ArrayBufferWriter<byte> json = new();
		using(Utf8JsonWriter writer = new(json))
		{
			writeCborValue(reader, writer);
			writer.Flush();
		}

		if(reader.BytesRemaining != 0)
			throw new JsonException("The CBOR data contains more than one top-level value.");

		return JsonSerializer.Deserialize<ObjectType>(json.WrittenSpan, options)
			?? throw new JsonException($"The CBOR data did not contain a value for {typeof(ObjectType)}.");
	}

	/// <summary>
	/// Serializes a value and returns its CBOR bytes encoded as Base64 text.
	/// </summary>
	/// <typeparam name="ObjectType">The type of the value to serialize.</typeparam>
	/// <param name="instance">The value to serialize.</param>
	/// <returns>The Base64 representation of the serialized CBOR bytes.</returns>
	public string serialiseToString<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
		=> parseAsString(serialise(instance));

	/// <summary>
	/// Decodes Base64 CBOR text and deserializes the result into the requested type.
	/// </summary>
	/// <typeparam name="ObjectType">The type to deserialize.</typeparam>
	/// <param name="data">The Base64 representation of CBOR bytes.</param>
	/// <returns>The deserialized value.</returns>
	public ObjectType deserialiseFromString<ObjectType>(string data)
		where ObjectType : Deserialisable<ObjectType>
		=> deserialise<ObjectType>(parseAsByteArray(data));

	/// <inheritdoc />
	public string parseAsString(byte[] data)
	{
		ArgumentNullException.ThrowIfNull(data);
		return Convert.ToBase64String(data);
	}

	/// <inheritdoc />
	public byte[] parseAsDataType(string data)
		=> parseAsByteArray(data);

	/// <inheritdoc />
	public byte[] serialiseToBytes<ObjectType>(ObjectType instance, System.Text.Encoding encoding)
		where ObjectType : Serialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(encoding);
		return serialise(instance);
	}

	/// <inheritdoc />
	public ObjectType deserialiseFromBytes<ObjectType>(byte[] data, System.Text.Encoding encoding)
		where ObjectType : Deserialisable<ObjectType>
	{
		ArgumentNullException.ThrowIfNull(data);
		ArgumentNullException.ThrowIfNull(encoding);
		return deserialise<ObjectType>(data);
	}

	/// <summary>
	/// Decodes a Base64 string into CBOR bytes.
	/// </summary>
	/// <param name="data">The Base64 representation of CBOR bytes.</param>
	/// <returns>The decoded CBOR bytes.</returns>
	/// <exception cref="ArgumentNullException"><paramref name="data"/> is <see langword="null"/>.</exception>
	/// <exception cref="FormatException"><paramref name="data"/> is not valid Base64.</exception>
	public byte[] parseAsByteArray(string data)
	{
		ArgumentNullException.ThrowIfNull(data);
		return Convert.FromBase64String(data);
	}

	private static JsonSerializerOptions createDefaultOptions()
		=> new() { IncludeFields = true };

	private static void writeJsonValue(CborWriter writer, JsonElement value)
	{
		switch(value.ValueKind)
		{
			case JsonValueKind.Object:
				writer.WriteStartMap(value.EnumerateObject().Count());
				foreach(JsonProperty property in value.EnumerateObject())
				{
					writer.WriteTextString(property.Name);
					writeJsonValue(writer, property.Value);
				}
				writer.WriteEndMap();
				break;
			case JsonValueKind.Array:
				writer.WriteStartArray(value.GetArrayLength());
				foreach(JsonElement item in value.EnumerateArray())
					writeJsonValue(writer, item);
				writer.WriteEndArray();
				break;
			case JsonValueKind.String:
				writer.WriteTextString(value.GetString()!);
				break;
			case JsonValueKind.Number:
				if(value.TryGetInt64(out long signedValue))
					writer.WriteInt64(signedValue);
				else if(value.TryGetUInt64(out ulong unsignedValue))
					writer.WriteUInt64(unsignedValue);
				else
					writer.WriteDouble(value.GetDouble());
				break;
			case JsonValueKind.True:
				writer.WriteBoolean(true);
				break;
			case JsonValueKind.False:
				writer.WriteBoolean(false);
				break;
			case JsonValueKind.Null:
				writer.WriteNull();
				break;
			default:
				throw new JsonException($"JSON value kind {value.ValueKind} cannot be encoded as CBOR.");
		}
	}

	private static void writeCborValue(CborReader reader, Utf8JsonWriter writer)
	{
		switch(reader.PeekState())
		{
			case CborReaderState.StartMap:
				int? mapLength = reader.ReadStartMap();
				writer.WriteStartObject();
				for(int index = 0; mapLength is int mapEntryCount ? index < mapEntryCount : reader.PeekState() != CborReaderState.EndMap; index++)
				{
					if(reader.PeekState() != CborReaderState.TextString)
						throw new JsonException("CBOR map keys must be text strings to map to a JSON object.");
					writer.WritePropertyName(reader.ReadTextString());
					writeCborValue(reader, writer);
				}
				reader.ReadEndMap();
				writer.WriteEndObject();
				break;
			case CborReaderState.StartArray:
				int? arrayLength = reader.ReadStartArray();
				writer.WriteStartArray();
				for(int index = 0; arrayLength is int arrayItemCount ? index < arrayItemCount : reader.PeekState() != CborReaderState.EndArray; index++)
					writeCborValue(reader, writer);
				reader.ReadEndArray();
				writer.WriteEndArray();
				break;
			case CborReaderState.TextString:
				writer.WriteStringValue(reader.ReadTextString());
				break;
			case CborReaderState.ByteString:
				writer.WriteStringValue(Convert.ToBase64String(reader.ReadByteString()));
				break;
			case CborReaderState.UnsignedInteger:
				writer.WriteNumberValue(reader.ReadUInt64());
				break;
			case CborReaderState.NegativeInteger:
				writer.WriteNumberValue(reader.ReadInt64());
				break;
			case CborReaderState.HalfPrecisionFloat:
			case CborReaderState.SinglePrecisionFloat:
			case CborReaderState.DoublePrecisionFloat:
				double number = reader.ReadDouble();
				if(double.IsFinite(number))
					writer.WriteNumberValue(number);
				else
					writer.WriteStringValue(double.IsNaN(number) ? "NaN" : number > 0 ? "Infinity" : "-Infinity");
				break;
			case CborReaderState.Boolean:
				writer.WriteBooleanValue(reader.ReadBoolean());
				break;
			case CborReaderState.Null:
				reader.ReadNull();
				writer.WriteNullValue();
				break;
			default:
				throw new JsonException($"CBOR value state {reader.PeekState()} is not supported by the JSON-compatible object model.");
		}
	}
}

/// <summary>
/// Provides standard JSON and CBOR engines and type-based serialization conveniences.
/// </summary>
public static class Engines
{
	/// <summary>
	/// Gets the default CBOR engine.
	/// </summary>
	public static CborEngine standardCborEngine { get; } = new();

	/// <summary>
	/// Gets the default JSON engine.
	/// </summary>
	public static JsonEngine standardJsonEngine { get; } = new();

	extension<ObjectType>(ObjectType instance)
		where ObjectType : Serialisable<ObjectType>
	{
		/// <summary>
		/// Serializes this value as CBOR bytes using the standard engine.
		/// </summary>
		public byte[] asCborByteArray
			=> standardCborEngine.serialise(instance);

		/// <summary>
		/// Serializes this value as Base64-encoded CBOR text using the standard engine.
		/// </summary>
		public string asCborString
			=> standardCborEngine.serialiseToString(instance);

		/// <summary>
		/// Serializes this value as JSON text using the standard engine.
		/// </summary>
		public string asJsonString
			=> standardJsonEngine.serialise(instance);
	}

	extension<ObjectType>(ObjectType instance)
		where ObjectType : Deserialisable<ObjectType>
	{
		/// <summary>
		/// Deserializes CBOR bytes into this type using the standard engine.
		/// </summary>
		/// <param name="data">The CBOR data.</param>
		public static ObjectType fromCborByteArray(byte[] data)
			=> standardCborEngine.deserialise<ObjectType>(data);

		/// <summary>
		/// Deserializes Base64-encoded CBOR text into this type using the standard engine.
		/// </summary>
		/// <param name="data">The Base64 CBOR data.</param>
		public static ObjectType fromCborString(string data)
			=> standardCborEngine.deserialiseFromString<ObjectType>(data);

		/// <summary>
		/// Deserializes JSON text into this type using the standard engine.
		/// </summary>
		/// <param name="data">The JSON data.</param>
		public static ObjectType fromJsonString(string data)
			=> standardJsonEngine.deserialise<ObjectType>(data);
	}
}
