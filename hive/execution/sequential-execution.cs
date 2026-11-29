using System.Runtime.CompilerServices;
using hive.io.core;
using HiveStream = hive.io.core.Stream;

namespace hive.execution;

/// <summary>
/// Queues units of work and executes them one at a time in the order they were added.
/// </summary>
public sealed class SequentialExecutionQueue
{
    private interface IWorkItem
    {
        void execute();
    }

    private sealed class WorkItem<TResult>(Func<TResult> unit): IWorkItem
    {
        private readonly TaskCompletionSource<TResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TResult> task
            => completion.Task;

        public void execute()
        {
            try
            {
                completion.TrySetResult(unit());
            }
            catch(Exception exception)
            {
                completion.TrySetException(exception);
            }
        }
    }

    [ThreadStatic]
    private static SequentialExecutionQueue? currentQueue;
    private readonly object sync = new();
    private readonly Queue<IWorkItem> units = new();
    private TaskCompletionSource? activeRun;
    private bool running;

    /// <summary>
    /// Gets the number of work units waiting to run.
    /// </summary>
    public int pendingCount
    {
        get
        {
            lock(sync)
                return units.Count;
        }
    }

    /// <summary>
    /// Adds an action to the queue. It runs when <see cref="run"/> is called or while an existing run is active.
    /// </summary>
    /// <param name="unit">The action to add.</param>
    /// <returns>A task completed when the action finishes.</returns>
    public Task add(Action unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return add(() =>
        {
            unit();
            return true;
        });
    }

    /// <summary>
    /// Adds a function to the queue. It runs when <see cref="run"/> is called or while an existing run is active.
    /// </summary>
    /// <typeparam name="TResult">The function's result type.</typeparam>
    /// <param name="unit">The function to add.</param>
    /// <returns>A task containing the function result when it finishes.</returns>
    public Task<TResult> add<TResult>(Func<TResult> unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        WorkItem<TResult> workItem = new(unit);
        lock(sync)
            units.Enqueue(workItem);
        return workItem.task;
    }

    /// <summary>
    /// Adds work and runs it after all previously queued work, waiting for its completion.
    /// </summary>
    /// <param name="unit">The action to execute.</param>
    public void execute(Action unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        execute(() =>
        {
            unit();
            return true;
        });
    }

    /// <summary>
    /// Adds work and runs it after all previously queued work, returning its result.
    /// </summary>
    /// <typeparam name="TResult">The function's result type.</typeparam>
    /// <param name="unit">The function to execute.</param>
    /// <returns>The function result.</returns>
    public TResult execute<TResult>(Func<TResult> unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        if(ReferenceEquals(currentQueue, this))
            return unit();

        Task<TResult> task = add(unit);
        run();
        return task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Runs queued work in insertion order, including work added while the run is active.
    /// </summary>
    public void run()
    {
        if(ReferenceEquals(currentQueue, this))
            return;

        TaskCompletionSource completion;
        bool shouldRun;
        lock(sync)
        {
            if(running)
            {
                completion = activeRun!;
                shouldRun = false;
            }
            else if(units.Count == 0)
            {
                return;
            }
            else
            {
                running = true;
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeRun = completion;
                shouldRun = true;
            }
        }

        if(shouldRun)
            process(completion);
        completion.Task.GetAwaiter().GetResult();
    }

    /// <summary>
    /// Runs queued work asynchronously in insertion order, including work added while the run is active.
    /// </summary>
    /// <returns>A task that completes when the current queue run has drained.</returns>
    public Task runAsync()
        => Task.Run(run);

    private void process(TaskCompletionSource completion)
    {
        try
        {
            while(true)
            {
                IWorkItem? unit;
                lock(sync)
                {
                    if(units.Count == 0)
                    {
                        running = false;
                        activeRun = null;
                        completion.TrySetResult();
                        return;
                    }

                    unit = units.Dequeue();
                }

                SequentialExecutionQueue? previousQueue = currentQueue;
                currentQueue = this;
                try
                {
                    unit.execute();
                }
                finally
                {
                    currentQueue = previousQueue;
                }
            }
        }
        catch(Exception exception)
        {
            lock(sync)
            {
                running = false;
                activeRun = null;
            }
            completion.TrySetException(exception);
            throw;
        }
    }
}

/// <summary>
/// Provides shared sequential execution queues for streams and their wrappers.
/// </summary>
public static class SequentialExecutions
{
    private static readonly object sync = new();
    private static readonly ConditionalWeakTable<HiveStream, SequentialExecutionQueue> queues = new();

    /// <summary>
    /// Gets the queue associated with the specified stream.
    /// </summary>
    /// <param name="stream">The stream whose operations should be sequenced.</param>
    /// <returns>The stream's shared execution queue.</returns>
    public static SequentialExecutionQueue forStream(HiveStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        lock(sync)
            return queues.GetValue(stream, _ => new SequentialExecutionQueue());
    }

    /// <summary>
    /// Associates a stream with an existing execution queue.
    /// </summary>
    /// <param name="stream">The stream to associate.</param>
    /// <param name="queue">The queue shared with that stream.</param>
    public static void associate(HiveStream stream, SequentialExecutionQueue queue)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(queue);
        lock(sync)
        {
            if(queues.TryGetValue(stream, out SequentialExecutionQueue? existing))
            {
                if(!ReferenceEquals(existing, queue))
                    throw new InvalidOperationException("The stream already has a different sequential execution queue.");
                return;
            }

            queues.Add(stream, queue);
        }
    }

    /// <summary>
    /// Makes a wrapper stream share its parent's execution queue.
    /// </summary>
    /// <param name="stream">The wrapper stream.</param>
    /// <param name="parentStream">The wrapped stream.</param>
    public static void associateWith(HiveStream stream, HiveStream parentStream)
    {
        ArgumentNullException.ThrowIfNull(parentStream);
        associate(stream, forStream(parentStream));
    }

    /// <summary>
    /// Associates a wrapper with a shared parent queue when both directions use the same parent, or with a fresh queue otherwise.
    /// </summary>
    /// <param name="stream">The wrapper stream.</param>
    /// <param name="parentOutput">The optional parent output stream.</param>
    /// <param name="parentInput">The optional parent input stream.</param>
    public static void associateWith(HiveStream stream, OutputStream? parentOutput, InputStream? parentInput)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if(parentOutput is null && parentInput is null)
            return;

        if(parentOutput is null)
        {
            associateWith(stream, parentInput!);
            return;
        }

        if(parentInput is null || ReferenceEquals(parentOutput, parentInput))
        {
            associateWith(stream, parentOutput);
            return;
        }

        _ = forStream(stream);
    }

    /// <summary>
    /// Executes an action in the specified stream's sequential queue.
    /// </summary>
    /// <param name="stream">The stream whose queue runs the action.</param>
    /// <param name="unit">The action to execute.</param>
    public static void execute(HiveStream stream, Action unit)
        => forStream(stream).execute(unit);

    /// <summary>
    /// Executes a function in the specified stream's sequential queue and returns its result.
    /// </summary>
    /// <typeparam name="TResult">The function's result type.</typeparam>
    /// <param name="stream">The stream whose queue runs the function.</param>
    /// <param name="unit">The function to execute.</param>
    /// <returns>The function result.</returns>
    public static TResult execute<TResult>(HiveStream stream, Func<TResult> unit)
        => forStream(stream).execute(unit);
}