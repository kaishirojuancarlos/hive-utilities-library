namespace hive.io;

using hive.data;
using hive.execution;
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
		SequentialExecutions.associateWith(this, parentOutput, parentInput);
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
		=> SequentialExecutions.execute(this, () => closed);
	/// <summary>
	/// Gets the number of bytes currently stored locally, including buffered bytes.
	/// </summary>
	public int size
		=> SequentialExecutions.execute(this, () => storeSize + bufferSize);

	/// <summary>
	/// Writes bytes to the local store and then forwards them to the optional parent output.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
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
		});
	}
	/// <summary>
	/// Moves buffered bytes into the local store and flushes the optional parent output.
	/// </summary>
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			flushLocal();
			parentOutput?.flush();
		});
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
		return SequentialExecutions.execute(this, () =>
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
		});
	}

	/// <summary>
	/// Copies the locally stored bytes into a new array without consuming them.
	/// </summary>
	/// <typeparam name="T">The requested conversion type, which must be a byte array.</typeparam>
	/// <returns>A copy of the locally stored bytes.</returns>
	byte[] ConvertibleTo<byte[]>.convert<T>()
	{
		return SequentialExecutions.execute(this, () =>
		{
			byte[] result = new byte[storeSize + bufferSize];
			Array.Copy(store, 0, result, 0, storeSize);
			Array.Copy(buffer, 0, result, storeSize, bufferSize);
			return result;
		});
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
		SequentialExecutions.execute(this, () =>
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
		});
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
		SequentialExecutions.associateWith(this, parentOutput, parentInput);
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
		=> SequentialExecutions.execute(this, () => closed);
	/// <summary>
	/// Gets the number of characters currently stored locally, including buffered characters.
	/// </summary>
	public int size
		=> SequentialExecutions.execute(this, () => storeSize + bufferSize);

	/// <summary>
	/// Writes a string to the local store and then forwards its UTF-8 representation to the optional parent output.
	/// </summary>
	/// <param name="data">The string to write.</param>
	public void write(string data)
	{
		SequentialExecutions.execute(this, () =>
		{
			ArgumentNullException.ThrowIfNull(data);
			write(data.asCharArray, 0, data.Length);
		});
	}
	/// <summary>
	/// Writes a character range to the local store and then forwards its UTF-8 representation to the optional parent output.
	/// </summary>
	/// <param name="data">The character array containing the data.</param>
	/// <param name="offset">The zero-based index of the first character to write.</param>
	/// <param name="count">The number of characters to write.</param>
	public void write(char[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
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
		});
	}
	/// <summary>
	/// Moves buffered characters into the local store and flushes the optional parent output.
	/// </summary>
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			flushLocal();
			parentOutput?.flush();
		});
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
		return SequentialExecutions.execute(this, () =>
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
		});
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
		return SequentialExecutions.execute(this, () =>
		{
			char[] result = new char[storeSize + bufferSize];
			Array.Copy(store, 0, result, 0, storeSize);
			Array.Copy(buffer, 0, result, storeSize, bufferSize);
			return new string(result);
		});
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
		SequentialExecutions.execute(this, () =>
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
		});
	}

	/// <summary>
	/// Decodes the specified UTF-8 byte range and writes the resulting characters.
	/// </summary>
	/// <param name="data">The byte array containing UTF-8 data.</param>
	/// <param name="offset">The zero-based index of the first byte to decode.</param>
	/// <param name="count">The number of bytes to decode.</param>
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(data);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > data.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
			string value = Encoding.UTF8.GetString(data, offset, count);
			write(value);
		});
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
		return SequentialExecutions.execute(this, () =>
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
		});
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
	/// Creates a data stream over a parent stream, using it for each direction it supports.
	/// </summary>
	/// <param name="parentStream">The source and/or destination for bytes.</param>
	/// <exception cref="ArgumentNullException"><paramref name="parentStream"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="parentStream"/> supports neither input nor output.</exception>
	public DataStream(Stream parentStream)
	{
		ArgumentNullException.ThrowIfNull(parentStream);
		parentOutput = parentStream as OutputStream;
		parentInput = parentStream as InputStream;
		if(parentOutput is null && parentInput is null)
			throw new ArgumentException("The parent stream must support input, output, or both.", nameof(parentStream));
		SequentialExecutions.associateWith(this, parentStream);
	}

	/// <summary>
	/// Creates a data stream over separate parent input and output streams.
	/// </summary>
	/// <param name="parentOutput">The destination for written bytes, or <see langword="null"/> when output is unavailable.</param>
	/// <param name="parentInput">The source for read bytes, or <see langword="null"/> when input is unavailable.</param>
	/// <exception cref="ArgumentException">Neither parent stream was provided.</exception>
	public DataStream(OutputStream? parentOutput, InputStream? parentInput)
	{
		if(parentOutput is null && parentInput is null)
			throw new ArgumentException("At least one parent stream must be provided.");

		this.parentOutput = parentOutput;
		this.parentInput = parentInput;
		SequentialExecutions.associateWith(this, parentOutput, parentInput);
	}

	/// <summary>
	/// Gets whether this data stream has been closed.
	/// </summary>
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed);

	/// <summary>
	/// Writes the specified range of bytes to the parent output stream.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	/// <exception cref="InvalidOperationException">This data stream has no output stream.</exception>
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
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
		});
	}

	/// <summary>
	/// Flushes the parent output stream when one is configured.
	/// </summary>
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			parentOutput?.flush();
		});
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
		return SequentialExecutions.execute(this, () =>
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
		});
	}

	/// <summary>
	/// Flushes output and closes this wrapper without closing its parent streams.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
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
		});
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
			SequentialExecutions.execute(instance, () =>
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
			});
		}

		/// <summary>
		/// Deserializes a supported value or creates and populates its custom readable implementation.
		/// </summary>
		/// <typeparam name="T">The type of value to deserialize.</typeparam>
		/// <returns>The deserialized value.</returns>
		public T read<T>()
		{
			return SequentialExecutions.execute(instance, () =>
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
			});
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
			SequentialExecutions.execute(instance, () =>
			{
				foreach(int part in decimal.GetBits(value))
					instance.writeInt32(part);
			});
		}
		/// <summary>Reads a decimal value from four 32-bit integer components.</summary>
		/// <returns>The decimal value read.</returns>
		public decimal readDecimal()
			=> SequentialExecutions.execute(instance, () => new decimal([
				instance.readInt32(),
				instance.readInt32(),
				instance.readInt32(),
				instance.readInt32()
			]));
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
			SequentialExecutions.execute(instance, () =>
			{
				ArgumentNullException.ThrowIfNull(value);
				byte[] bytes = Encoding.UTF8.GetBytes(value);
				instance.writeInt32(bytes.Length);
				if(bytes.Length > 0)
					instance.write(bytes, 0, bytes.Length);
			});
		}
		/// <summary>Reads a length-prefixed UTF-8 string.</summary>
		/// <returns>The decoded string.</returns>
		public string readString()
		{
			return SequentialExecutions.execute(instance, () =>
			{
				int length = instance.readInt32();
				if(length < 0)
					throw new InvalidDataException("String length cannot be negative.");
				return new UTF8Encoding(false, true).GetString(readExactly(instance, length));
			});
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
		return SequentialExecutions.execute(stream, () =>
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
		});
	}
}

