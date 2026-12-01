namespace hive.io.core;

using hive.execution;

/// <summary>
/// Defines the common lifecycle and default sizing values for streams.
/// </summary>
public interface Stream: IDisposable, IAsyncDisposable
{
	/// <summary>
	/// Gets whether this stream has been closed.
	/// </summary>
	bool isClosed { get; }
	/// <summary>
	/// Closes the stream and releases its resources.
	/// </summary>
	void close();

	void IDisposable.Dispose()
		=> close();
	ValueTask IAsyncDisposable.DisposeAsync()
	{
		this.Dispose();
		return ValueTask.CompletedTask;
	}

	/// <summary>
	/// Gets the default stream buffer size in bytes.
	/// </summary>
	public const int defaultBufferSize = (1024 * 1024);
	/// <summary>
	/// Gets the capacity threshold at or below which stores may expand dynamically.
	/// </summary>
	public const int dynamicExpansionThreshold = 1024;
	/// <summary>
	/// Gets the minimum permitted buffer size.
	/// </summary>
	public const int minimumBufferSize = 0;
	/// <summary>
	/// Gets the minimum permitted store size in bytes.
	/// </summary>
	public const int minimumStoreSize = sizeof(byte);
	/// <summary>
	/// Gets the default store capacity.
	/// </summary>
	public const int defaultStoreSize = dynamicExpansionThreshold - 1;
}

/// <summary>
/// Defines a stream whose byte position can be inspected and changed.
/// </summary>
public interface SeekableStream: Stream
{
	/// <summary>
	/// Gets or sets the current byte position. Duplex streams may expose independent directional positions.
	/// </summary>
	long position { get; set; }
}

/// <summary>
/// Defines a seekable stream with independent input and output byte positions.
/// </summary>
public interface DirectionalSeekableStream: SeekableStream
{
	/// <summary>
	/// Gets or sets the next byte position used by reads.
	/// </summary>
	long readPosition { get; set; }
	/// <summary>
	/// Gets or sets the next byte position used by writes.
	/// </summary>
	long writePosition { get; set; }
}

/// <summary>
/// Defines a stream that accepts byte data.
/// </summary>
public interface OutputStream: Stream
{
	/// <summary>
	/// Writes the specified range of bytes to the stream.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	void write(byte[] data, int offset, int count);
	/// <summary>
	/// Flushes buffered data to the underlying destination.
	/// </summary>
	void flush();

	/// <summary>
	/// Flushes the stream when closing, unless it is already closed.
	/// </summary>
	void Stream.close()
	{
		if(isClosed)
			return;
		flush();
	}
}
/// <summary>
/// Defines a stream that provides byte data.
/// </summary>
public interface InputStream: Stream
{
	/// <summary>
	/// Reads up to the requested number of bytes from the stream.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when the stream has ended.</returns>
	int read(byte[] buffer, int offset, int count);
}

/// <summary>
/// Exposes only output operations for a stream that supports output.
/// </summary>
public sealed class OutputStreamWrapper: OutputStream
{
	private readonly OutputStream outputStream;
	private bool closed;

