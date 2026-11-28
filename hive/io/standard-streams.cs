namespace hive.io;

using hive.data;
using hive.io.core;
using System.Security.Cryptography.X509Certificates;
using System.Text;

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

	public ByteStream(int bufferSize, int storeSize) : this(bufferSize, storeSize, null, null) { }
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
	public ByteStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize, null, null) { }
	public ByteStream(OutputStream parentOutput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, null) { }
	public ByteStream(OutputStream? parentOutput, InputStream? parentInput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput) { }
	public ByteStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize, null, null) { }

	public bool isClosed
		=> closed;
	public int size
		=> storeSize + bufferSize;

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
	public void flush()
	{
		ensureOpen();
		flushLocal();
		parentOutput?.flush();
	}
	private void flushLocal()
	{
		if(bufferSize == 0)
			return;
		ensureStoreCapacity(storeSize + bufferSize);
		Array.Copy(buffer, 0, store, storeSize, bufferSize);
		storeSize += bufferSize;
		bufferSize = 0;
	}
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

	byte[] ConvertibleTo<byte[]>.convert<T>()
	{
		// flush();
		byte[] result = new byte[size];
		Array.Copy(store, 0, result, 0, storeSize);
		Array.Copy(buffer, 0, result, storeSize, bufferSize);
		return result;
	}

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
	private void ensureOpen()
	{
		if(isClosed)
			throw new ObjectDisposedException(nameof(ByteStream));
	}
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

	public StringStream(int bufferSize, int storeSize) : this(bufferSize, storeSize, null, null) { }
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
	public StringStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize, null, null) { }
	public StringStream(OutputStream parentOutput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, null) { }
	public StringStream(OutputStream? parentOutput, InputStream? parentInput) : this(Stream.defaultBufferSize, Stream.defaultStoreSize, parentOutput, parentInput) { }
	public StringStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize, null, null) { }
	public bool isClosed
		=> closed;
	public int size
		=> storeSize + bufferSize;

	public void write(string data)
	{
		ArgumentNullException.ThrowIfNull(data);
		write(data.asCharArray, 0, data.Length);
	}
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
	public void flush()
	{
		ensureOpen();
		flushLocal();
		parentOutput?.flush();
	}
	private void flushLocal()
	{
		if(bufferSize == 0)
			return;
		ensureStoreCapacity(storeSize + bufferSize);
		Array.Copy(buffer, 0, store, storeSize, bufferSize);
		storeSize += bufferSize;
		bufferSize = 0;
	}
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

	string ConvertibleTo<string>.convert<T>()
	{
		char[] result = new char[size];
		Array.Copy(store, 0, result, 0, storeSize);
		Array.Copy(buffer, 0, result, storeSize, bufferSize);
		return new string(result);
	}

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
	private void ensureOpen()
	{
		if(closed)
			throw new ObjectDisposedException(nameof(StringStream));
	}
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