/// <summary>
/// Reads and writes text through optional parent streams using a configurable character encoding.
/// </summary>
public sealed class PrintStream: OutputStream, InputStream
{
	private readonly OutputStream? parentOutput;
	private readonly InputStream? parentInput;
	private bool closed;

	/// <summary>
	/// Creates a print stream over a parent stream, using it for each direction it supports.
	/// </summary>
	/// <param name="parentStream">The source and/or destination for encoded text.</param>
	/// <param name="defaultEncoding">The encoding used when a text operation does not specify one; defaults to UTF-8.</param>
	/// <exception cref="ArgumentNullException"><paramref name="parentStream"/> is <see langword="null"/>.</exception>
	/// <exception cref="ArgumentException"><paramref name="parentStream"/> supports neither input nor output.</exception>
	public PrintStream(Stream parentStream, Encoding? defaultEncoding = null)
	{
		ArgumentNullException.ThrowIfNull(parentStream);
		parentOutput = parentStream as OutputStream;
		parentInput = parentStream as InputStream;
		if(parentOutput is null && parentInput is null)
			throw new ArgumentException("The parent stream must support input, output, or both.", nameof(parentStream));
		SequentialExecutions.associateWith(this, parentStream);

		this.defaultEncoding = defaultEncoding ?? Encoding.UTF8;
	}

	/// <summary>
	/// Creates a print stream over separate parent input and output streams.
	/// </summary>
	/// <param name="parentOutput">The destination for encoded text, or <see langword="null"/> when output is unavailable.</param>
	/// <param name="parentInput">The source of encoded text, or <see langword="null"/> when input is unavailable.</param>
	/// <param name="defaultEncoding">The encoding used when a text operation does not specify one; defaults to UTF-8.</param>
	/// <exception cref="ArgumentException">Neither parent stream was provided.</exception>
	public PrintStream(OutputStream? parentOutput, InputStream? parentInput, Encoding? defaultEncoding = null)
	{
		if(parentOutput is null && parentInput is null)
			throw new ArgumentException("At least one parent stream must be provided.");

		this.parentOutput = parentOutput;
		this.parentInput = parentInput;
		SequentialExecutions.associateWith(this, parentOutput, parentInput);
		this.defaultEncoding = defaultEncoding ?? Encoding.UTF8;
	}

	/// <summary>
	/// Gets the encoding used when a text operation does not specify another encoding.
	/// </summary>
	public Encoding defaultEncoding { get; }

