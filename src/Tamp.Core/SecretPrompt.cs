using System.Text;

namespace Tamp;

/// <summary>
/// Asks for a secret on the terminal (#289). Nothing that is typed is shown, not even its length: every key is read
/// with its echo intercepted.
/// </summary>
internal sealed class SecretPrompt
{
    private readonly TextWriter _output;
    private readonly Func<ConsoleKeyInfo> _readKey;

    /// <param name="output">Where the question goes.</param>
    /// <param name="readKey">Reads one key without echoing it; the console unless a test replaces it.</param>
    internal SecretPrompt(TextWriter output, Func<ConsoleKeyInfo>? readKey = null)
    {
        _output = output;
        _readKey = readKey ?? (() => Console.ReadKey(intercept: true));
    }

    /// <summary>
    /// The prompt of a <c>tamp</c> run, or null when nobody would see the question or could answer it. The question
    /// goes to standard error, so <c>tamp Publish &gt; build.log</c> still asks, and the log holds no part of it.
    /// </summary>
    internal static SecretPrompt? ForRun(bool machineReadable, CapabilityMode capabilityMode)
        => CanAsk(Console.IsInputRedirected, Console.IsErrorRedirected, HostProfileBuilder.Build().Ci is not null,
            machineReadable, capabilityMode) ? new SecretPrompt(Console.Error) : null;

    /// <summary>Whether there is a person at a terminal: no redirection, no CI, no machine-readable output, no agent mode.</summary>
    internal static bool CanAsk(bool inputRedirected, bool errorRedirected, bool ci, bool machineReadable, CapabilityMode capabilityMode)
        => !inputRedirected && !errorRedirected && !ci && !machineReadable && capabilityMode != CapabilityMode.Agent;

    /// <summary>
    /// Ask <paramref name="question"/> and return what was typed up to Enter. Null when that was nothing, or when
    /// <paramref name="cancellation"/> fired first.
    /// </summary>
    internal string? Ask(string question, CancellationToken cancellation)
    {
        _output.Write(question);
        _output.Flush();

        // ReadKey can't be cancelled, and Ctrl+C is a handled signal during a run, so it wouldn't end the wait. Polling
        // KeyAvailable instead would let a Unix terminal echo what is typed between two polls. So a thread does the
        // reading; one left waiting after a cancellation drops the next key and ends, or ends with the process.
        var typed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try { typed.TrySetResult(ReadHiddenLine(cancellation)); }
            catch (Exception ex) { typed.TrySetException(ex); }
        }) { IsBackground = true, Name = "tamp secret prompt" }.Start();

        try { return typed.Task.WaitAsync(cancellation).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return null; }   // the terminal went away
        finally { _output.WriteLine(); }
    }

    private string? ReadHiddenLine(CancellationToken cancellation)
    {
        var line = new StringBuilder();
        while (true)
        {
            var key = _readKey();
            if (cancellation.IsCancellationRequested) return null;
            if (key.Key == ConsoleKey.Enter || key.KeyChar is '\r' or '\n') break;
            if (key.Key == ConsoleKey.Backspace) line.Length = Math.Max(0, line.Length - 1);
            else if (!char.IsControl(key.KeyChar)) line.Append(key.KeyChar);
        }
        return string.IsNullOrWhiteSpace(line.ToString()) ? null : line.ToString();
    }
}
