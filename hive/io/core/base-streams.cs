namespace hive.io.core;

public interface Stream: IDisposable, IAsyncDisposable
{
	bool isClosed { get; }
	void close();

	void IDisposable.Dispose()
		=> close();
	ValueTask IAsyncDisposable.DisposeAsync()
	{
		this.Dispose();
		return ValueTask.CompletedTask;
	}

	public static readonly int defaultBufferSize = (1024 * 1024);
	public static readonly int dynamicExpansionThreshold = 1024;
	public static readonly int minimumBufferSize = 0;
	public static readonly int minimumStoreSize = sizeof(byte);
	public static readonly int defaultStoreSize = dynamicExpansionThreshold - 1;
}

public interface OutputStream: Stream
{
	void write(byte[] data, int offset, int count);
	void flush();

	virtual void close()
	{
		if(isClosed)
			return;
		flush();
	}
}
public interface InputStream: Stream
{
	int read(byte[] buffer, int offset, int count);
}

public class HybridStream<OutputStreamType, InputStreamType>: OutputStream, InputStream
	where OutputStreamType : OutputStream
	where InputStreamType : InputStream
{
	protected readonly OutputStreamType outputStream;
	protected readonly InputStreamType inputStream;

	public bool outputStreamIsClosed
		=> outputStream.isClosed;
	public bool inputStreamIsClosed
		=> inputStream.isClosed;
	public bool isClosed
		=> outputStreamIsClosed && inputStreamIsClosed;

	public HybridStream(OutputStreamType outputStream, InputStreamType inputStream)
	{
		this.outputStream = outputStream
			?? throw new ArgumentNullException(nameof(outputStream));
		this.inputStream = inputStream
			?? throw new ArgumentNullException(nameof(inputStream));
	}

	public virtual void write(byte[] data, int offset, int count)
	{
		if(outputStreamIsClosed)
			throw new ObjectDisposedException(GetType().Name);
		outputStream.write(data, offset, count);
	}
	public virtual void flush()
	{
		if(outputStreamIsClosed)
			throw new ObjectDisposedException(GetType().Name);
		outputStream.flush();
	}

	public int read(byte[] buffer, int offset, int count)
	{
		if(inputStreamIsClosed)
			throw new ObjectDisposedException(GetType().Name);
		return inputStream.read(buffer, offset, count);
	}

	public void close()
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
	}
}
public class UnifiedHybridStream<StreamType>: HybridStream<StreamType, StreamType>
	where StreamType : OutputStream, InputStream
{
	public UnifiedHybridStream(StreamType stream) : base(stream, stream) { }
}
