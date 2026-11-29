namespace hive.io;

using hive.data;
using hive.io.core;
using hive.io.filesystem;
using System.Buffers.Binary;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SystemFileStream = System.IO.FileStream;

/// <summary>
/// Stores bytes locally and can optionally forward writes to, or read from, parent streams.
/// </summary>
public class ByteStream: OutputStream, InputStream, ConvertibleTo<byte[]>
{
	private readonly byte[] buffer;
	private byte[] store;
	private readonly bool dynamicallyExpand;
	private readonly OutputStream? parentOutput;
	private readonly InputStream? parentInput;
	private int storeSize;
	private int bufferSize;
	private int readPosition;
	private bool closed;

	/// <summary>
	/// Creates a byte stream with the specified buffer and store sizes.
	/// </summary>
	/// <param name="bufferSize">The size of the write buffer in bytes.</param>
	/// <param name="storeSize">The initial local store capacity in bytes.</param>
	public ByteStream(int bufferSize, int storeSize) : this(bufferSize, storeSize, null, null) { }
	/// <summary>
	/// Creates a byte stream with optional parent input and output streams.
	/// </summary>
	/// <param name="bufferSize">The size of the write buffer in bytes.</param>
	/// <param name="storeSize">The initial local store capacity in bytes.</param>
	/// <param name="parentOutput">The optional destination for forwarded bytes.</param>
	/// <param name="parentInput">The optional source for reads after local data is exhausted.</param>
	public ByteStream(int bufferSize, int storeSize, OutputStream? parentOutput, InputStream? parentInput)
	{
		if(bufferSize < Stream.minimumBufferSize)
			throw new ArgumentOutOfRangeException(nameof(bufferSize), $"Buffer size must be at least {Stream.minimumBufferSize} bytes.");
		if(storeSize < Stream.minimumStoreSize)
			throw new ArgumentOutOfRangeException(nameof(storeSize), $"Store size must be at least {Stream.minimumStoreSize} bytes.");
		buffer = new byte[bufferSize];
		dynamicallyExpand = (storeSize <= Stream.dynamicExpansionThreshold);
		store = new byte[
				dynamicallyExpand
					? Math.Max(bufferSize, Stream.dynamicExpansionThreshold)
					: storeSize
		];
		this.parentOutput = parentOutput;
		this.parentInput = parentInput;
	}
	/// <summary>
	/// Creates a byte stream with the specified buffer size and the default store capacity.
	/// </summary>
	/// <param name="bufferSize">The size of the write buffer in bytes.</param>
	public ByteStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize, null, null) { }
	/// <summary>
	/// Creates a byte stream that forwards output to the specified parent stream.
	/// </summary>
	/// <param name="parentOutput">The destination for forwarded bytes.</param>
	public ByteStream(OutputStream parentOutput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, null) { }
	/// <summary>
	/// Creates a byte stream with optional parent input and output streams.
	/// </summary>
	/// <param name="parentOutput">The optional destination for forwarded bytes.</param>
	/// <param name="parentInput">The optional source for reads after local data is exhausted.</param>
	public ByteStream(OutputStream? parentOutput, InputStream? parentInput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput) { }
	/// <summary>
	/// Creates a byte stream with default buffer and store sizes and no parent streams.
	/// </summary>
	public ByteStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize, null, null) { }

	/// <summary>
	/// Gets whether this stream has been closed.
	/// </summary>
	public bool isClosed
		=> closed;
	/// <summary>
	/// Gets the number of bytes currently stored locally, including buffered bytes.
	/// </summary>
	public int size
		=> storeSize + bufferSize;

	/// <summary>
	/// Writes bytes to the local store and then forwards them to the optional parent output.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	public void write(byte[] data, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(data);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > data.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
		if(!dynamicallyExpand && count > store.Length - size)
			throw new InvalidOperationException("Not enough space in the store to write the data.");
		int writtenOffset = offset;
		int writtenCount = count;
		while(count > 0)
		{
			int available = buffer.Length - bufferSize;
			int amount = Math.Min(available, count);
			Array.Copy(data, offset, buffer, bufferSize, amount);
			bufferSize += amount;
			offset += amount;
			count -= amount;
			if(bufferSize == buffer.Length)
				flushLocal();
		}
		if(parentOutput is null || writtenCount == 0)
			return;
		flushLocal();
		parentOutput.write(data, writtenOffset, writtenCount);
	}
	/// <summary>
	/// Moves buffered bytes into the local store and flushes the optional parent output.
	/// </summary>
	public void flush()
	{
		ensureOpen();
		flushLocal();
		parentOutput?.flush();
	}
	/// <summary>
	/// Moves pending buffer contents into the local store.
	/// </summary>
	private void flushLocal()
	{
		if(bufferSize == 0)
			return;
		ensureStoreCapacity(storeSize + bufferSize);
		Array.Copy(buffer, 0, store, storeSize, bufferSize);
		storeSize += bufferSize;
		bufferSize = 0;
	}
	/// <summary>
	/// Reads local bytes first, then reads from the optional parent input when local data is exhausted.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when no parent input is available or it has ended.</returns>
	public int read(byte[] buffer, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(buffer);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > buffer.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
		if(count == 0)
			return 0;
		flush();
		if(readPosition >= storeSize)
			return parentInput?.read(buffer, offset, count) ?? -1;
		int amount = Math.Min(count, storeSize - readPosition);
		Array.Copy(store, readPosition, buffer, offset, amount);
		readPosition += amount;
		return amount;
	}

	/// <summary>
	/// Copies the locally stored bytes into a new array without consuming them.
	/// </summary>
	/// <typeparam name="T">The requested conversion type, which must be a byte array.</typeparam>
	/// <returns>A copy of the locally stored bytes.</returns>
	byte[] ConvertibleTo<byte[]>.convert<T>()
	{
		// flush();
		byte[] result = new byte[size];
		Array.Copy(store, 0, result, 0, storeSize);
		Array.Copy(buffer, 0, result, storeSize, bufferSize);
		return result;
	}

	/// <summary>
	/// Expands the local store when dynamic expansion is enabled.
	/// </summary>
	/// <param name="requiredSize">The minimum required store capacity.</param>
	private void ensureStoreCapacity(int requiredSize)
	{
		if(requiredSize <= store.Length)
			return;
		if(!dynamicallyExpand)
			throw new InvalidOperationException("Not enough space in the store to write the data.");
		int newCapacity = Math.Max(store.Length, 1024);
		while(newCapacity < requiredSize)
		{
			if(newCapacity > int.MaxValue / 2)
			{
				newCapacity = requiredSize;
				break;
			}
			newCapacity *= 2;
		}
		Array.Resize(ref store, newCapacity);
	}
	/// <summary>
	/// Throws when this stream has already been closed.
	/// </summary>
	private void ensureOpen()
	{
		if(isClosed)
			throw new ObjectDisposedException(nameof(ByteStream));
	}
	/// <summary>
	/// Flushes and closes this stream without closing its parent streams.
	/// </summary>
	public void close()
	{
		if(isClosed)
			return;
		try
		{
			flush();
		}
		finally
		{
			closed = true;
		}
	}
}