	/// <summary>
	/// Creates an output-only facade over a stream that supports output.
	/// </summary>
	/// <param name="stream">The stream whose output capability is exposed.</param>
	/// <exception cref="ArgumentException"><paramref name="stream"/> does not support output.</exception>
	public OutputStreamWrapper(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream);
		outputStream = stream as OutputStream
			?? throw new ArgumentException("The stream must support output.", nameof(stream));
		SequentialExecutions.associateWith(this, outputStream);
	}

	/// <inheritdoc />
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed || outputStream.isClosed);

	/// <inheritdoc />
	public void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			outputStream.write(data, offset, count);
		});
	}

	/// <inheritdoc />
	public void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			outputStream.flush();
		});
	}

	/// <summary>
	/// Closes the wrapped stream.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(isClosed)
				return;
			try
			{
				outputStream.close();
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
/// Exposes only input operations for a stream that supports input.
/// </summary>
public sealed class InputStreamWrapper: InputStream
{
	private readonly InputStream inputStream;
	private bool closed;

	/// <summary>
	/// Creates an input-only facade over a stream that supports input.
	/// </summary>
	/// <param name="stream">The stream whose input capability is exposed.</param>
	/// <exception cref="ArgumentException"><paramref name="stream"/> does not support input.</exception>
	public InputStreamWrapper(Stream stream)
	{
		ArgumentNullException.ThrowIfNull(stream);
		inputStream = stream as InputStream
			?? throw new ArgumentException("The stream must support input.", nameof(stream));
		SequentialExecutions.associateWith(this, inputStream);
	}

	/// <inheritdoc />
	public bool isClosed
		=> SequentialExecutions.execute(this, () => closed || inputStream.isClosed);

	/// <inheritdoc />
	public int read(byte[] buffer, int offset, int count)
	{
		return SequentialExecutions.execute(this, () =>
		{
			ensureOpen();
			return inputStream.read(buffer, offset, count);
		});
	}

	/// <summary>
	/// Closes the wrapped stream.
	/// </summary>
	public void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(isClosed)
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
/// Combines an output stream and an input stream into a single stream facade.
/// </summary>
/// <typeparam name="OutputStreamType">The concrete output stream type.</typeparam>
/// <typeparam name="InputStreamType">The concrete input stream type.</typeparam>
public class HybridStream<OutputStreamType, InputStreamType>: OutputStream, InputStream
	where OutputStreamType : OutputStream
	where InputStreamType : InputStream
{
	/// <summary>
	/// Gets the wrapped output stream.
	/// </summary>
	protected readonly OutputStreamType outputStream;
	/// <summary>
	/// Gets the wrapped input stream.
	/// </summary>
	protected readonly InputStreamType inputStream;

	/// <summary>
	/// Gets whether the wrapped output stream is closed.
	/// </summary>
	public bool outputStreamIsClosed
		=> SequentialExecutions.execute(this, () => outputStream.isClosed);
	/// <summary>
	/// Gets whether the wrapped input stream is closed.
	/// </summary>
	public bool inputStreamIsClosed
		=> SequentialExecutions.execute(this, () => inputStream.isClosed);
	/// <summary>
	/// Gets whether both wrapped streams are closed.
	/// </summary>
	public bool isClosed
		=> SequentialExecutions.execute(this, () => outputStreamIsClosed && inputStreamIsClosed);

	/// <summary>
	/// Creates a facade over the specified output and input streams.
	/// </summary>
	/// <param name="outputStream">The stream that receives written bytes.</param>
	/// <param name="inputStream">The stream that supplies read bytes.</param>
	public HybridStream(OutputStreamType outputStream, InputStreamType inputStream)
	{
		this.outputStream = outputStream
			?? throw new ArgumentNullException(nameof(outputStream));
		this.inputStream = inputStream
			?? throw new ArgumentNullException(nameof(inputStream));
		SequentialExecutions.associateWith(this, outputStream, inputStream);
	}

	/// <summary>
	/// Writes bytes to the wrapped output stream.
	/// </summary>
	/// <param name="data">The byte array containing the data.</param>
	/// <param name="offset">The zero-based index of the first byte to write.</param>
	/// <param name="count">The number of bytes to write.</param>
	public virtual void write(byte[] data, int offset, int count)
	{
		SequentialExecutions.execute(this, () =>
		{
			if(outputStreamIsClosed)
				throw new ObjectDisposedException(GetType().Name);
			outputStream.write(data, offset, count);
		});
	}
	/// <summary>
	/// Flushes the wrapped output stream.
	/// </summary>
	public virtual void flush()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(outputStreamIsClosed)
				throw new ObjectDisposedException(GetType().Name);
			outputStream.flush();
		});
	}

	/// <summary>
	/// Reads bytes from the wrapped input stream.
	/// </summary>
	/// <param name="buffer">The destination byte array.</param>
	/// <param name="offset">The zero-based index at which to place the first byte read.</param>
	/// <param name="count">The maximum number of bytes to read.</param>
	/// <returns>The number of bytes read, or a negative value when the stream has ended.</returns>
	public virtual int read(byte[] buffer, int offset, int count)
	{
		return SequentialExecutions.execute(this, () =>
		{
			if(inputStreamIsClosed)
				throw new ObjectDisposedException(GetType().Name);
			return inputStream.read(buffer, offset, count);
		});
	}

	/// <summary>
	/// Closes the wrapped streams, closing a shared stream only once.
	/// </summary>
	public virtual void close()
	{
		SequentialExecutions.execute(this, () =>
		{
			if(isClosed)
				return;
			try
			{
				outputStream.close();
			}
			finally
			{
				if(!ReferenceEquals(outputStream, inputStream))
					inputStream.close();
			}
		});
	}
}
/// <summary>
/// Combines a single stream that supports both input and output.
/// </summary>
/// <typeparam name="StreamType">The concrete bidirectional stream type.</typeparam>
public class UnifiedHybridStream<StreamType>: HybridStream<StreamType, StreamType>
	where StreamType : OutputStream, InputStream
{
	/// <summary>
	/// Creates a facade over the specified bidirectional stream.
	/// </summary>
	/// <param name="stream">The stream used for both reading and writing.</param>
	public UnifiedHybridStream(StreamType stream) : base(stream, stream) { }
}