	/// <summary>
	/// Gets whether this print stream has been closed.
	/// </summary>
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed);

	/// <summary>
	/// Encodes and writes text using the specified encoding or the default encoding.
	/// </summary>
	/// <param name="data">The text to write.</param>
	/// <param name="encoding">The encoding to use, or <see langword="null"/> to use <see cref="defaultEncoding"/>.</param>
	/// <exception cref="InvalidOperationException">This print stream has no output stream.</exception>
	public void print(string data, Encoding? encoding = null)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(data);
			if(parentOutput is null)
				throw new InvalidOperationException("This print stream has no output stream.");

			byte[] bytes = (encoding ?? defaultEncoding).GetBytes(data);
			parentOutput.write(bytes, 0, bytes.Length);
		});
	}
	/// <summary>
	/// Encodes and writes text followed by the platform newline using the specified encoding or the default encoding.
	/// </summary>
	/// <param name="data">The text to write before the newline.</param>
	/// <param name="encoding">The encoding to use, or <see langword="null"/> to use <see cref="defaultEncoding"/>.</param>
	/// <exception cref="InvalidOperationException">This print stream has no output stream.</exception>
	public void printIn(string data, Encoding? encoding = null)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(data);
			if(parentOutput is null)
				throw new InvalidOperationException("This print stream has no output stream.");

			byte[] bytes = (encoding ?? defaultEncoding).GetBytes(data + Environment.NewLine);
			parentOutput.write(bytes, 0, bytes.Length);
		});
	}

	/// <summary>
	/// Writes bytes interpreted as text in the default encoding, re-encoding them before forwarding.
	/// </summary>
	/// <param name="data">The encoded text bytes to write.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	/// <exception cref="InvalidOperationException">This print stream has no output stream.</exception>
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(data);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > data.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
			if(parentOutput is null)
				throw new InvalidOperationException("This print stream has no output stream.");

			print(defaultEncoding.GetString(data, offset, count));
		});
	}

	/// <summary>
	/// Flushes the parent output stream when one is configured.
	/// </summary>
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			parentOutput?.flush();
		});
	}

	/// <summary>
	/// Reads bytes from the parent input stream.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when the parent input reaches its end.</returns>
	/// <exception cref="InvalidOperationException">This print stream has no input stream.</exception>
	public int read(byte[] buffer, int offset, int count)
	{
		return SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(buffer);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > buffer.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
			if(parentInput is null)
				throw new InvalidOperationException("This print stream has no input stream.");

			return parentInput.read(buffer, offset, count);
		});
	}

	/// <summary>
	/// Reads all remaining text from the parent input stream using the specified encoding or the default encoding.
	/// </summary>
	/// <param name="encoding">The encoding to use, or <see langword="null"/> to use <see cref="defaultEncoding"/>.</param>
	/// <returns>The decoded text.</returns>
	/// <exception cref="InvalidOperationException">This print stream has no input stream.</exception>
	public string readFormatted(Encoding? encoding = null)
	{
		return SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			if(parentInput is null)
				throw new InvalidOperationException("This print stream has no input stream.");

			using MemoryStream contents = new();
			byte[] buffer = new byte[8192];
			while(true)
			{
				int bytesRead = parentInput.read(buffer, 0, buffer.Length);
				if(bytesRead < 0)
					break;
				if(bytesRead == 0)
					break;
				contents.Write(buffer, 0, bytesRead);
			}

			return (encoding ?? defaultEncoding).GetString(contents.ToArray());
		});
	}

	/// <summary>
	/// Flushes output and closes this wrapper without closing its parent streams.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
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
		});
	}

	private void ensureOpen()
	{
		if(closed)
			throw new ObjectDisposedException(nameof(PrintStream));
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
/// Specifies entry creation behavior and the operations permitted on file and directory streams.
/// </summary>
[Flags]
public enum EntryAccessMode
{
    /// <summary>No operation or access is permitted.</summary>
    None = 0,
    /// <summary>Open an existing entry.</summary>
    Open = 1,
    /// <summary>Create an entry if missing and truncate an existing file immediately when opened.</summary>
    Create = 2,
    /// <summary>Append writes at the end of the file without adding a newline; creates the file if missing.</summary>
    Append = 4,
    /// <summary>Permit reading the entry.</summary>
    Read = 8,
    /// <summary>Permit writing the entry.</summary>
    Write = 16,
    /// <summary>Create a file only if missing. With <see cref="Open"/>, an existing file is preserved until the first non-empty write.</summary>
    CreateNew = 32,
    /// <summary>Append at the end, prefixing the first non-empty write with a newline when the file is non-empty.</summary>
    AppendWithNewline = 64,
    /// <summary>Append at the end and place a newline in a non-empty file immediately when the stream is opened.</summary>
    AppendWithPriorNewline = 128,
    /// <summary>Open or create without truncating, but start writing at position zero and preserve unwritten trailing data.</summary>
    AppendPositionReset = 256,
    /// <summary>Open or create and permit reading; existing files are truncated when the stream opens.</summary>
    Default = Open | Create | Read
}

/// <summary>
/// Specifies which operations other file handles may perform while a file stream is open.
/// </summary>
[Flags]
public enum FileShareMode
{
    /// <summary>Do not share the file with other handles.</summary>
    None = 0,
    /// <summary>Allow other handles to read the file.</summary>
    Read = 1,
    /// <summary>Allow other handles to write to the file.</summary>
    Write = 2,
    /// <summary>Allow other handles to delete or rename the file.</summary>
    Delete = 4,
    /// <summary>Allow the handle to be inherited by child processes.</summary>
    Inheritable = 8
}

/// <summary>
/// Reads and writes the contents of a filesystem file.
/// </summary>
public sealed class FileStream: EntryStream, DirectionalSeekableStream
{
    private readonly SystemFileStream stream;
    private readonly EntryAccessMode accessMode;
    private long inputPosition;
    private long outputPosition;
    private bool appendWithNewlineHandled;
    private bool truncateOnFirstWrite;
    private bool closed;

    /// <summary>
    /// Opens the file represented by the specified entry using the requested access mode.
    /// </summary>
    /// <param name="entry">The entry identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    /// <exception cref="ArgumentException">The entry already refers to a directory.</exception>
    public FileStream(Entry entry, EntryAccessMode accessMode = EntryAccessMode.Default, FileShareMode share = FileShareMode.None)
        : this(entry, accessMode, share, Stream.defaultBufferSize) { }

    /// <summary>
    /// Opens the file represented by the specified entry with a custom buffer size and default access mode.
    /// </summary>
    /// <param name="entry">The entry identifying the file.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    /// <exception cref="ArgumentException">The entry already refers to a directory.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
    public FileStream(Entry entry, int bufferSize)
        : this(entry, EntryAccessMode.Default, FileShareMode.None, bufferSize) { }

    /// <summary>
    /// Opens the file represented by the specified entry with a custom buffer size and access mode.
    /// </summary>
    /// <param name="entry">The entry identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    public FileStream(Entry entry, EntryAccessMode accessMode, int bufferSize)
        : this(entry, accessMode, FileShareMode.None, bufferSize) { }

    /// <summary>
    /// Opens the file represented by the specified entry with a custom buffer size, access mode, and sharing settings.
    /// </summary>
    /// <param name="entry">The entry identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    public FileStream(Entry entry, EntryAccessMode accessMode, FileShareMode share, int bufferSize)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        if(entry.isADirectory)
            throw new ArgumentException("A file stream cannot be opened for a directory.", nameof(entry));
        this.entry = entry;
        this.accessMode = accessMode;
        stream = openFile(entry.path, accessMode, share, bufferSize);
        inputPosition = 0;
        bool append = (accessMode & (EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline)) != 0;
        outputPosition = append ? stream.Length : 0;
        truncateOnFirstWrite = (accessMode & (EntryAccessMode.Open | EntryAccessMode.CreateNew))
            == (EntryAccessMode.Open | EntryAccessMode.CreateNew);
        if((accessMode & EntryAccessMode.AppendWithPriorNewline) != 0)
        {
            appendWithNewlineHandled = true;
            if(stream.Length > 0)
            {
                stream.Position = stream.Length;
                byte[] newline = Encoding.UTF8.GetBytes(Environment.NewLine);
                stream.Write(newline, 0, newline.Length);
                stream.Flush();
                outputPosition = stream.Position;
            }
        }
    }

    /// <summary>
    /// Opens the file at the specified path with the default access mode and a custom buffer size.
    /// </summary>
    /// <param name="path">The path identifying the file.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    public FileStream(string path, int bufferSize)
        : this(new Entry(path), bufferSize) { }

    /// <summary>
    /// Opens the file at the specified path using the requested access mode.
    /// </summary>
    /// <param name="path">The path identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    public FileStream(string path, EntryAccessMode accessMode = EntryAccessMode.Default, FileShareMode share = FileShareMode.None)
        : this(new Entry(path), accessMode, share) { }

    /// <summary>
    /// Opens the file at the specified path with a custom buffer size and access mode.
    /// </summary>
    /// <param name="path">The path identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    public FileStream(string path, EntryAccessMode accessMode, int bufferSize)
        : this(new Entry(path), accessMode, bufferSize) { }

    /// <summary>
    /// Opens the file at the specified path with a custom buffer size, access mode, and sharing settings.
    /// </summary>
    /// <param name="path">The path identifying the file.</param>
    /// <param name="accessMode">The file creation behavior and permitted operations.</param>
    /// <param name="share">The sharing permissions for other file handles.</param>
    /// <param name="bufferSize">The size, in bytes, of the file stream's buffer.</param>
    public FileStream(string path, EntryAccessMode accessMode, FileShareMode share, int bufferSize)
        : this(new Entry(path), accessMode, share, bufferSize) { }

    /// <inheritdoc />
    public Entry entry { get; }

    /// <summary>
    /// Gets or sets the output byte position in the file. Setting it resets both input and output positions.
    /// </summary>
    public long position
    {
        get
        {
            return SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                return outputPosition;
            });
        }
        set
        {
            SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                stream.Flush();
                inputPosition = value;
                outputPosition = value;
            });
        }
    }

    /// <summary>
    /// Gets or sets the next byte position used by reads.
    /// </summary>
    public long readPosition
    {
        get
        {
            return SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                return inputPosition;
            });
        }
        set
        {
            SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                inputPosition = value;
            });
        }
    }

    /// <summary>
    /// Gets or sets the next byte position used by writes.
    /// </summary>
    public long writePosition
    {
        get
        {
            return SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                return outputPosition;
            });
        }
        set
        {
            SequentialExecutions.execute(this, () =>
            {
                ensureOpen();
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                outputPosition = value;
            });
        }
    }

    /// <inheritdoc />
    public bool isClosed
        => SequentialExecutions.execute(this, () => closed);

    /// <inheritdoc />
    public void write(byte[] data, int offset, int count)
    {
        SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            ArgumentNullException.ThrowIfNull(data);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if(offset > data.Length - count)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
            if((accessMode & (EntryAccessMode.Write | EntryAccessMode.Create | EntryAccessMode.CreateNew | EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.AppendPositionReset)) == 0 || !stream.CanWrite)
                throw new NotSupportedException("The file stream does not support writing.");
            bool append = (accessMode & (EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline)) != 0;
            if(count > 0 && truncateOnFirstWrite)
            {
                stream.SetLength(0);
                inputPosition = 0;
                outputPosition = 0;
                truncateOnFirstWrite = false;
            }
            if(append)
                stream.Position = stream.Length;
            else
                stream.Position = outputPosition;
            if(count > 0 && !appendWithNewlineHandled && (accessMode & EntryAccessMode.AppendWithNewline) != 0)
            {
                if(stream.Length > 0)
                {
                    byte[] newline = Encoding.UTF8.GetBytes(Environment.NewLine);
                    stream.Write(newline, 0, newline.Length);
                }
                appendWithNewlineHandled = true;
            }
            stream.Write(data, offset, count);
            outputPosition = stream.Position;
        });
    }

    /// <inheritdoc />
    public void flush()
    {
        SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            stream.Flush();
        });
    }

    /// <inheritdoc />
    public int read(byte[] buffer, int offset, int count)
    {
        return SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if(offset > buffer.Length - count)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the buffer array.");
            if(count == 0)
                return 0;
            if((accessMode & EntryAccessMode.Read) == 0 || !stream.CanRead)
                throw new NotSupportedException("The file stream does not support reading.");
            stream.Flush();
            stream.Position = inputPosition;
            int bytesRead = stream.Read(buffer, offset, count);
            inputPosition = stream.Position;
            return bytesRead == 0 ? -1 : bytesRead;
        });
    }

    /// <inheritdoc />
    public void close()
    {
        SequentialExecutions.execute(this, () =>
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
        });
    }

    private void ensureOpen()
    {
        if(closed)
            throw new ObjectDisposedException(nameof(FileStream));
    }

    private static SystemFileStream openFile(string path, EntryAccessMode accessMode, FileShareMode share, int bufferSize)
    {
        const EntryAccessMode validAccessModes = EntryAccessMode.Open | EntryAccessMode.Create | EntryAccessMode.Append | EntryAccessMode.Read | EntryAccessMode.Write | EntryAccessMode.CreateNew | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.AppendPositionReset;
        const FileShareMode validShareModes = FileShareMode.Read | FileShareMode.Write | FileShareMode.Delete | FileShareMode.Inheritable;
        if((accessMode & ~validAccessModes) != 0)
            throw new ArgumentOutOfRangeException(nameof(accessMode), accessMode, "The file access mode contains unsupported flags.");
        if((share & ~validShareModes) != 0)
            throw new ArgumentOutOfRangeException(nameof(share), share, "The file sharing mode contains unsupported flags.");

        bool open = (accessMode & EntryAccessMode.Open) != 0;
        bool create = (accessMode & EntryAccessMode.Create) != 0;
        bool createNew = (accessMode & EntryAccessMode.CreateNew) != 0;
        bool append = (accessMode & (EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline)) != 0;
        bool appendPositionReset = (accessMode & EntryAccessMode.AppendPositionReset) != 0;
        bool canRead = (accessMode & EntryAccessMode.Read) != 0;
        bool canWrite = (accessMode & (EntryAccessMode.Write | EntryAccessMode.Create | EntryAccessMode.CreateNew | EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.AppendPositionReset)) != 0;
        int appendModeCount = ((accessMode & EntryAccessMode.Append) != 0 ? 1 : 0)
            + ((accessMode & EntryAccessMode.AppendWithNewline) != 0 ? 1 : 0)
            + ((accessMode & EntryAccessMode.AppendWithPriorNewline) != 0 ? 1 : 0);
        if(!open && !create && !createNew && !append && !appendPositionReset)
            throw new ArgumentException("A file access mode must include Open, Create, CreateNew, or an append mode.", nameof(accessMode));
        if(!canRead && !canWrite)
            throw new ArgumentException("A file access mode must include Read or permit writing.", nameof(accessMode));
        if(create && createNew)
            throw new ArgumentException("Create and CreateNew cannot be combined.", nameof(accessMode));
        if(appendModeCount > 1 || (append && appendPositionReset))
            throw new ArgumentException("Choose only one append mode.", nameof(accessMode));
        if((append || appendPositionReset) && (create || createNew))
            throw new ArgumentException("Append modes cannot be combined with Create or CreateNew.", nameof(accessMode));

        System.IO.FileMode fileMode = append || appendPositionReset
            ? System.IO.FileMode.OpenOrCreate
            : create
                ? System.IO.FileMode.Create
                : createNew
                    ? open ? System.IO.FileMode.OpenOrCreate : System.IO.FileMode.CreateNew
                    : System.IO.FileMode.Open;
        System.IO.FileAccess fileAccess = canRead && canWrite
            ? System.IO.FileAccess.ReadWrite
            : canRead
                ? System.IO.FileAccess.Read
                : System.IO.FileAccess.Write;
        System.IO.FileShare fileShare = System.IO.FileShare.None;
        if((share & FileShareMode.Read) != 0)
            fileShare |= System.IO.FileShare.Read;
        if((share & FileShareMode.Write) != 0)
            fileShare |= System.IO.FileShare.Write;
        if((share & FileShareMode.Delete) != 0)
            fileShare |= System.IO.FileShare.Delete;
        if((share & FileShareMode.Inheritable) != 0)
            fileShare |= System.IO.FileShare.Inheritable;

        return new SystemFileStream(path, fileMode, fileAccess, fileShare, bufferSize);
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
        : this(entry, EntryAccessMode.Default, Stream.defaultBufferSize) { }

    /// <summary>
    /// Creates a read-only stream over the immediate child paths of a directory with a custom buffer size.
    /// </summary>
    /// <param name="entry">The directory to enumerate.</param>
    /// <param name="bufferSize">The requested buffer size, which must be positive.</param>
    /// <exception cref="DirectoryNotFoundException">The entry does not resolve to a directory.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
    public DirectoryStream(Entry entry, int bufferSize)
        : this(entry, EntryAccessMode.Default, bufferSize) { }

    /// <summary>
    /// Creates a stream over the immediate child paths of a directory using the requested access mode.
    /// </summary>
    /// <param name="entry">The directory to enumerate.</param>
    /// <param name="accessMode">The permitted entry operations.</param>
    /// <exception cref="DirectoryNotFoundException">The entry does not resolve to a directory.</exception>
    /// <exception cref="NotSupportedException">The requested access mode includes writing.</exception>
    public DirectoryStream(Entry entry, EntryAccessMode accessMode)
        : this(entry, accessMode, Stream.defaultBufferSize) { }

    /// <summary>
    /// Creates a stream over the immediate child paths of a directory using the requested access mode and buffer size.
    /// </summary>
    /// <param name="entry">The directory to enumerate.</param>
    /// <param name="accessMode">The permitted entry operations.</param>
    /// <param name="bufferSize">The requested buffer size, which must be positive.</param>
    /// <exception cref="DirectoryNotFoundException">The entry does not resolve to a directory.</exception>
    /// <exception cref="NotSupportedException">The requested access mode includes writing.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive or the access mode contains unknown flags.</exception>
    public DirectoryStream(Entry entry, EntryAccessMode accessMode, int bufferSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);
        ArgumentNullException.ThrowIfNull(entry);
        const EntryAccessMode validAccessModes = EntryAccessMode.Open | EntryAccessMode.Create | EntryAccessMode.Append | EntryAccessMode.Read | EntryAccessMode.Write | EntryAccessMode.CreateNew | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.AppendPositionReset;
        if((accessMode & ~validAccessModes) != 0)
            throw new ArgumentOutOfRangeException(nameof(accessMode), accessMode, "The entry access mode contains unsupported flags.");
        if((accessMode & (EntryAccessMode.Write | EntryAccessMode.Append | EntryAccessMode.AppendWithNewline | EntryAccessMode.AppendWithPriorNewline | EntryAccessMode.AppendPositionReset)) != 0)
            throw new NotSupportedException("Directory snapshot streams are read-only.");
        if((accessMode & EntryAccessMode.Read) == 0)
            throw new ArgumentException("An entry access mode must include Read.", nameof(accessMode));
        if(!entry.isADirectory)
            throw new DirectoryNotFoundException($"The entry '{entry.path}' does not refer to a directory.");
        this.entry = entry;
        contents = Encoding.UTF8.GetBytes(string.Join(Environment.NewLine, entry.listChildren()!.Select(child => child.path)));
    }

    /// <summary>
    /// Creates a read-only stream over the immediate child paths of a directory.
    /// </summary>
    /// <param name="path">The path of the directory to enumerate.</param>
    public DirectoryStream(string path) : this(new Entry(path)) { }

    /// <summary>
    /// Creates a read-only stream over the immediate child paths of a directory with a custom buffer size.
    /// </summary>
    /// <param name="path">The path of the directory to enumerate.</param>
    /// <param name="bufferSize">The requested buffer size, which must be positive.</param>
    /// <exception cref="DirectoryNotFoundException">The path does not resolve to a directory.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not positive.</exception>
    public DirectoryStream(string path, int bufferSize) : this(new Entry(path), bufferSize) { }

    /// <summary>
    /// Creates a stream over the immediate child paths of a directory using the requested access mode.
    /// </summary>
    /// <param name="path">The path of the directory to enumerate.</param>
    /// <param name="accessMode">The permitted entry operations.</param>
    /// <exception cref="NotSupportedException">The requested access mode includes writing.</exception>
    public DirectoryStream(string path, EntryAccessMode accessMode) : this(new Entry(path), accessMode) { }

    /// <summary>
    /// Creates a stream over the immediate child paths of a directory using the requested access mode and buffer size.
    /// </summary>
    /// <param name="path">The path of the directory to enumerate.</param>
    /// <param name="accessMode">The permitted entry operations.</param>
    /// <param name="bufferSize">The requested buffer size, which must be positive.</param>
    /// <exception cref="NotSupportedException">The requested access mode includes writing.</exception>
    public DirectoryStream(string path, EntryAccessMode accessMode, int bufferSize)
        : this(new Entry(path), accessMode, bufferSize) { }

    /// <inheritdoc />
    public Entry entry { get; }

    /// <inheritdoc />
    public bool isClosed
        => SequentialExecutions.execute(this, () => closed);

    /// <summary>
    /// Directory listings are read-only; attempting to write throws <see cref="NotSupportedException"/>.
    /// </summary>
    /// <param name="data">The byte array containing the data.</param>
    /// <param name="offset">The zero-based index of the first byte to write.</param>
    /// <param name="count">The number of bytes to write.</param>
    public void write(byte[] data, int offset, int count)
    {
        SequentialExecutions.execute(this, () =>
        {
            ensureOpen();
            ArgumentNullException.ThrowIfNull(data);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if(offset > data.Length - count)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");
            throw new NotSupportedException("Directory streams are read-only.");
        });
    }

    /// <inheritdoc />
    public void flush()
    {
        SequentialExecutions.execute(this, ensureOpen);
    }

    /// <inheritdoc />
    public int read(byte[] buffer, int offset, int count)
    {
        return SequentialExecutions.execute(this, () =>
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
        });
    }

    /// <inheritdoc />
    public void close()
    {
        SequentialExecutions.execute(this, () => closed = true);
    }

    private void ensureOpen()
    {
        if(closed)
            throw new ObjectDisposedException(nameof(DirectoryStream));
    }
}