/// <summary>
/// Stores characters locally and can optionally forward UTF-8 output to, or read from, parent streams.
/// </summary>
public class StringStream: OutputStream, InputStream, ConvertibleTo<string>
{
	private enum ParentReadMode { None, Bytes, Characters }

	private readonly char[] buffer;
	private char[] store;
	private readonly bool dynamicallyExpand;
	private readonly OutputStream? parentOutput;
	private readonly InputStream? parentInput;
	private readonly Decoder parentInputDecoder = Encoding.UTF8.GetDecoder();
	private readonly byte[] parentInputBuffer = new byte[4096];
	private readonly Queue<char> parentInputCharacters = new();
	private byte[]? pendingEncodedBytes;
	private int pendingEncodedBytePosition;
	private int pendingEncodedCharEnd;

	private int storeSize;
	private int bufferSize;
	private int readPosition;

	private bool closed;
	private bool parentInputEnded;
	private ParentReadMode parentReadMode;

	/// <summary>
	/// Creates a string stream with the specified buffer and store sizes.
	/// </summary>
	/// <param name="bufferSize">The number of characters in the write buffer.</param>
	/// <param name="storeSize">The initial local store capacity in characters.</param>
	public StringStream(int bufferSize, int storeSize) : this(bufferSize, storeSize, null, null) { }
	/// <summary>
	/// Creates a string stream with optional parent input and output streams.
	/// </summary>
	/// <param name="bufferSize">The number of characters in the write buffer.</param>
	/// <param name="storeSize">The initial local store capacity in characters.</param>
	/// <param name="parentOutput">The optional destination for forwarded UTF-8 bytes.</param>
	/// <param name="parentInput">The optional source for reads after local characters are exhausted.</param>
	public StringStream(int bufferSize, int storeSize, OutputStream? parentOutput, InputStream? parentInput)
	{
		if(bufferSize <= 0)
			throw new ArgumentOutOfRangeException(nameof(bufferSize), "Buffer size must be greater than zero.");
		if(storeSize < 0)
			throw new ArgumentOutOfRangeException(nameof(storeSize), "Store size cannot be negative.");
		buffer = new char[bufferSize];
		dynamicallyExpand = storeSize <= Stream.dynamicExpansionThreshold;
		store = new char[
				dynamicallyExpand
					? Math.Max(bufferSize, Stream.dynamicExpansionThreshold)
					: storeSize
		];
		this.parentOutput = parentOutput;
		this.parentInput = parentInput;
	}
	/// <summary>
	/// Creates a string stream with the specified buffer size and the default store capacity.
	/// </summary>
	/// <param name="bufferSize">The number of characters in the write buffer.</param>
	public StringStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize, null, null) { }
	/// <summary>
	/// Creates a string stream that forwards output to the specified parent stream.
	/// </summary>
	/// <param name="parentOutput">The destination for forwarded UTF-8 bytes.</param>
	public StringStream(OutputStream parentOutput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, null) { }
	/// <summary>
	/// Creates a string stream with optional parent input and output streams.
	/// </summary>
	/// <param name="parentOutput">The optional destination for forwarded UTF-8 bytes.</param>
	/// <param name="parentInput">The optional source for reads after local characters are exhausted.</param>
	public StringStream(OutputStream? parentOutput, InputStream? parentInput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput) { }
	/// <summary>
	/// Creates a string stream with default buffer and store sizes and no parent streams.
	/// </summary>
	public StringStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize, null, null) { }
	/// <summary>
	/// Gets whether this stream has been closed.
	/// </summary>
	public bool isClosed
		=> closed;
	/// <summary>
	/// Gets the number of characters currently stored locally, including buffered characters.
	/// </summary>
	public int size
		=> storeSize + bufferSize;

	/// <summary>
	/// Writes a string to the local store and then forwards its UTF-8 representation to the optional parent output.
	/// </summary>
	/// <param name="data">The string to write.</param>
	public void write(string data)
	{
		ArgumentNullException.ThrowIfNull(data);
		write(data.asCharArray, 0, data.Length);
	}
	/// <summary>
	/// Writes a character range to the local store and then forwards its UTF-8 representation to the optional parent output.
	/// </summary>
	/// <param name="data">The character array containing the data.</param>
	/// <param name="offset">The zero-based index of the first character to write.</param>
	/// <param name="count">The number of characters to write.</param>
	public void write(char[] data, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(data);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > data.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
		if(!dynamicallyExpand && count > store.Length - size)
			throw new InvalidOperationException("Not enough space in the store to write the data.");
		int writtenOffset = offset;
		int writtenCount = count;
		while(count > 0)
		{
			int available = buffer.Length - bufferSize;
			int amount = Math.Min(available, count);
			Array.Copy(data, offset, buffer, bufferSize, amount);
			bufferSize += amount;
			offset += amount;
			count -= amount;
			if(bufferSize == buffer.Length)
				flushLocal();
		}
		if(parentOutput is null || writtenCount == 0)
			return;
		flushLocal();
		byte[] encoded = Encoding.UTF8.GetBytes(data, writtenOffset, writtenCount);
		parentOutput.write(encoded, 0, encoded.Length);
	}
	/// <summary>
	/// Moves buffered characters into the local store and flushes the optional parent output.
	/// </summary>
	public void flush()
	{
		ensureOpen();
		flushLocal();
		parentOutput?.flush();
	}
	/// <summary>
	/// Moves pending buffer contents into the local store.
	/// </summary>
	private void flushLocal()
	{
		if(bufferSize == 0)
			return;
		ensureStoreCapacity(storeSize + bufferSize);
		Array.Copy(buffer, 0, store, storeSize, bufferSize);
		storeSize += bufferSize;
		bufferSize = 0;
	}
	/// <summary>
	/// Reads local characters first, then reads and UTF-8 decodes the optional parent input when local data is exhausted.
	/// </summary>
	/// <param name="buffer">The destination character array.</param>
	/// <param name="offset">The zero-based index at which to place the first character read.</param>
	/// <param name="count">The maximum number of characters to read.</param>
	/// <returns>The number of characters read, zero for an empty read, or a negative value when no parent input remains.</returns>
	public int read(char[] buffer, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(buffer);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > buffer.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
		if(count == 0)
			return 0;
		if(pendingEncodedBytes is not null)
			throw new InvalidOperationException("Character reads cannot continue until the pending encoded bytes have been read.");
		flush();
		if(readPosition >= storeSize)
			return readFromParent(buffer, offset, count);
		int amount = Math.Min(count, storeSize - readPosition);
		Array.Copy(store, readPosition, buffer, offset, amount);
		readPosition += amount;
		return amount;
	}
	/// <summary>
	/// Decodes parent input incrementally as UTF-8 and returns available characters.
	/// </summary>
	/// <param name="buffer">The destination character array.</param>
	/// <param name="offset">The zero-based index at which to place the first character read.</param>
	/// <param name="count">The maximum number of characters to read.</param>
	/// <returns>The number of characters read, zero when the parent temporarily returns no bytes, or a negative value at end of input.</returns>
	private int readFromParent(char[] buffer, int offset, int count)
	{
		if(parentInput is null)
			return -1;
		if(parentReadMode == ParentReadMode.Bytes)
			throw new InvalidOperationException("Parent input cannot be read as characters after byte reads have started.");
		parentReadMode = ParentReadMode.Characters;
		while(true)
		{
			int charsRead = 0;
			while(charsRead < count && parentInputCharacters.Count > 0)
				buffer[offset + charsRead++] = parentInputCharacters.Dequeue();
			if(charsRead > 0)
				return charsRead;
			if(parentInputEnded)
				return -1;

			int bytesRead = parentInput.read(parentInputBuffer, 0, parentInputBuffer.Length);
			if(bytesRead < 0)
			{
				parentInputEnded = true;
				char[] finalCharacters = new char[Encoding.UTF8.GetMaxCharCount(parentInputBuffer.Length)];
				int finalCount = parentInputDecoder.GetChars(Array.Empty<byte>(), 0, 0, finalCharacters, 0, flush: true);
				for(int i = 0; i < finalCount; i++)
					parentInputCharacters.Enqueue(finalCharacters[i]);
				continue;
			}
			if(bytesRead == 0)
				return 0;

			char[] decoded = new char[Encoding.UTF8.GetMaxCharCount(bytesRead)];
			int decodedCount = parentInputDecoder.GetChars(parentInputBuffer, 0, bytesRead, decoded, 0, flush: false);
			for(int i = 0; i < decodedCount; i++)
				parentInputCharacters.Enqueue(decoded[i]);
		}
	}

	/// <summary>
	/// Copies the locally stored characters into a string without consuming them.
	/// </summary>
	/// <typeparam name="T">The requested conversion type, which must be <see cref="string"/>.</typeparam>
	/// <returns>A string containing the locally stored characters.</returns>
	string ConvertibleTo<string>.convert<T>()
	{
		char[] result = new char[size];
		Array.Copy(store, 0, result, 0, storeSize);
		Array.Copy(buffer, 0, result, storeSize, bufferSize);
		return new string(result);
	}

	/// <summary>
	/// Expands the local store when dynamic expansion is enabled.
	/// </summary>
	/// <param name="requiredSize">The minimum required store capacity.</param>
	private void ensureStoreCapacity(int requiredSize)
	{
		if(requiredSize <= store.Length)
			return;
		if(!dynamicallyExpand)
			throw new InvalidOperationException("Not enough space in the store to write the data.");
		int newCapacity = Math.Max(store.Length, Stream.dynamicExpansionThreshold);
		while(newCapacity < requiredSize)
		{
			if(newCapacity > int.MaxValue / 2)
			{
				newCapacity = requiredSize;
				break;
			}
			newCapacity *= 2;
		}
		Array.Resize(ref store, newCapacity);
	}
	/// <summary>
	/// Throws when this stream has already been closed.
	/// </summary>
	private void ensureOpen()
	{
		if(closed)
			throw new ObjectDisposedException(nameof(StringStream));
	}
	/// <summary>
	/// Flushes and closes this stream without closing its parent streams.
	/// </summary>
	public void close()
	{
		if(closed)
			return;
		try
		{
			flush();
		}
		finally
		{
			closed = true;
		}
	}

	/// <summary>
	/// Decodes the specified UTF-8 byte range and writes the resulting characters.
	/// </summary>
	/// <param name="data">The byte array containing UTF-8 data.</param>
	/// <param name="offset">The zero-based index of the first byte to decode.</param>
	/// <param name="count">The number of bytes to decode.</param>
	public void write(byte[] data, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(data);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > data.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
		string value = Encoding.UTF8.GetString(data, offset, count);
		write(value);
	}
	/// <summary>
	/// Reads local characters encoded as UTF-8, then reads bytes directly from the optional parent input.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when no parent input remains.</returns>
	public int read(byte[] buffer, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(buffer);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > buffer.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
		if(count == 0)
			return 0;
		flush();
		if(pendingEncodedBytes is not null)
			return readPendingEncodedBytes(buffer, offset, count);
		if(readPosition >= storeSize)
		{
			if(parentInput is null)
				return -1;
			if(parentReadMode == ParentReadMode.Characters)
				throw new InvalidOperationException("Parent input cannot be read as bytes after character reads have started.");
			parentReadMode = ParentReadMode.Bytes;
			return parentInput.read(buffer, offset, count);
		}
		pendingEncodedBytes = Encoding.UTF8.GetBytes(store, readPosition, storeSize - readPosition);
		pendingEncodedCharEnd = storeSize;
		return readPendingEncodedBytes(buffer, offset, count);
	}
	/// <summary>
	/// Copies pending UTF-8 bytes into the destination and advances the corresponding character position when complete.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based destination index.</param>
	/// <param name="count">The maximum number of bytes to copy.</param>
	/// <returns>The number of bytes copied.</returns>
	private int readPendingEncodedBytes(byte[] buffer, int offset, int count)
	{
		int available = Math.Min(count, pendingEncodedBytes!.Length - pendingEncodedBytePosition);
		Array.Copy(pendingEncodedBytes, pendingEncodedBytePosition, buffer, offset, available);
		pendingEncodedBytePosition += available;
		if(pendingEncodedBytePosition == pendingEncodedBytes.Length)
		{
			readPosition = pendingEncodedCharEnd;
			pendingEncodedBytes = null;
			pendingEncodedBytePosition = 0;
		}
		return available;
	}
}

