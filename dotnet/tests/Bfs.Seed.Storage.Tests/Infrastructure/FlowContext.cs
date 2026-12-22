namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Lets the fakes see the code that goes on after an await, not only their own calls. A test that moves the clock makes
/// this the flow of its first statement, see <see cref="StorageEnvironment.TrackFlow"/>. From then on two things count besides the calls:
/// <para>
/// Every continuation of the test and of the library it calls is posted here (the flow is their synchronization
/// context), counts from the moment it is posted until it has run, and runs on the thread pool as it would without. So a
/// continuation that waits for a thread is as visible as a call that waits for its answer. Without it a continuation
/// can wait in the queue of the thread pool unseen: when a task completes on one thread while another is just about to
/// await it, the runtime queues the rest of the awaiting method instead of running it.
/// </para>
/// <para>
/// Every thread counts while it runs code of the flow, wherever that code was started: the flow travels with the
/// execution context into tasks, parallel loops, hosted services and the continuations that are not posted here, and the
/// runtime tells when a thread takes it up and lays it down. So code that runs, or sleeps, between two calls is seen
/// however it got its thread.
/// </para>
/// "Nothing counts" then means that the library waits for the clock or for the test - or that work of it waits in the
/// queue of the thread pool without having been posted here: the body of a parallel loop or of <c>Task.Run</c> that has
/// not started, and the moment in which a semaphore hands over to a waiting caller.
/// </summary>
public sealed class FlowContext(Action begin, Action end) : SynchronizationContext
{
    /// <summary>The flow whose code the current thread runs. The handler runs on every thread that takes it up or lays it down.</summary>
    private static readonly AsyncLocal<FlowContext?> Running = new(static change =>
    {
        change.CurrentValue?.Enter();
        change.PreviousValue?.Exit();
    });

    /// <summary>Makes this the flow of the calling test: of all it awaits and starts from here on.</summary>
    public void Track()
    {
        SetSynchronizationContext(this);
        Running.Value = this;
    }

    /// <summary>
    /// For the code that waits for the flow to come to rest, as the first statement of an async method: that method and
    /// what it awaits are no part of the flow. Its caller is again when the method returns.
    /// </summary>
    public static void Leave() => Running.Value = null;

    public override void Post(SendOrPostCallback d, object? state)
    {
        begin();
        ThreadPool.UnsafeQueueUserWorkItem(Run, (d, state), preferLocal: false);
    }

    public override SynchronizationContext CreateCopy() => this;

    /// <summary>
    /// Runs something outside the flow: what awaits with this context is then posted and counts, and what awaits without
    /// one runs at once, inside the caller. Inside the flow the runtime would queue the latter on the thread pool, unseen.
    /// </summary>
    public static void Outside(Action action)
    {
        if (Current is not FlowContext flow)
        {
            action();
            return;
        }

        SetSynchronizationContext(null);
        try
        {
            action();
        }
        finally
        {
            SetSynchronizationContext(flow);
        }
    }

    private void Enter() => begin();

    private void Exit() => end();

    private void Run((SendOrPostCallback Callback, object? State) work)
    {
        var previous = Current;
        SetSynchronizationContext(this);
        try
        {
            work.Callback(work.State);
        }
        finally
        {
            SetSynchronizationContext(previous);
            end();
        }
    }
}