public static class StandardStreams
{
	private static (OutputStream? output, InputStream? input) getParentStreams(Stream instance)
	{
		ArgumentNullException.ThrowIfNull(instance);
		OutputStream? output = instance as OutputStream;
		InputStream? input = instance as InputStream;
		if(output is null && input is null)
			throw new ArgumentException("The stream must support input, output, or both.", nameof(instance));
		return (output, input);
	}

	/// <summary>Wraps this stream with a local byte store and optional parent input and output.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	public static ByteStream asByteStream(this Stream instance)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new ByteStream(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with a local byte store and a custom write-buffer size.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	/// <param name="bufferSize">The write-buffer capacity in bytes.</param>
	public static ByteStream asByteStream(this Stream instance, int bufferSize)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new ByteStream(bufferSize, Stream.defaultStoreSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with a local byte store and custom buffer and store sizes.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	/// <param name="bufferSize">The write-buffer capacity in bytes.</param>
	/// <param name="storeSize">The initial local-store capacity in bytes.</param>
	public static ByteStream asByteStream(this Stream instance, int bufferSize, int storeSize)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new ByteStream(bufferSize, storeSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with a local character store and optional parent input and output.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	public static StringStream asStringStream(this Stream instance)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new StringStream(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with a local character store and a custom write-buffer size.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	/// <param name="bufferSize">The write-buffer capacity in characters.</param>
	public static StringStream asStringStream(this Stream instance, int bufferSize)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new StringStream(bufferSize, Stream.defaultStoreSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with a local character store and custom buffer and store sizes.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	/// <param name="bufferSize">The write-buffer capacity in characters.</param>
	/// <param name="storeSize">The initial local-store capacity in characters.</param>
	public static StringStream asStringStream(this Stream instance, int bufferSize, int storeSize)
	{
		(OutputStream? parentOutput, InputStream? parentInput) = getParentStreams(instance);
		return new StringStream(bufferSize, storeSize, parentOutput, parentInput);
	}

	/// <summary>Wraps this stream with typed data serialization support, detecting its input and output capabilities.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	public static DataStream asDataStream(this Stream instance)
		=> new DataStream(instance);

	/// <summary>Wraps this stream with text encoding and decoding support.</summary>
	/// <param name="instance">The input stream, output stream, or duplex stream to wrap.</param>
	/// <param name="defaultEncoding">The encoding used when text operations do not specify one; defaults to UTF-8.</param>
	public static PrintStream asPrintStream(this Stream instance, Encoding? defaultEncoding = null)
		=> new PrintStream(instance, defaultEncoding);

	/// <summary>Opens this entry as a file stream using the requested access and sharing modes.</summary>
	/// <param name="instance">The entry identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="share">The sharing permissions for other file handles.</param>
 public static FileStream asFileStream(this Entry instance, EntryAccessMode accessMode = EntryAccessMode.Default, FileShareMode share = FileShareMode.None)
        => new FileStream(instance, accessMode, share);

	/// <summary>Opens this entry as a file stream with a custom buffer size and default access mode.</summary>
	/// <param name="instance">The entry identifying the file.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this Entry instance, int bufferSize)
        => new FileStream(instance, bufferSize);

	/// <summary>Opens this entry as a file stream with a custom buffer size and access mode.</summary>
	/// <param name="instance">The entry identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this Entry instance, EntryAccessMode accessMode, int bufferSize)
        => new FileStream(instance, accessMode, bufferSize);

	/// <summary>Opens this entry as a file stream with a custom buffer size, access mode, and sharing settings.</summary>
	/// <param name="instance">The entry identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="share">The sharing permissions for other file handles.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this Entry instance, EntryAccessMode accessMode, FileShareMode share, int bufferSize)
        => new FileStream(instance, accessMode, share, bufferSize);

	/// <summary>Opens the specified path as a file stream using the requested access and sharing modes.</summary>
	/// <param name="path">The path identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="share">The sharing permissions for other file handles.</param>
    public static FileStream asFileStream(this string path, EntryAccessMode accessMode = EntryAccessMode.Default, FileShareMode share = FileShareMode.None)
        => new FileStream(path, accessMode, share);

	/// <summary>Opens the specified path as a file stream with a custom buffer size and default access mode.</summary>
	/// <param name="path">The path identifying the file.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this string path, int bufferSize)
        => new FileStream(path, bufferSize);

	/// <summary>Opens the specified path as a file stream with a custom buffer size and access mode.</summary>
	/// <param name="path">The path identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this string path, EntryAccessMode accessMode, int bufferSize)
        => new FileStream(path, accessMode, bufferSize);

	/// <summary>Opens the specified path as a file stream with a custom buffer size, access mode, and sharing settings.</summary>
	/// <param name="path">The path identifying the file.</param>
	/// <param name="accessMode">The file creation behavior and permitted operations.</param>
	/// <param name="share">The sharing permissions for other file handles.</param>
	/// <param name="bufferSize">The file stream buffer capacity in bytes.</param>
    public static FileStream asFileStream(this string path, EntryAccessMode accessMode, FileShareMode share, int bufferSize)
        => new FileStream(path, accessMode, share, bufferSize);

	/// <summary>Creates a read-only snapshot stream for this directory entry.</summary>
	/// <param name="instance">The directory entry to enumerate.</param>
	public static DirectoryStream asDirectoryStream(this Entry instance)
		=> new DirectoryStream(instance);

	/// <summary>Creates a snapshot stream for this directory entry using the requested access mode.</summary>
	/// <param name="instance">The directory entry to enumerate.</param>
	/// <param name="accessMode">The permitted directory operations.</param>
 public static DirectoryStream asDirectoryStream(this Entry instance, EntryAccessMode accessMode)
		=> new DirectoryStream(instance, accessMode);

	/// <summary>Creates a read-only snapshot stream for this directory entry.</summary>
	/// <param name="instance">The directory entry to enumerate.</param>
	/// <param name="bufferSize">The requested buffer size.</param>
	public static DirectoryStream asDirectoryStream(this Entry instance, int bufferSize)
		=> new DirectoryStream(instance, bufferSize);

	/// <summary>Creates a snapshot stream for this directory entry using the requested access mode and buffer size.</summary>
	/// <param name="instance">The directory entry to enumerate.</param>
	/// <param name="accessMode">The permitted directory operations.</param>
	/// <param name="bufferSize">The requested buffer size.</param>
 public static DirectoryStream asDirectoryStream(this Entry instance, EntryAccessMode accessMode, int bufferSize)
		=> new DirectoryStream(instance, accessMode, bufferSize);

	/// <summary>Creates a read-only snapshot stream for the specified directory path.</summary>
	/// <param name="path">The directory path to enumerate.</param>
	public static DirectoryStream asDirectoryStream(this string path)
		=> new DirectoryStream(path);

	/// <summary>Creates a read-only snapshot stream for the specified directory path using the requested access mode.</summary>
	/// <param name="path">The directory path to enumerate.</param>
	/// <param name="accessMode">The permitted directory operations.</param>
 public static DirectoryStream asDirectoryStream(this string path, EntryAccessMode accessMode)
		=> new DirectoryStream(path, accessMode);

	/// <summary>Creates a read-only snapshot stream for the specified directory path.</summary>
	/// <param name="path">The directory path to enumerate.</param>
	/// <param name="bufferSize">The requested buffer size.</param>
	public static DirectoryStream asDirectoryStream(this string path, int bufferSize)
		=> new DirectoryStream(path, bufferSize);

	/// <summary>Creates a read-only snapshot stream for the specified directory path using the requested access mode and buffer size.</summary>
	/// <param name="path">The directory path to enumerate.</param>
	/// <param name="accessMode">The permitted directory operations.</param>
	/// <param name="bufferSize">The requested buffer size.</param>
 public static DirectoryStream asDirectoryStream(this string path, EntryAccessMode accessMode, int bufferSize)
		=> new DirectoryStream(path, accessMode, bufferSize);
}

/// <summary>
/// Adds a configurable write buffer in front of an output stream.
/// </summary>
public class OutputBufferStream: OutputStream
{
	private readonly byte[] buffer;
	private int bufferSize;
	private bool closed;

	/// <summary>
	/// Gets the wrapped output stream.
	/// </summary>
	protected readonly OutputStream outputStream;

	/// <summary>
	/// Creates a buffered output stream over the specified stream.
	/// </summary>
	/// <param name="outputStream">The destination for buffered bytes.</param>
	public OutputBufferStream(OutputStream outputStream)
		: this(outputStream, Stream.defaultBufferSize) { }

	/// <summary>
	/// Creates a buffered output stream over the specified stream with a custom buffer capacity.
	/// </summary>
	/// <param name="outputStream">The destination for buffered bytes.</param>
	/// <param name="bufferSize">The capacity of the additional buffer in bytes.</param>
	public OutputBufferStream(OutputStream outputStream, int bufferSize)
	{
		this.outputStream = outputStream
			?? throw new ArgumentNullException(nameof(outputStream));
		if(bufferSize <= 0)
			throw new ArgumentOutOfRangeException(nameof(bufferSize), "Buffer size must be greater than zero.");
		buffer = new byte[bufferSize];
		SequentialExecutions.associateWith(this, outputStream);
	}

	/// <summary>
	/// Gets whether this stream or its wrapped output stream has been closed.
	/// </summary>
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed || outputStream.isClosed);

	/// <summary>
	/// Buffers bytes and forwards full buffers to the wrapped output stream.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(data);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > data.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the data array.");

			while(count > 0)
			{
				int amount = Math.Min(buffer.Length - bufferSize, count);
				Array.Copy(data, offset, buffer, bufferSize, amount);
				bufferSize += amount;
				offset += amount;
				count -= amount;
				if(bufferSize == buffer.Length)
					flushBuffer();
			}
		});
	}