/// <summary>
/// Defines a value that can write its serialized representation to a data stream.
/// </summary>
public interface DataStreamWritable
{
	/// <summary>
	/// Writes this value to the specified data stream.
	/// </summary>
	/// <param name="stream">The stream that receives the serialized value.</param>
	void writeTo(DataStream stream);
}

/// <summary>
/// Defines a value that can read its serialized representation from a data stream.
/// </summary>
public interface DataStreamReadable
{
	/// <summary>
	/// Reads this value's serialized state from the specified data stream.
	/// </summary>
	/// <param name="stream">The stream that provides the serialized value.</param>
	void readFrom(DataStream stream);
}

/// <summary>
/// Defines a value that supports both writing to and reading from a data stream.
/// </summary>
public interface DataStreamReadableWritable: DataStreamWritable, DataStreamReadable
{
}

/// <summary>
/// Wraps optional byte input and output streams and provides the base operations for typed data serialization.
/// </summary>
public class DataStream: OutputStream, InputStream
{
	private readonly OutputStream? parentOutput;
	private readonly InputStream? parentInput;
	private bool closed;

	/// <summary>
	/// Creates a data stream over at least one parent input or output stream.
	/// </summary>
	/// <param name="parentOutput">The destination for written bytes, or <see langword="null"/> when output is unavailable.</param>
	/// <param name="parentInput">The source for read bytes, or <see langword="null"/> when input is unavailable.</param>
	/// <exception cref="ArgumentException">Neither parent stream was provided.</exception>
	public DataStream(OutputStream? parentOutput = null, InputStream? parentInput = null)
	{
		if(parentOutput is null && parentInput is null)
			throw new ArgumentException("At least one parent stream must be provided.");

		this.parentOutput = parentOutput;
		this.parentInput = parentInput;
	}

