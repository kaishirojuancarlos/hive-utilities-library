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
	private int storeSize;
	private int bufferSize;
	private int readPosition;
	private bool closed;

	public ByteStream(int bufferSize, int storeSize)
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
	}
	public ByteStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize) { }
	public ByteStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize) { }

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
		while(count > 0)
		{
			int available = buffer.Length - bufferSize;
			int amount = Math.Min(available, count);
			Array.Copy(data, offset, buffer, bufferSize, amount);
			bufferSize += amount;
			offset += amount;
			count -= amount;
			if(bufferSize == buffer.Length)
				flush();
		}
	}
	public void flush()
	{
		ensureOpen();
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
			return -1;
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
	private readonly char[] buffer;
	private char[] store;

	private readonly bool dynamicallyExpand;

	private int storeSize;
	private int bufferSize;
	private int readPosition;

	private bool closed;

	public StringStream(int bufferSize, int storeSize)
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
	}
	public StringStream(int bufferSize) : this(bufferSize, Stream.defaultStoreSize) { }
	public StringStream() : this(Stream.defaultBufferSize, Stream.defaultStoreSize) { }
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
		while(count > 0)
		{
			int available = buffer.Length - bufferSize;
			int amount = Math.Min(available, count);
			Array.Copy(data, offset, buffer, bufferSize, amount);
			bufferSize += amount;
			offset += amount;
			count -= amount;
			if(bufferSize == buffer.Length)
				flush();
		}
	}
	public void flush()
	{
		ensureOpen();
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
		flush();
		if(readPosition >= storeSize)
			return -1;
		int amount = Math.Min(count, storeSize - readPosition);
		Array.Copy(store, readPosition, buffer, offset, amount);
		readPosition += amount;
		return amount;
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
		if(readPosition >= storeSize)
			return -1;
		string remaining = new string(store, readPosition, storeSize - readPosition);
		byte[] encoded = Encoding.UTF8.GetBytes(remaining);
		int available = Math.Min(count, encoded.Length);
		Array.Copy(encoded, 0, buffer, offset, available);
		readPosition += remaining.Length;
		return available;
	}
}