	/// <summary>
	/// Forwards buffered bytes and flushes the wrapped output stream.
	/// </summary>
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			flushBuffer();
			outputStream.flush();
		});
	}

	/// <summary>
	/// Flushes buffered bytes and closes the wrapped output stream.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(isClosed)
				return;
			try
			{
				flush();
			}
			finally
			{
				try
				{
					outputStream.close();
				}
				finally
				{
					closed = true;
				}
			}
		});
	}

	private void flushBuffer()
	{
		if(bufferSize == 0)
			return;
		outputStream.write(buffer, 0, bufferSize);
		bufferSize = 0;
	}

	private void ensureOpen()
	{
		if(isClosed)
			throw new ObjectDisposedException(GetType().Name);
	}
}

/// <summary>
/// Adds a configurable read-ahead buffer in front of an input stream.
/// </summary>
public class InputBufferStream: InputStream
{
	private readonly byte[] buffer;
	private int readPosition;
	private int bufferSize;
	private bool endOfStream;
	private bool closed;

	/// <summary>
	/// Gets the wrapped input stream.
	/// </summary>
	protected readonly InputStream inputStream;

	/// <summary>
	/// Creates a buffered input stream over the specified stream.
	/// </summary>
	/// <param name="inputStream">The source of bytes.</param>
	public InputBufferStream(InputStream inputStream)
		: this(inputStream, Stream.defaultBufferSize) { }