	/// <summary>
	/// Gets whether this data stream has been closed.
	/// </summary>
	public bool isClosed
		=> closed;

	/// <summary>
	/// Writes the specified range of bytes to the parent output stream.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	/// <exception cref="InvalidOperationException">This data stream has no output stream.</exception>
	public void write(byte[] data, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(data);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > data.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
		if(parentOutput is null)
			throw new InvalidOperationException("This data stream has no output stream.");

		parentOutput.write(data, offset, count);
	}

	/// <summary>
	/// Flushes the parent output stream when one is configured.
	/// </summary>
	public void flush()
	{
		ensureOpen();
		parentOutput?.flush();
	}

	/// <summary>
	/// Reads bytes from the parent input stream.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when the parent input reaches its end.</returns>
	/// <exception cref="InvalidOperationException">This data stream has no input stream.</exception>
	public int read(byte[] buffer, int offset, int count)
	{
		ensureOpen();
		ArgumentNullException.ThrowIfNull(buffer);
		ArgumentOutOfRangeException.ThrowIfNegative(offset);
		ArgumentOutOfRangeException.ThrowIfNegative(count);
		if(offset > buffer.Length - count)
			throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
		if(parentInput is null)
			throw new InvalidOperationException("This data stream has no input stream.");

		return parentInput.read(buffer, offset, count);
	}

