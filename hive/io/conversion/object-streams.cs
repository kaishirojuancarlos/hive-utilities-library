namespace hive.io.conversion;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using hive.data;
using hive.execution;
using hive.io;
using hive.io.core;
using HiveStream = hive.io.core.Stream;

/// <summary>
/// Reads and writes length-prefixed objects using a byte-oriented serialization engine.
/// </summary>
/// <remarks>
/// The default engine is CBOR unless a different default is supplied. Engines with a native <see cref="byte[]"/> representation work directly
/// unless they implement <see cref="ByteArrayCapableEngine{DataType}"/>, in which case its byte-array mapping takes precedence.
/// An engine whose serialized data implements <see cref="ConvertibleTo{byte[]}"/> can write through that
/// conversion, and data types implementing <see cref="ConvertibleFrom{byte[]}"/> can be reconstructed
/// from bytes. Other engines can provide a string mapping through <see cref="StringCapableEngine{DataType}"/>.
/// The byte-array mapping is optional for native byte-array engines and does not determine whether they are compatible.
/// </remarks>
public sealed class ObjectStream: HiveStream
{
    private const int frameHeaderSize = sizeof(int);
    private const int defaultMaximumObjectSize = 64 * 1024 * 1024;
    private static readonly CborEngine defaultCborEngine = new();
    private static readonly ConcurrentDictionary<Type, Func<byte[], object>> byteArrayConverters = new();
    private static readonly MethodInfo convertFromBytesMethod = typeof(ObjectStream).GetMethod(
        nameof(convertFromBytes), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo createDefaultEngineAdapterMethod = typeof(ObjectStream).GetMethod(
        nameof(createDefaultEngineAdapter), BindingFlags.NonPublic | BindingFlags.Static)!;

    private readonly DataStream dataStream;
    private readonly Encoding encoding;
    private readonly int maximumObjectSize;
    private readonly IDefaultEngineAdapter? defaultEngine;
    private bool closed;

    /// <summary>
    /// Creates an object stream over an existing data stream.
    /// </summary>
    /// <param name="dataStream">The byte stream used to transport framed serialized objects.</param>
    /// <param name="encoding">The encoding used for string-based engines; defaults to UTF-8.</param>
    /// <param name="maximumObjectSize">The maximum serialized payload size in bytes.</param>
    /// <param name="defaultEngine">The engine used by calls that do not specify an engine; defaults to CBOR.</param>
    public ObjectStream(
        DataStream dataStream,
        Encoding? encoding = null,
        int maximumObjectSize = defaultMaximumObjectSize,
        object? defaultEngine = null)
    {
        ArgumentNullException.ThrowIfNull(dataStream);
        ArgumentOutOfRangeException.ThrowIfNegative(maximumObjectSize);

        this.dataStream = dataStream;
        this.encoding = encoding ?? Encoding.UTF8;
        this.maximumObjectSize = maximumObjectSize;
        this.defaultEngine = createEngineAdapter(defaultEngine);
        SequentialExecutions.associateWith(this, dataStream);
    }

    /// <summary>
    /// Creates an object stream over a parent stream, using every direction it supports.
    /// </summary>
    /// <param name="parentStream">The byte source and/or destination.</param>
    /// <param name="encoding">The encoding used for string-based engines; defaults to UTF-8.</param>
    /// <param name="maximumObjectSize">The maximum serialized payload size in bytes.</param>
    /// <param name="defaultEngine">The engine used by calls that do not specify an engine; defaults to CBOR.</param>
    public ObjectStream(
        HiveStream parentStream,
        Encoding? encoding = null,
        int maximumObjectSize = defaultMaximumObjectSize,
        object? defaultEngine = null)
        : this(new DataStream(parentStream), encoding, maximumObjectSize, defaultEngine)
    {
    }

    /// <summary>
    /// Creates an object stream over separate optional input and output streams.
    /// </summary>
    /// <param name="parentOutput">The byte destination, or <see langword="null"/> when writing is unavailable.</param>
    /// <param name="parentInput">The byte source, or <see langword="null"/> when reading is unavailable.</param>
    /// <param name="encoding">The encoding used for string-based engines; defaults to UTF-8.</param>
    /// <param name="maximumObjectSize">The maximum serialized payload size in bytes.</param>
    /// <param name="defaultEngine">The engine used by calls that do not specify an engine; defaults to CBOR.</param>
    public ObjectStream(
        OutputStream? parentOutput,
        InputStream? parentInput,
        Encoding? encoding = null,
        int maximumObjectSize = defaultMaximumObjectSize,
        object? defaultEngine = null)
        : this(new DataStream(parentOutput, parentInput), encoding, maximumObjectSize, defaultEngine)
    {
    }

    /// <summary>
    /// Gets whether this object stream has been closed.
    /// </summary>
    public bool isClosed
        => SequentialExecutions.execute(this, () => closed);

    /// <summary>
    /// Serializes and writes an object using the configured default engine, or CBOR when none was supplied.
    /// </summary>
    /// <typeparam name="ObjectType">The serializable object type.</typeparam>
    /// <param name="instance">The value to serialize.</param>
    public void writeObject<ObjectType>(ObjectType instance)
        where ObjectType : Serialisable<ObjectType>
    {
        if(defaultEngine is null)
        {
            writeObject(instance, (Engine<byte[]>)defaultCborEngine);
            return;
        }

        writeSerializedObject(() => defaultEngine.serialise(instance));
    }

    /// <summary>
    /// Serializes and writes an object using the supplied engine.
    /// </summary>
    /// <typeparam name="ObjectType">The serializable object type.</typeparam>
    /// <param name="instance">The value to serialize.</param>
    /// <param name="engine">The engine used for serialization.</param>
    public void writeObject<ObjectType>(ObjectType instance, Engine<byte[]> engine)
        where ObjectType : Serialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        writeSerializedObject(() => serialiseToBytes(instance, engine));
    }