	/// <summary>
	/// Creates a buffered input stream over the specified stream with a custom buffer capacity.
	/// </summary>
	/// <param name="inputStream">The source of bytes.</param>
	/// <param name="bufferSize">The capacity of the additional buffer in bytes.</param>
	public InputBufferStream(InputStream inputStream, int bufferSize)
	{
		this.inputStream = inputStream
			?? throw new ArgumentNullException(nameof(inputStream));
		if(bufferSize <= 0)
			throw new ArgumentOutOfRangeException(nameof(bufferSize), "Buffer size must be greater than zero.");
		buffer = new byte[bufferSize];
		SequentialExecutions.associateWith(this, inputStream);
	}

	/// <summary>
	/// Gets whether this stream or its wrapped input stream has been closed.
	/// </summary>
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed || inputStream.isClosed);

	/// <summary>
	/// Reads buffered bytes, filling the buffer from the wrapped stream when needed.
	/// </summary>
	/// <param name="destination">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, zero for a zero-length read or a temporary zero-byte read, or -1 at end of stream.</returns>
	public int read(byte[] destination, int offset, int count)
	{
		return SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			ArgumentNullException.ThrowIfNull(destination);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > destination.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the destination array.");
			if(count == 0)
				return 0;

			if(readPosition == bufferSize)
			{
				if(endOfStream)
					return -1;
				readPosition = 0;
				bufferSize = inputStream.read(buffer, 0, buffer.Length);
				if(bufferSize < 0)
				{
					bufferSize = 0;
					endOfStream = true;
					return -1;
				}
				if(bufferSize == 0)
					return 0;
			}

			int bytesRead = Math.Min(count, bufferSize - readPosition);
			Array.Copy(buffer, readPosition, destination, offset, bytesRead);
			readPosition += bytesRead;
			return bytesRead;
		});
	}

	internal void prepareForWrite()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(inputStream is not DirectionalSeekableStream seekableStream)
				return;

			int unreadBytes = bufferSize - readPosition;
			if(unreadBytes > 0)
				seekableStream.readPosition -= unreadBytes;
			readPosition = 0;
			bufferSize = 0;
			endOfStream = false;
		});
	}

	/// <summary>
	/// Closes the wrapped input stream.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(closed)
				return;
			try
			{
				inputStream.close();
			}
			finally
			{
				closed = true;
			}
		});
	}

	private void ensureOpen()
	{
		if(isClosed)
			throw new ObjectDisposedException(GetType().Name);
	}
}

