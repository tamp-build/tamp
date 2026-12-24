using System.Text;

namespace Tamp.Cli;

/// <summary>
/// Collects what a child process prints, each stream on a thread of its own with blocking reads. Not with asynchronous ones:
/// they are completed by the thread pool, and on Windows with .NET 10 each pending one also holds a pool thread, so in a
/// busy pool nothing may be read for longer than anyone waits (#319).
/// </summary>
internal sealed class ProcessOutput
{
    /// <summary>
    /// How long to go on reading once the process has ended. Normally both streams end with it, but a process it left
    /// behind can hold one open for as long as it runs.
    /// </summary>
    internal static readonly TimeSpan AfterTheEnd = TimeSpan.FromSeconds(30);

    private readonly Pump _stdout, _stderr;

    public ProcessOutput(TextReader stdout, TextReader stderr)
    {
        _stdout = new Pump(stdout, "stdout");
        _stderr = new Pump(stderr, "stderr");
    }

    /// <summary>What has been read of standard output by now.</summary>
    public string Stdout => _stdout.Text;

    /// <summary>What has been read of standard error by now.</summary>
    public string Stderr => _stderr.Text;

    /// <summary>Wait for the end of both streams, <paramref name="limit"/> at most; whether everything was read.</summary>
    public bool WaitForEnd(TimeSpan limit)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var stdout = _stdout.WaitForEnd(limit);
        var left = limit - waited.Elapsed;
        return _stderr.WaitForEnd(left > TimeSpan.Zero ? left : TimeSpan.Zero) && stdout;
    }

    private sealed class Pump
    {
        private readonly TextReader _from;
        private readonly StringBuilder _read = new();
        private readonly Thread _thread;
        private volatile bool _ended;

        public Pump(TextReader from, string name)
        {
            _from = from;
            // In the background: a stream that never ends must not keep this process.
            _thread = new Thread(Read) { IsBackground = true, Name = $"tamp: reads a child's {name}" };
            _thread.Start();
        }

        public string Text { get { lock (_read) return _read.ToString(); } }

        public bool WaitForEnd(TimeSpan limit) => _thread.Join(limit) && _ended;

        private void Read()
        {
            var buffer = new char[4096];
            try
            {
                int n;
                while ((n = _from.Read(buffer, 0, buffer.Length)) > 0)
                    lock (_read) _read.Append(buffer, 0, n);
                _ended = true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { /* no end was seen: incomplete */ }
        }
    }
}