	/// <summary>
	/// Flushes output and closes this wrapper without closing its parent streams.
	/// </summary>
	public void close()
	{
		if(closed)
			return;
		try
		{
			parentOutput?.flush();
		}
		finally
		{
			closed = true;
		}
	}

	/// <summary>
	/// Throws when this wrapper has already been closed.
	/// </summary>
	private void ensureOpen()
	{
		if(closed)
			throw new ObjectDisposedException(nameof(DataStream));
	}
}

/// <summary>
/// Provides typed serialization and deserialization operations for <see cref="DataStream"/>.
/// </summary>
public static class DataStreamExtensions
{
	extension(DataStream instance)
	{
		/// <summary>
		/// Serializes a supported value or delegates to its custom writable implementation.
		/// </summary>
		/// <typeparam name="T">The type of value to serialize.</typeparam>
		/// <param name="value">The value to serialize.</param>
		public void write<T>(T value)
		{
			if(value is DataStreamWritable writable)
			{
				writable.writeTo(instance);
				return;
			}

			switch(value)
			{
				case bool typedValue: instance.writeBoolean(typedValue); return;
				case byte typedValue: instance.writeByte(typedValue); return;
				case sbyte typedValue: instance.writeSByte(typedValue); return;
				case char typedValue: instance.writeChar(typedValue); return;
				case short typedValue: instance.writeInt16(typedValue); return;
				case ushort typedValue: instance.writeUInt16(typedValue); return;
				case int typedValue: instance.writeInt32(typedValue); return;
				case uint typedValue: instance.writeUInt32(typedValue); return;
				case long typedValue: instance.writeInt64(typedValue); return;
				case ulong typedValue: instance.writeUInt64(typedValue); return;
				case float typedValue: instance.writeSingle(typedValue); return;
				case double typedValue: instance.writeDouble(typedValue); return;
				case decimal typedValue: instance.writeDecimal(typedValue); return;
				case DateTime typedValue: instance.writeDateTime(typedValue); return;
				case string typedValue: instance.writeString(typedValue); return;
				case null: throw new ArgumentNullException(nameof(value));
				default:
					throw new NotSupportedException($"Values of type {typeof(T)} are not supported by DataStream.");
			}
		}