/// <summary>
/// Adds independent read and write buffers to a hybrid stream.
/// </summary>
public class HybridBufferStream:
	HybridStream<OutputStream, InputStream>
{
	private readonly OutputBufferStream outputBufferStream;
	private readonly InputBufferStream inputBufferStream;

	/// <summary>
	/// Creates a hybrid stream with separate buffers for its output and input streams.
	/// </summary>
	/// <param name="outputStream">The destination for written bytes.</param>
	/// <param name="inputStream">The source of read bytes.</param>
	public HybridBufferStream(OutputStream outputStream, InputStream inputStream)
		: this(outputStream, inputStream, Stream.defaultBufferSize) { }

	/// <summary>
	/// Creates a hybrid stream with separate buffers of the specified capacity.
	/// </summary>
	/// <param name="outputStream">The destination for written bytes.</param>
	/// <param name="inputStream">The source for read bytes.</param>
	/// <param name="bufferSize">The capacity in bytes of each additional buffer.</param>
	public HybridBufferStream(OutputStream outputStream, InputStream inputStream, int bufferSize)
		: base(outputStream, inputStream)
	{
		outputBufferStream = new OutputBufferStream(outputStream, bufferSize);
		inputBufferStream = new InputBufferStream(inputStream, bufferSize);
	}

	/// <summary>
	/// Writes bytes through the additional output buffer.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	public override void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			outputBufferStream.write(data, offset, count);
			if(count > 0)
				inputBufferStream.prepareForWrite();
		});
	}

	/// <summary>
	/// Flushes the additional output buffer and its wrapped stream.
	/// </summary>
	public override void flush()
		=> SequentialExecutions.execute(this, outputBufferStream.flush);

	/// <summary>
	/// Reads bytes through the additional input buffer.
	/// </summary>
	/// <param name="destination">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when the stream has ended.</returns>
	public override int read(byte[] destination, int offset, int count)
	{
		return SequentialExecutions.execute(this, () =>
		{
			ArgumentNullException.ThrowIfNull(destination);
			ArgumentOutOfRangeException.ThrowIfNegative(offset);
			ArgumentOutOfRangeException.ThrowIfNegative(count);
			if(offset > destination.Length - count)
				throw new ArgumentOutOfRangeException(nameof(offset), "Offset and count exceed the length of the destination array.");
			if(count == 0)
				return 0;
			outputBufferStream.flush();
			return inputBufferStream.read(destination, offset, count);
		});
	}

	/// <summary>
	/// Flushes pending output and closes the wrapped streams.
	/// </summary>
	public override void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(isClosed)
				return;
			try
			{
				outputBufferStream.flush();
			}
			finally
			{
				base.close();
			}
		});
	}
}

