using System.Diagnostics;

namespace Tamp;

/// <summary>
/// The redirected stdout and stderr of one child process, and when both have ended (#295).
/// </summary>
/// <remarks>
/// A pipe ends when its <em>last</em> holder closes it, and a child's own children inherit it. So
/// <see cref="Process.WaitForExit()"/>, which waits for the end of the output as well as for the process, waits for
/// every process that got a copy of the pipe. That is right while a build runs (no output is lost) and wrong once the
/// child has been killed: a process the kill could not reach would hold the build open for as long as it lives. This
/// type keeps the two waits apart, so the second can be bounded.
/// </remarks>
internal sealed class ChildOutput
{
    /// <summary>
    /// How long to wait for the output to end once the child has been killed and has exited. What it wrote is in the
    /// pipe already, so this only has to cover reading it.
    /// </summary>
    internal static readonly TimeSpan AfterKill = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _open = 2;
    private bool _abandoned;

    /// <summary>
    /// Pass each line to its handler. Handlers for the two streams never run at the same time. Call before the
    /// process starts.
    /// </summary>
    internal ChildOutput(Process process, Action<string> onStdout, Action<string> onStderr)
    {
        process.OutputDataReceived += (_, e) => Received(e.Data, onStdout);
        process.ErrorDataReceived += (_, e) => Received(e.Data, onStderr);
    }

    /// <summary>
    /// Wait until both streams have ended. False if <paramref name="timeout"/> passed or
    /// <paramref name="cancellation"/> was cancelled first.
    /// </summary>
    internal bool WaitForEnd(TimeSpan timeout, CancellationToken cancellation = default)
    {
        try { return _ended.Task.Wait(timeout, cancellation); }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>Wait until both streams have ended. False if <paramref name="stop"/> completed first.</summary>
    internal bool WaitForEndUnless(Task stop) => Task.WaitAny(_ended.Task, stop) == 0;

    /// <summary><see cref="WaitForEnd"/> without blocking a thread.</summary>
    internal async Task<bool> WaitForEndAsync(TimeSpan timeout)
    {
        try { await _ended.Task.WaitAsync(timeout).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>
    /// Drop every line from here on. The caller is about to return, and its writers may be gone by the time a process
    /// that still holds the pipe writes to it.
    /// </summary>
    internal void Abandon()
    {
        lock (_gate) _abandoned = true;
    }

    // Data is null once per stream, after its last line.
    private void Received(string? data, Action<string> onLine)
    {
        lock (_gate)
        {
            if (data is null)
            {
                if (--_open == 0) _ended.TrySetResult();
            }
            else if (!_abandoned)
            {
                onLine(data);
            }
        }
    }
}