    /// <summary>
    /// Serializes and writes an object using an engine whose native representation is a byte array.
    /// </summary>
    /// <typeparam name="ObjectType">The serializable object type.</typeparam>
    /// <param name="instance">The value to serialize.</param>
    /// <param name="engine">The engine used for serialization.</param>
    public void writeObject<ObjectType>(ObjectType instance, ByteArrayCapableEngine<byte[]> engine)
        where ObjectType : Serialisable<ObjectType>
        => writeObject<ObjectType, byte[]>(instance, engine);

    /// <summary>
    /// Serializes and writes an object using an engine-specific byte-array representation.
    /// </summary>
    /// <typeparam name="ObjectType">The serializable object type.</typeparam>
    /// <typeparam name="DataType">The engine's native data representation.</typeparam>
    /// <param name="instance">The value to serialize.</param>
    /// <param name="engine">The engine that provides byte-array serialization.</param>
    public void writeObject<ObjectType, DataType>(ObjectType instance, ByteArrayCapableEngine<DataType> engine)
        where ObjectType : Serialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        writeSerializedObject(() => engine.serialiseToBytes(instance, encoding));
    }


    /// <summary>
    /// Serializes and writes an object using the supplied engine.
    /// </summary>
    /// <typeparam name="ObjectType">The serializable object type.</typeparam>
    /// <typeparam name="DataType">The engine's native data representation.</typeparam>
    /// <param name="instance">The value to serialize.</param>
    /// <param name="engine">The engine used for serialization.</param>
    public void writeObject<ObjectType, DataType>(ObjectType instance, Engine<DataType> engine)
        where ObjectType : Serialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        writeSerializedObject(() => serialiseToBytes(instance, engine));
    }

    /// <summary>
    /// Reads and deserializes the next object using the configured default engine, or CBOR when none was supplied.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <returns>The next object.</returns>
    public ObjectType readObject<ObjectType>()
        where ObjectType : Deserialisable<ObjectType>
    {
        if(defaultEngine is null)
            return readObject<ObjectType>((Engine<byte[]>)defaultCborEngine);

        if(!tryReadObject<ObjectType>(payload => defaultEngine.deserialise<ObjectType>(payload), out ObjectType? value))
            throw new EndOfStreamException("The object stream contains no more objects.");
        return value!;
    }

    /// <summary>
    /// Reads and deserializes the next object using an engine whose native representation is a byte array.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <returns>The next object.</returns>
    public ObjectType readObject<ObjectType>(Engine<byte[]> engine)
        where ObjectType : Deserialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        return readObject<ObjectType, byte[]>(engine);
    }

    /// <summary>
    /// Reads and deserializes the next object using an engine whose native representation is a byte array.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <returns>The next object.</returns>
    public ObjectType readObject<ObjectType>(ByteArrayCapableEngine<byte[]> engine)
        where ObjectType : Deserialisable<ObjectType>
        => readObject<ObjectType, byte[]>(engine);

    /// <summary>
    /// Reads and deserializes the next object using the supplied engine.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <typeparam name="DataType">The engine's native data representation.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <returns>The next object.</returns>
    public ObjectType readObject<ObjectType, DataType>(Engine<DataType> engine)
        where ObjectType : Deserialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        if(!tryReadObject<ObjectType, DataType>(engine, out ObjectType? value))
            throw new EndOfStreamException("The object stream contains no more objects.");
        return value!;
    }

    /// <summary>
    /// Attempts to read the next object using the configured default engine, or CBOR when none was supplied.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <param name="value">Receives the object, or its default value at a clean end of stream.</param>
    /// <returns><see langword="true"/> if an object was read; otherwise, <see langword="false"/>.</returns>
    public bool tryReadObject<ObjectType>(out ObjectType? value)
        where ObjectType : Deserialisable<ObjectType>
    {
        if(defaultEngine is null)
            return tryReadObject<ObjectType>((Engine<byte[]>)defaultCborEngine, out value);

        return tryReadObject<ObjectType>(payload => defaultEngine.deserialise<ObjectType>(payload), out value);
    }

    /// <summary>
    /// Attempts to read the next object using an engine whose native representation is a byte array.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <param name="value">Receives the object, or its default value at a clean end of stream.</param>
    /// <returns><see langword="true"/> if an object was read; otherwise, <see langword="false"/>.</returns>
    public bool tryReadObject<ObjectType>(Engine<byte[]> engine, out ObjectType? value)
        where ObjectType : Deserialisable<ObjectType>
        => tryReadObject<ObjectType, byte[]>(engine, out value);

    /// <summary>
    /// Attempts to read the next object using an engine whose native representation is a byte array.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <param name="value">Receives the object, or its default value at a clean end of stream.</param>
    /// <returns><see langword="true"/> if an object was read; otherwise, <see langword="false"/>.</returns>
    public bool tryReadObject<ObjectType>(ByteArrayCapableEngine<byte[]> engine, out ObjectType? value)
        where ObjectType : Deserialisable<ObjectType>
        => tryReadObject<ObjectType, byte[]>(engine, out value);

    /// <summary>
    /// Attempts to read the next object using an engine that defines its byte-array representation.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <typeparam name="DataType">The engine's native data representation.</typeparam>
    /// <param name="engine">The engine that provides the byte-array representation.</param>
    /// <param name="value">Receives the object, or its default value at a clean end of stream.</param>
    /// <returns><see langword="true"/> if an object was read; otherwise, <see langword="false"/>.</returns>
    public bool tryReadObject<ObjectType, DataType>(ByteArrayCapableEngine<DataType> engine, out ObjectType? value)
        where ObjectType : Deserialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        return tryReadObject<ObjectType>(payload => engine.deserialiseFromBytes<ObjectType>(payload, encoding), out value);
    }

    /// <summary>
    /// Attempts to read the next object using the supplied engine.
    /// </summary>
    /// <typeparam name="ObjectType">The deserializable object type.</typeparam>
    /// <typeparam name="DataType">The engine's native data representation.</typeparam>
    /// <param name="engine">The engine used for deserialization.</param>
    /// <param name="value">Receives the object, or its default value at a clean end of stream.</param>
    /// <returns><see langword="true"/> if an object was read; otherwise, <see langword="false"/>.</returns>
    public bool tryReadObject<ObjectType, DataType>(Engine<DataType> engine, out ObjectType? value)
        where ObjectType : Deserialisable<ObjectType>
    {
        ArgumentNullException.ThrowIfNull(engine);
        return tryReadObject<ObjectType>(payload => deserialiseFromBytes<ObjectType, DataType>(engine, payload), out value);
    }

    /// <summary>
    /// Writes an object using the configured default engine, or CBOR when none was supplied.
    /// </summary>
    public void write<ObjectType>(ObjectType instance)
        where ObjectType : Serialisable<ObjectType>
        => writeObject(instance);

    /// <summary>
    /// Writes an object using an engine whose native representation is a byte array.
    /// </summary>
    public void write<ObjectType>(ObjectType instance, Engine<byte[]> engine)
        where ObjectType : Serialisable<ObjectType>
        => writeObject(instance, engine);

    /// <summary>

    /// <summary>
    /// Writes an object using a byte-array engine.
    /// </summary>
    public void write<ObjectType>(ObjectType instance, ByteArrayCapableEngine<byte[]> engine)
        where ObjectType : Serialisable<ObjectType>
        => writeObject(instance, engine);

    /// <summary>
    /// Writes an object using an engine-specific byte-array representation.
    /// </summary>
    public void write<ObjectType, DataType>(ObjectType instance, ByteArrayCapableEngine<DataType> engine)
        where ObjectType : Serialisable<ObjectType>
        => writeObject(instance, engine);


    /// <summary>
    /// Writes an object whose serialized data type converts to a byte array.
    /// </summary>
    public void write<ObjectType, DataType>(ObjectType instance, Engine<DataType> engine)
        where ObjectType : Serialisable<ObjectType>
        => writeObject<ObjectType, DataType>(instance, engine);

    /// <summary>
    /// Reads an object using the configured default engine, or CBOR when none was supplied.
    /// </summary>
    public ObjectType read<ObjectType>()
        where ObjectType : Deserialisable<ObjectType>
        => readObject<ObjectType>();

    /// <summary>
    /// Reads an object using the supplied engine.
    /// </summary>
    public ObjectType read<ObjectType>(Engine<byte[]> engine)
        where ObjectType : Deserialisable<ObjectType>
        => readObject<ObjectType>(engine);

    /// <summary>

    /// <summary>
    /// Reads an object using a byte-array engine.
    /// </summary>
    public ObjectType read<ObjectType>(ByteArrayCapableEngine<byte[]> engine)
        where ObjectType : Deserialisable<ObjectType>
        => readObject<ObjectType>(engine);

    /// <summary>
    /// Reads an object using an explicitly typed engine with a byte-array conversion path.
    /// </summary>
    public ObjectType read<ObjectType, DataType>(Engine<DataType> engine)
        where ObjectType : Deserialisable<ObjectType>
        => readObject<ObjectType, DataType>(engine);

    /// <summary>
    /// Flushes the underlying data stream.
    /// </summary>
    public void flush()
    {
        SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            dataStream.flush();
        });
    }

    /// <summary>
    /// Flushes and closes this wrapper without closing the supplied parent stream.
    /// </summary>
    public void close()
    {
        SequentialExecutions.execute(this, () =>
        {
            if(closed)
                return;
            try
            {
                dataStream.flush();
            }
            finally
            {
                closed = true;
            }
        });
    }


    private void writeFrame(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if(payload.Length > maximumObjectSize)
            throw new InvalidDataException($"The serialized object exceeds the maximum size of {maximumObjectSize} bytes.");

        byte[] frame = new byte[frameHeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, frameHeaderSize);
        dataStream.write(frame, 0, frame.Length);
    }

    private void writeSerializedObject(Func<byte[]> serialise)
    {
        SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            writeFrame(serialise());
        });
    }

    private byte[] serialiseToBytes<ObjectType, DataType>(ObjectType instance, Engine<DataType> engine)
        where ObjectType : Serialisable<ObjectType>
    {
        if(engine is ByteArrayCapableEngine<DataType> byteArrayEngine)
            return byteArrayEngine.serialiseToBytes(instance, encoding)
                ?? throw new InvalidDataException("The serialization engine returned null byte data.");

        if(typeof(DataType) == typeof(byte[]))
        {
            byte[]? bytes = engine.serialise(instance) as byte[];
            return bytes ?? throw new InvalidDataException("The serialization engine returned null byte data.");
        }

        if(engine is StringCapableEngine<DataType> stringEngine)
            return encoding.GetBytes(stringEngine.serialiseToString(instance)
                ?? throw new InvalidDataException("The serialization engine returned a null string representation."));

        DataType serialized = engine.serialise(instance);
        if(serialized is null)
            throw new InvalidDataException("The serialization engine returned null data.");

        if(serialized is ConvertibleTo<byte[]> convertible)
            return convertible.convert<byte[]>()
                ?? throw new InvalidDataException("The serialized data conversion returned null byte data.");

        if(serialized is string text)
            return encoding.GetBytes(text);

        throw new NotSupportedException(
            $"Engine data type {typeof(DataType)} cannot be converted to object-stream bytes. " +
            $"Use byte[] data, implement {nameof(ConvertibleTo<byte[]>)} on the serialized data type, " +
            $"provide a {nameof(StringCapableEngine<DataType>)} representation, or implement {nameof(ByteArrayCapableEngine<DataType>)}.");
    }

    private ObjectType deserialiseFromBytes<ObjectType, DataType>(Engine<DataType> engine, byte[] bytes)
        where ObjectType : Deserialisable<ObjectType>
    {
        if(engine is ByteArrayCapableEngine<DataType> byteArrayEngine)
            return byteArrayEngine.deserialiseFromBytes<ObjectType>(bytes, encoding);

        if(typeof(DataType) == typeof(byte[]))
            return engine.deserialise<ObjectType>((DataType)(object)bytes);

        if(engine is StringCapableEngine<DataType> stringEngine)
            return stringEngine.deserialiseFromString<ObjectType>(encoding.GetString(bytes));

        if(typeof(ConvertibleFrom<byte[]>).IsAssignableFrom(typeof(DataType)))
        {
            Func<byte[], object> converter = byteArrayConverters.GetOrAdd(
                typeof(DataType),
                dataType => (Func<byte[], object>)convertFromBytesMethod
                    .MakeGenericMethod(dataType)
                    .CreateDelegate(typeof(Func<byte[], object>)));
            return engine.deserialise<ObjectType>((DataType)converter(bytes));
        }

        if(typeof(DataType) == typeof(string))
            return engine.deserialise<ObjectType>((DataType)(object)encoding.GetString(bytes));

        throw new NotSupportedException(
            $"Engine data type {typeof(DataType)} cannot be reconstructed from object-stream bytes. " +
            $"Implement {nameof(ConvertibleFrom<byte[]>)} on the engine data type, provide a " +
            $"{nameof(StringCapableEngine<DataType>)} representation, or implement {nameof(ByteArrayCapableEngine<DataType>)}.");
    }

    private static object convertFromBytes<DataType>(byte[] bytes)
        where DataType : ConvertibleFrom<byte[]>
        => DataType.convertFrom(bytes)
            ?? throw new InvalidDataException("The serialized data conversion returned null.");

    private IDefaultEngineAdapter? createEngineAdapter(object? engine)
    {
        if(engine is null)
            return null;

        Type[] dataTypes = engine.GetType().GetInterfaces()
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Engine<>))
            .Select(type => type.GetGenericArguments()[0])
            .Distinct()
            .ToArray();
        if(dataTypes.Length != 1)
            throw new ArgumentException("The default engine must implement exactly one Engine<T> interface.", nameof(engine));

        return (IDefaultEngineAdapter)createDefaultEngineAdapterMethod
            .MakeGenericMethod(dataTypes[0])
            .Invoke(null, [this, engine])!;
    }

    private static IDefaultEngineAdapter createDefaultEngineAdapter<DataType>(ObjectStream instance, object engine)
        => new DefaultEngineAdapter<DataType>(instance, (Engine<DataType>)engine);

    private interface IDefaultEngineAdapter
    {
        byte[] serialise<ObjectType>(ObjectType instance)
            where ObjectType : Serialisable<ObjectType>;

        ObjectType deserialise<ObjectType>(byte[] payload)
            where ObjectType : Deserialisable<ObjectType>;
    }

    private sealed class DefaultEngineAdapter<DataType>(ObjectStream instance, Engine<DataType> engine) : IDefaultEngineAdapter
    {
        public byte[] serialise<ObjectType>(ObjectType value)
            where ObjectType : Serialisable<ObjectType>
            => instance.serialiseToBytes(value, engine);

        public ObjectType deserialise<ObjectType>(byte[] payload)
            where ObjectType : Deserialisable<ObjectType>
            => instance.deserialiseFromBytes<ObjectType, DataType>(engine, payload);
    }

    private bool tryReadObject<ObjectType>(Func<byte[], ObjectType> deserialise, out ObjectType? value)
    {
        ObjectType? result = default;
        bool hasValue = SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            byte[]? payload = readFrame();
            if(payload is null)
                return false;

            result = deserialise(payload);
            return true;
        });

        value = result;
        return hasValue;
    }

    private byte[]? readFrame()
    {
        byte[] header = new byte[frameHeaderSize];
        int firstByte = dataStream.read(header, 0, 1);
        if(firstByte < 0)
            return null;
        if(firstByte != 1)
            throw new EndOfStreamException("The input stream did not provide the complete object frame header.");

        readExactly(header, 1, frameHeaderSize - 1);
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header);
        if(payloadLength < 0)
            throw new InvalidDataException("The object frame length cannot be negative.");
        if(payloadLength > maximumObjectSize)
            throw new InvalidDataException($"The object frame exceeds the maximum size of {maximumObjectSize} bytes.");

        byte[] payload = new byte[payloadLength];
        readExactly(payload, 0, payloadLength);
        return payload;
    }

    private void readExactly(byte[] destination, int offset, int count)
    {
        int totalRead = 0;
        while(totalRead < count)
        {
            int bytesRead = dataStream.read(destination, offset + totalRead, count - totalRead);
            if(bytesRead <= 0)
                throw new EndOfStreamException("The input stream ended before the complete object frame could be read.");
            totalRead += bytesRead;
        }
    }

    private void ensureOpen()
    {
        if(closed)
            throw new ObjectDisposedException(nameof(ObjectStream));
    }
}

/// <summary>
/// Provides shortcuts for wrapping byte streams with object serialization.
/// </summary>
public static class ObjectStreams
{
    private const int defaultMaximumObjectSize = 64 * 1024 * 1024;

    /// <summary>
    /// Wraps a stream in a dynamic object stream, which uses CBOR by default.
    /// </summary>
    /// <param name="instance">The byte input stream, output stream, or duplex stream to wrap.</param>
    /// <param name="encoding">The encoding used by string-based engine mappings; defaults to UTF-8.</param>
    /// <param name="maximumObjectSize">The maximum serialized payload size in bytes.</param>
    /// <param name="defaultEngine">The engine used when an object operation does not supply one; defaults to CBOR.</param>
    /// <returns>The object stream wrapper.</returns>
    public static ObjectStream asObjectStream(
        this HiveStream instance,
        Encoding? encoding = null,
        int maximumObjectSize = defaultMaximumObjectSize,
        object? defaultEngine = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        return instance is DataStream dataStream
            ? new ObjectStream(dataStream, encoding, maximumObjectSize, defaultEngine)
            : new ObjectStream(instance, encoding, maximumObjectSize, defaultEngine);
    }
}