/// <summary>
/// Adds read and write buffers around one stream that supports both directions.
/// </summary>
public class UnifiedHybridBufferStream: HybridBufferStream
{
	/// <summary>
	/// Creates a unified hybrid stream with additional read and write buffers.
	/// </summary>
	/// <param name="stream">The wrapped bidirectional stream.</param>
	public UnifiedHybridBufferStream(Stream stream)
		: this(stream, Stream.defaultBufferSize) { }

	/// <summary>
	/// Creates a unified hybrid stream with additional buffers of the specified capacity.
	/// </summary>
	/// <param name="stream">The wrapped bidirectional stream.</param>
	/// <param name="bufferSize">The capacity in bytes of each additional buffer.</param>
	public UnifiedHybridBufferStream(Stream stream, int bufferSize)
		: base(requireOutputStream(stream), requireInputStream(stream), bufferSize) { }

	private static OutputStream requireOutputStream(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream);
		return stream is OutputStream outputStream
			? outputStream
			: throw new ArgumentException("The stream must support output.", nameof(stream));
	}

	private static InputStream requireInputStream(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream);
		return stream is InputStream inputStream
			? inputStream
			: throw new ArgumentException("The stream must support input.", nameof(stream));
	}
}

/// <summary>
/// Provides extension methods for adding input and output buffers to streams.
/// </summary>
public static class BufferStreams
{
	/// <summary>Wraps this stream in a buffer matching its input and output capabilities.</summary>
	/// <param name="instance">The output stream, input stream, or duplex stream to wrap.</param>
	/// <returns>An output, input, or unified hybrid buffered stream.</returns>
	public static Stream asBufferStream(this Stream instance)
		=> asBufferStream(instance, Stream.defaultBufferSize);

	/// <summary>Wraps this stream in buffers matching its input and output capabilities.</summary>
	/// <param name="instance">The output stream, input stream, or duplex stream to wrap.</param>
	/// <param name="bufferSize">The capacity in bytes of each additional buffer.</param>
	/// <returns>An output, input, or unified hybrid buffered stream.</returns>
	public static Stream asBufferStream(this Stream instance, int bufferSize)
	{
		ArgumentNullException.ThrowIfNull(instance);
		bool supportsOutput = instance is OutputStream;
		bool supportsInput = instance is InputStream;
		return (supportsOutput, supportsInput) switch
		{
			(true, true) => new UnifiedHybridBufferStream(instance, bufferSize),
			(true, false) => new OutputBufferStream((OutputStream)instance, bufferSize),
			(false, true) => new InputBufferStream((InputStream)instance, bufferSize),
			_ => throw new ArgumentException("The stream must support input, output, or both.", nameof(instance))
		};
	}

	/// <summary>Wraps this output stream in an additional write buffer.</summary>
	/// <param name="instance">The output stream to wrap.</param>
	public static OutputBufferStream asOutputBufferStream(this OutputStream instance)
		=> new OutputBufferStream(instance);

	/// <summary>Wraps this output stream in an additional write buffer.</summary>
	/// <param name="instance">The output stream to wrap.</param>
	/// <param name="bufferSize">The buffer capacity in bytes.</param>
	public static OutputBufferStream asOutputBufferStream(this OutputStream instance, int bufferSize)
		=> new OutputBufferStream(instance, bufferSize);

	/// <summary>Wraps this input stream in an additional read-ahead buffer.</summary>
	/// <param name="instance">The input stream to wrap.</param>
	public static InputBufferStream asInputBufferStream(this InputStream instance)
		=> new InputBufferStream(instance);

	/// <summary>Wraps this input stream in an additional read-ahead buffer.</summary>
	/// <param name="instance">The input stream to wrap.</param>
	/// <param name="bufferSize">The buffer capacity in bytes.</param>
	public static InputBufferStream asInputBufferStream(this InputStream instance, int bufferSize)
		=> new InputBufferStream(instance, bufferSize);

	/// <summary>Wraps separate input and output streams in a hybrid buffered stream.</summary>
	/// <param name="outputStream">The destination for written bytes.</param>
	/// <param name="inputStream">The source for read bytes.</param>
	public static HybridBufferStream asHybridBufferStream(this OutputStream outputStream, InputStream inputStream)
		=> new HybridBufferStream(outputStream, inputStream);

	/// <summary>Wraps separate input and output streams in a hybrid buffered stream.</summary>
	/// <param name="outputStream">The destination for written bytes.</param>
	/// <param name="inputStream">The source for read bytes.</param>
	/// <param name="bufferSize">The capacity in bytes of each additional buffer.</param>
	public static HybridBufferStream asHybridBufferStream(this OutputStream outputStream, InputStream inputStream, int bufferSize)
		=> new HybridBufferStream(outputStream, inputStream, bufferSize);

	/// <summary>Wraps a bidirectional stream in an additional input and output buffer.</summary>
	/// <param name="instance">The stream to wrap.</param>
	public static UnifiedHybridBufferStream asUnifiedHybridBufferStream(this Stream instance)
		=> new UnifiedHybridBufferStream(instance);

	/// <summary>Wraps a bidirectional stream in an additional input and output buffer.</summary>
	/// <param name="instance">The stream to wrap.</param>
	/// <param name="bufferSize">The capacity in bytes of each additional buffer.</param>
	public static UnifiedHybridBufferStream asUnifiedHybridBufferStream(this Stream instance, int bufferSize)
		=> new UnifiedHybridBufferStream(instance, bufferSize);
}

/// <summary>
/// Exposes non-consuming formatted snapshots of local streams.
/// </summary>
public static class StreamFormatting
{
	extension(ByteStream instance)
	{
		/// <summary>Gets the locally stored bytes as a new byte array.</summary>
		public byte[] formattedByteArray
			=> ((ConvertibleTo<byte[]>)instance).convert<byte[]>();
	}

	extension(StringStream instance)
	{
		/// <summary>Gets the locally stored characters as a formatted string.</summary>
		public string formattedString
			=> ((ConvertibleTo<string>)instance).convert<string>();
	}
}