		/// <summary>
		/// Deserializes a supported value or creates and populates its custom readable implementation.
		/// </summary>
		/// <typeparam name="T">The type of value to deserialize.</typeparam>
		/// <returns>The deserialized value.</returns>
		public T read<T>()
		{
			Type valueType = typeof(T);
			if(typeof(DataStreamReadable).IsAssignableFrom(valueType))
			{
				if(valueType.IsAbstract || valueType.IsInterface || (!valueType.IsValueType && valueType.GetConstructor(Type.EmptyTypes) is null))
					throw new InvalidOperationException($"Readable type {valueType} must be concrete and have a parameterless constructor.");

				if(Activator.CreateInstance(valueType) is not DataStreamReadable readable)
					throw new InvalidOperationException($"Could not create readable type {valueType}.");

				readable.readFrom(instance);
				return (T)readable;
			}

			object value = valueType == typeof(bool) ? instance.readBoolean()
				: valueType == typeof(byte) ? instance.readByte()
				: valueType == typeof(sbyte) ? instance.readSByte()
				: valueType == typeof(char) ? instance.readChar()
				: valueType == typeof(short) ? instance.readInt16()
				: valueType == typeof(ushort) ? instance.readUInt16()
				: valueType == typeof(int) ? instance.readInt32()
				: valueType == typeof(uint) ? instance.readUInt32()
				: valueType == typeof(long) ? instance.readInt64()
				: valueType == typeof(ulong) ? instance.readUInt64()
				: valueType == typeof(float) ? instance.readSingle()
				: valueType == typeof(double) ? instance.readDouble()
				: valueType == typeof(decimal) ? instance.readDecimal()
				: valueType == typeof(DateTime) ? instance.readDateTime()
				: valueType == typeof(string) ? instance.readString()
				: throw new NotSupportedException($"Values of type {valueType} are not supported by DataStream.");
			return (T)value;
		}

		/// <summary>Writes a Boolean as one byte, using zero for false and one for true.</summary>
		/// <param name="value">The Boolean value to write.</param>
		public void writeBoolean(bool value) => instance.writeByte(value ? (byte)1 : (byte)0);
		/// <summary>Reads a Boolean encoded as a single byte.</summary>
		/// <returns><see langword="false"/> when the byte is zero; otherwise, <see langword="true"/>.</returns>
		public bool readBoolean() => instance.readByte() != 0;
		/// <summary>Writes one byte.</summary>
		/// <param name="value">The byte to write.</param>
		public void writeByte(byte value) => instance.write([value], 0, 1);
		/// <summary>Reads one byte.</summary>
		/// <returns>The byte read.</returns>
		public byte readByte() => readExactly(instance, 1)[0];
		/// <summary>Writes a signed byte using its two's-complement byte representation.</summary>
		/// <param name="value">The signed byte to write.</param>
		public void writeSByte(sbyte value) => instance.writeByte(unchecked((byte)value));
		/// <summary>Reads a signed byte.</summary>
		/// <returns>The signed byte read.</returns>
		public sbyte readSByte() => unchecked((sbyte)instance.readByte());
		/// <summary>Writes a character as a little-endian 16-bit code unit.</summary>
		/// <param name="value">The character to write.</param>
		public void writeChar(char value) => instance.writeUInt16(value);
		/// <summary>Reads a character from a little-endian 16-bit code unit.</summary>
		/// <returns>The character read.</returns>
		public char readChar() => (char)instance.readUInt16();

		/// <summary>Writes a signed 16-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeInt16(short value)
		{
			byte[] bytes = new byte[sizeof(short)];
			BinaryPrimitives.WriteInt16LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads a signed 16-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public short readInt16() => BinaryPrimitives.ReadInt16LittleEndian(readExactly(instance, sizeof(short)));
		/// <summary>Writes an unsigned 16-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeUInt16(ushort value)
		{
			byte[] bytes = new byte[sizeof(ushort)];
			BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads an unsigned 16-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public ushort readUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(readExactly(instance, sizeof(ushort)));
		/// <summary>Writes a signed 32-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeInt32(int value)
		{
			byte[] bytes = new byte[sizeof(int)];
			BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads a signed 32-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public int readInt32() => BinaryPrimitives.ReadInt32LittleEndian(readExactly(instance, sizeof(int)));
		/// <summary>Writes a signed integer using the 32-bit format.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeInt(int value) => instance.writeInt32(value);
		/// <summary>Reads a signed integer using the 32-bit format.</summary>
		/// <returns>The integer read.</returns>
		public int readInt() => instance.readInt32();
		/// <summary>Writes an unsigned 32-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeUInt32(uint value)
		{
			byte[] bytes = new byte[sizeof(uint)];
			BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads an unsigned 32-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public uint readUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(readExactly(instance, sizeof(uint)));
		/// <summary>Writes a signed 64-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeInt64(long value)
		{
			byte[] bytes = new byte[sizeof(long)];
			BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads a signed 64-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public long readInt64() => BinaryPrimitives.ReadInt64LittleEndian(readExactly(instance, sizeof(long)));
		/// <summary>Writes a signed integer using the 64-bit format.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeLong(long value) => instance.writeInt64(value);
		/// <summary>Reads a signed integer using the 64-bit format.</summary>
		/// <returns>The integer read.</returns>
		public long readLong() => instance.readInt64();
		/// <summary>Writes an unsigned 64-bit integer in little-endian byte order.</summary>
		/// <param name="value">The integer to write.</param>
		public void writeUInt64(ulong value)
		{
			byte[] bytes = new byte[sizeof(ulong)];
			BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
			instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads an unsigned 64-bit integer in little-endian byte order.</summary>
		/// <returns>The integer read.</returns>
		public ulong readUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(readExactly(instance, sizeof(ulong)));
		/// <summary>Writes a single-precision floating-point number using its IEEE 754 bit representation.</summary>
		/// <param name="value">The value to write.</param>
		public void writeSingle(float value) => instance.writeInt32(BitConverter.SingleToInt32Bits(value));
		/// <summary>Reads a single-precision floating-point number from its IEEE 754 bit representation.</summary>
		/// <returns>The value read.</returns>
		public float readSingle() => BitConverter.Int32BitsToSingle(instance.readInt32());
		/// <summary>Writes a double-precision floating-point number using its IEEE 754 bit representation.</summary>
		/// <param name="value">The value to write.</param>
		public void writeDouble(double value) => instance.writeInt64(BitConverter.DoubleToInt64Bits(value));
		/// <summary>Reads a double-precision floating-point number from its IEEE 754 bit representation.</summary>
		/// <returns>The value read.</returns>
		public double readDouble() => BitConverter.Int64BitsToDouble(instance.readInt64());
		/// <summary>Writes a decimal value as four 32-bit integer components.</summary>
		/// <param name="value">The value to write.</param>
		public void writeDecimal(decimal value)
		{
			foreach(int part in decimal.GetBits(value))
				instance.writeInt32(part);
		}
		/// <summary>Reads a decimal value from four 32-bit integer components.</summary>
		/// <returns>The decimal value read.</returns>
		public decimal readDecimal() => new([
			instance.readInt32(),
			instance.readInt32(),
			instance.readInt32(),
			instance.readInt32()
		]);
		/// <summary>Writes a date and time using its binary representation.</summary>
		/// <param name="value">The date and time to write.</param>
		public void writeDateTime(DateTime value) => instance.writeInt64(value.ToBinary());
		/// <summary>Reads a date and time from its binary representation.</summary>
		/// <returns>The date and time read.</returns>
		public DateTime readDateTime() => DateTime.FromBinary(instance.readInt64());
		/// <summary>Writes a UTF-8 string prefixed by its byte length as a 32-bit integer.</summary>
		/// <param name="value">The string to write.</param>
		public void writeString(string value)
		{
			ArgumentNullException.ThrowIfNull(value);
			byte[] bytes = Encoding.UTF8.GetBytes(value);
			instance.writeInt32(bytes.Length);
			if(bytes.Length > 0)
				instance.write(bytes, 0, bytes.Length);
		}
		/// <summary>Reads a length-prefixed UTF-8 string.</summary>
		/// <returns>The decoded string.</returns>
		public string readString()
		{
			int length = instance.readInt32();
			if(length < 0)
				throw new InvalidDataException("String length cannot be negative.");
			return new UTF8Encoding(false, true).GetString(readExactly(instance, length));
		}
	}

	/// <summary>
	/// Reads the requested number of bytes or throws when the input ends prematurely.
	/// </summary>
	/// <param name="stream">The data stream to read from.</param>
	/// <param name="count">The number of bytes to read.</param>
	/// <returns>An array containing exactly the requested bytes.</returns>
	private static byte[] readExactly(DataStream stream, int count)
	{
		byte[] bytes = new byte[count];
		int totalRead = 0;
		while(totalRead < count)
		{
			int amountRead = stream.read(bytes, totalRead, count - totalRead);
			if(amountRead <= 0)
				throw new EndOfStreamException("The input stream ended before all data could be read.");
			totalRead += amountRead;
		}
		return bytes;
	}
}

/// <summary>
/// Defines a byte stream associated with a filesystem entry.
/// </summary>
public interface EntryStream: OutputStream, InputStream
{
    /// <summary>
    /// Gets the filesystem entry associated with this stream.
    /// </summary>
    Entry entry { get; }
}

/// <summary>
/// Reads and writes the contents of a filesystem file.
/// </summary>
public sealed class FileStream: EntryStream
{
    private readonly SystemFileStream stream;
    private bool closed;

    /// <summary>
    /// Opens the file represented by the specified entry.
    /// </summary>
    /// <param name="entry">The entry identifying the file.</param>
    /// <param name="mode">The file creation and opening behavior.</param>
    /// <param name="access">The permitted read and write operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    /// <exception cref="ArgumentException">The entry already refers to a directory.</exception>
    public FileStream(Entry entry, FileMode mode = FileMode.OpenOrCreate, FileAccess access = FileAccess.ReadWrite, FileShare share = FileShare.None)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if(entry.isADirectory)
            throw new ArgumentException("A file stream cannot be opened for a directory.", nameof(entry));
        this.entry = entry;
        stream = new SystemFileStream(entry.path, mode, access, share);
    }

    /// <summary>
    /// Opens the file at the specified path.
    /// </summary>
    /// <param name="path">The path identifying the file.</param>
    /// <param name="mode">The file creation and opening behavior.</param>
    /// <param name="access">The permitted read and write operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    public FileStream(string path, FileMode mode = FileMode.OpenOrCreate, FileAccess access = FileAccess.ReadWrite, FileShare share = FileShare.None)
        : this(new Entry(path), mode, access, share) { }

    /// <inheritdoc />
    public Entry entry { get; }

    /// <inheritdoc />
    public bool isClosed
        => closed;

    /// <inheritdoc />
    public void write(byte[] data, int offset, int count)
    {
        ensureOpen();
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(offset > data.Length - count)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
        if(!stream.CanWrite)
            throw new NotSupportedException("The file stream does not support writing.");
        stream.Write(data, offset, count);
    }

    /// <inheritdoc />
    public void flush()
    {
        ensureOpen();
        stream.Flush();
    }

    /// <inheritdoc />
    public int read(byte[] buffer, int offset, int count)
    {
        ensureOpen();
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
        if(count == 0)
            return 0;
        if(!stream.CanRead)
            throw new NotSupportedException("The file stream does not support reading.");
        int bytesRead = stream.Read(buffer, offset, count);
        return bytesRead == 0 ? -1 : bytesRead;
    }

    /// <inheritdoc />
    public void close()
    {
        if(closed)
            return;
        try
        {
            stream.Dispose();
        }
        finally
        {
            closed = true;
        }
    }

    private void ensureOpen()
    {
        if(closed)
            throw new ObjectDisposedException(nameof(FileStream));
    }
}

/// <summary>
/// Reads a snapshot of a directory's immediate child paths as UTF-8 lines.
/// </summary>
public sealed class DirectoryStream: EntryStream
{
    private readonly byte[] contents;
    private int readPosition;
    private bool closed;

    /// <summary>
    /// Creates a read-only stream over the immediate child paths of a directory.
    /// </summary>
    /// <param name="entry">The directory to enumerate.</param>
    /// <exception cref="DirectoryNotFoundException">The entry does not resolve to a directory.</exception>
    public DirectoryStream(Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if(!entry.isADirectory)
            throw new DirectoryNotFoundException($"The entry '{entry.path}' does not refer to a directory.");
        this.entry = entry;
        contents = Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, entry.childEntries!.Select(child => child.path)));
    }

    /// <summary>
    /// Creates a read-only stream over the immediate child paths of a directory.
    /// </summary>
    /// <param name="path">The path of the directory to enumerate.</param>
    public DirectoryStream(string path) : this(new Entry(path)) { }

    /// <inheritdoc />
    public Entry entry { get; }

    /// <inheritdoc />
    public bool isClosed
        => closed;

    /// <summary>
    /// Directory listings are read-only; attempting to write throws <see cref="NotSupportedException"/>.
    /// </summary>
    /// <param name="data">The byte array containing the data.</param>
    /// <param name="offset">The zero-based index of the first byte to write.</param>
    /// <param name="count">The number of bytes to write.</param>
    public void write(byte[] data, int offset, int count)
    {
        ensureOpen();
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(offset > data.Length - count)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
        throw new NotSupportedException("Directory streams are read-only.");
    }

    /// <inheritdoc />
    public void flush()
    {
        ensureOpen();
    }

    /// <inheritdoc />
    public int read(byte[] buffer, int offset, int count)
    {
        ensureOpen();
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if(offset > buffer.Length - count)
            throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
        if(count == 0)
            return 0;
        if(readPosition >= contents.Length)
            return -1;
        int bytesRead = Math.Min(count, contents.Length - readPosition);
        Array.Copy(contents, readPosition, buffer, offset, bytesRead);
        readPosition += bytesRead;
        return bytesRead;
    }

    /// <inheritdoc />
    public void close()
    {
        closed = true;
    }

    private void ensureOpen()
    {
        if(closed)
            throw new ObjectDisposedException(nameof(DirectoryStream));
    }
}
