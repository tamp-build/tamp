using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #125 part 2: <see cref="ManagedProcess"/>. The child processes are plain <c>sh</c> / <c>cmd</c> sleepers; HTTP and
/// TCP readiness are checked against listeners in this process, so nothing here needs Node or a real server. They run
/// on their own (no parallelism with other classes): real processes and listeners load a small CI runner, and
/// timing-sensitive tests elsewhere (Polling) shouldn't feel it.
/// </summary>
[Collection(nameof(ManagedProcessTests))]
public sealed class ManagedProcessTests
{
    private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static CommandPlan Shell(string sh, string cmd) => Windows
        ? new CommandPlan { Executable = "cmd.exe", Arguments = new[] { "/c", cmd } }
        : new CommandPlan { Executable = "/bin/sh", Arguments = new[] { "-c", sh } };

    // These run for longer than a test waits: one that ends was stopped, however slow the machine is.
    private static CommandPlan ReadyThenSleep(int seconds = 600) =>
        Shell($"echo ready; sleep {seconds}", $"echo ready & ping -n {seconds + 1} 127.0.0.1 >nul");

    private static CommandPlan Sleep(int seconds = 600) =>
        Shell($"sleep {seconds}", $"ping -n {seconds + 1} 127.0.0.1 >nul");

    private static ManagedProcessOptions Options(Readiness? readiness, TimeSpan? readyTimeout = null, TimeSpan? shutdownTimeout = null) => new()
    {
        ShutdownTimeout = shutdownTimeout ?? HangWatch.Guard,
        Kind = "test-service",
        Readiness = readiness,
        ReadyTimeout = readyTimeout ?? HangWatch.Guard,
        PollInterval = TimeSpan.FromMilliseconds(50),
        ServiceUrl = "http://localhost:1234/",
        Port = 1234,
        Output = TextWriter.Null,
    };

    private static Readiness SaysReady() => Readiness.OutputMatches(new Regex("^ready", RegexOptions.CultureInvariant));

    // ── Running inside a build, for the events ───────────────────────────────

    private sealed class LambdaBuild : TampBuild
    {
        public static Func<CancellationToken, Task> Body = _ => Task.CompletedTask;
        public static Func<CancellationToken, Task> Second = _ => Task.CompletedTask;
        public Target First => _ => _.Executes(async ct => await Body(ct));
        public Target Next => _ => _.DependsOn(nameof(First)).Executes(async ct => await Second(ct));
    }

    private static (ExecutionResult Result, List<BuildEvent> Events) RunBuild(Func<CancellationToken, Task> first, Func<CancellationToken, Task>? next = null)
    {
        LambdaBuild.Body = first;
        LambdaBuild.Second = next ?? (_ => Task.CompletedTask);
        var (result, events, _) = BuildCancellationTests.Run(new LambdaBuild(), nameof(LambdaBuild.Next));
        return (result, events);
    }

    private static List<BuildEvent> OnSpan(List<BuildEvent> events, string type) => events.Where(e => e.Type == type).ToList();

    [Fact]
    public void Lifecycle_Events_Share_One_Span_Parented_To_The_Starting_Target()
    {
        int pid = 0;
        var (result, events) = RunBuild(async ct =>
        {
            await using var p = await ManagedProcess.StartAsync(ReadyThenSleep(), Options(SaysReady()), ct);
            pid = p.Pid;
            Assert.False(p.HasExited);
        });
        Assert.Equal(0, result.ExitCode);

        var target = events.Single(e => e.Type == BuildEventTypes.TargetStarted && e.TargetId == nameof(LambdaBuild.First));
        var sequence = events.Where(e => e.Type is BuildEventTypes.ToolInvoked or BuildEventTypes.ServiceReady
            or BuildEventTypes.ServiceStopped or BuildEventTypes.ToolExited).ToList();
        Assert.Equal(new[] { BuildEventTypes.ToolInvoked, BuildEventTypes.ServiceReady, BuildEventTypes.ServiceStopped, BuildEventTypes.ToolExited },
            sequence.Select(e => e.Type));
        Assert.Single(sequence.Select(e => e.SpanId).Distinct());
        Assert.All(sequence, e => Assert.Equal(target.SpanId, e.ParentSpanId));
        Assert.All(sequence, e => Assert.Equal(nameof(LambdaBuild.First), e.TargetId));

        var ready = (ServiceReadyPayload)sequence[1].Payload;
        Assert.Equal("test-service", ready.Kind);
        Assert.Equal("http://localhost:1234/", ready.Url);
        Assert.Equal(1234, ready.Port);
        Assert.Equal(pid, ready.Pid);
        Assert.Equal("output matching /^ready/", ready.ReadinessProbe);
        Assert.Equal(ServiceStopReason.Requested, ((ServiceStoppedPayload)sequence[2].Payload).Reason);

        // A deliberately killed service doesn't raise the "tool exited non-zero but the target passed" advisory.
        Assert.DoesNotContain(events, e => e.Payload is DiagnosticEmittedPayload d && d.RuleId == "tamp.tool.nonzero_ignored");
        Assert.True(BuildCancellationTests.WaitUntil(() => !IsAlive(pid), HangWatch.Guard));
    }

    [Fact]
    public async Task Exiting_Before_Ready_Throws_With_The_Output_Tail()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ManagedProcess.StartAsync(
            Shell("echo boom; exit 3", "echo boom & exit 3"), Options(Readiness.When(_ => Task.FromResult(false), "never"))));
        Assert.Contains("code 3", ex.Message, StringComparison.Ordinal);
        Assert.Contains("boom", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exiting_Before_Ready_Is_Recorded_With_Reason_Exited()
    {
        var (_, events) = RunBuild(async ct =>
        {
            try { await ManagedProcess.StartAsync(Shell("exit 3", "exit 3"), Options(Readiness.When(_ => Task.FromResult(false), "never")), ct); }
            catch (InvalidOperationException) { }
        });
        Assert.Empty(OnSpan(events, BuildEventTypes.ServiceReady));
        var stopped = (ServiceStoppedPayload)OnSpan(events, BuildEventTypes.ServiceStopped).Single().Payload;
        Assert.Equal(ServiceStopReason.Exited, stopped.Reason);
        Assert.Equal(3, stopped.ExitCode);
    }

    [Fact]
    public void Readiness_Timeout_Stops_The_Process_With_Reason_Timeout()
    {
        var (_, events) = RunBuild(async ct =>
        {
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => ManagedProcess.StartAsync(Sleep(),
                Options(Readiness.When(_ => Task.FromResult(false), "the probe"), TimeSpan.FromMilliseconds(500)), ct));
            Assert.Contains("the probe", ex.Message, StringComparison.Ordinal);
            Assert.Contains("check returned false", ex.Message, StringComparison.Ordinal);
        });
        Assert.Equal(ServiceStopReason.Timeout, ((ServiceStoppedPayload)OnSpan(events, BuildEventTypes.ServiceStopped).Single().Payload).Reason);
        Assert.Single(OnSpan(events, BuildEventTypes.ToolExited));
    }

    [Fact]
    public async Task Http_Readiness_Waits_For_A_Success_Status_Not_An_Open_Port()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var refused = 0;
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                ctx.Response.StatusCode = Volatile.Read(ref refused) < 2 ? 503 : 200;
                if (ctx.Response.StatusCode == 503) Interlocked.Increment(ref refused);
                ctx.Response.Close();
            }
        });

        await using var p = await ManagedProcess.StartAsync(Sleep(), Options(Readiness.Http(new Uri($"http://localhost:{port}/health"))));
        Assert.True(Volatile.Read(ref refused) == 2, "a 503 must not count as ready");
        listener.Stop();
    }

    [Fact]
    public async Task Http_Readiness_Reports_The_Last_Status_On_Timeout()
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try { var ctx = await listener.GetContextAsync(); ctx.Response.StatusCode = 404; ctx.Response.Close(); } catch { return; }
            }
        });
        // There is a last status only if a request was answered in time, and on a busy machine half a second is not enough
        // for one (#341). Then it gets more; if the status is just not reported, that ends at the hang guard.
        string message;
        var timeout = TimeSpan.FromMilliseconds(500);
        do
        {
            message = (await Assert.ThrowsAsync<TimeoutException>(() => ManagedProcess.StartAsync(Sleep(600),
                Options(Readiness.Http(new Uri($"http://localhost:{port}/x")), timeout)))).Message;
            timeout *= 4;
        }
        while (message.Contains("(last result: none)", StringComparison.Ordinal) && timeout < HangWatch.Guard);
        Assert.True(message.Contains("HTTP 404", StringComparison.Ordinal), message);
        listener.Stop();
    }

    [Fact]
    public async Task Tcp_Readiness_Waits_For_The_Port()
    {
        var port = FreePort();
        var listener = new TcpListener(IPAddress.Loopback, port);
        // The port opens once a check has found it closed.
        var closed = 0;
        using var readiness = new Observed(Readiness.Tcp("127.0.0.1", port), result =>
        {
            if (!result.IsReady && closed++ == 0) listener.Start();
        });
        try
        {
            await using var p = await ManagedProcess.StartAsync(Sleep(), Options(readiness));
            Assert.True(closed > 0, "a closed port must not count as ready");
        }
        finally { listener.Stop(); }
    }

    private sealed class Observed(Readiness inner, Action<ReadinessResult> onResult) : Readiness
    {
        public override string Description => inner.Description;

        public override async Task<ReadinessResult> CheckAsync(CancellationToken cancellationToken)
        {
            var result = await inner.CheckAsync(cancellationToken);
            onResult(result);
            return result;
        }

        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
    }

    [Fact]
    public async Task No_Readiness_Means_Ready_Once_Started()
    {
        await using var p = await ManagedProcess.StartAsync(Sleep(), Options(readiness: null));
        Assert.False(p.HasExited);
    }

    [Fact]
    public async Task Concurrent_Stops_All_Wait_For_The_Tree_To_Be_Dead()
    {
        var p = await ManagedProcess.StartAsync(ReadyThenSleep(), Options(SaysReady()));
        using var go = new ManualResetEventSlim();
        var others = Enumerable.Range(0, 3).Select(_ => Task.Run(() => { go.Wait(); p.Dispose(); })).ToArray();
        go.Set();
        p.Dispose();
        Assert.True(p.HasExited);
        Assert.False(IsAlive(p.Pid));
        await Task.WhenAll(others);
        Assert.Equal(ServiceStopReason.Requested, p.StopReason);
        p.Dispose(); // still idempotent
    }

    [Fact]
    public async Task Async_And_Sync_Stops_Together_Record_One_Stop()
    {
        var (_, events) = RunBuild(async ct =>
        {
            var p = await ManagedProcess.StartAsync(ReadyThenSleep(), Options(SaysReady()), ct);
            var stops = new[]
            {
                p.DisposeAsync().AsTask(),
                p.DisposeAsync().AsTask(),
                Task.Run(() => p.Dispose()),
            };
            await HangWatch.Within(Task.WhenAll(stops));
            Assert.True(p.HasExited);
            Assert.False(IsAlive(p.Pid));
            await HangWatch.Within(p.WaitForExitAsync(ct)); // already complete
        });
        Assert.Single(OnSpan(events, BuildEventTypes.ServiceStopped));
        Assert.Single(OnSpan(events, BuildEventTypes.ToolExited));
    }

    [Fact]
    public async Task The_Whole_Tree_Is_Killed()
    {
        if (Windows) return;
        using var temp = new Tamp.Tests.TempDirectory();
        var pidFile = temp.File("grandchild.pid");
        var p = await ManagedProcess.StartAsync(
            Shell($"sleep 600 & echo $! > '{pidFile}'; echo ready; wait", ""), Options(SaysReady()));
        var grandchild = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(IsAlive(grandchild));
        await p.DisposeAsync();
        Assert.True(BuildCancellationTests.WaitUntil(() => !IsAlive(grandchild), HangWatch.Guard), "the service's own child must die too");
    }

    [Fact]
    public void Exiting_On_Its_Own_After_Ready_Is_Recorded_At_Once()
    {
        // It exits when it is told to, so not before it has been seen ready.
        using var temp = new Tamp.Tests.TempDirectory();
        var go = temp.File("go");
        var script = temp.File("service.cmd");
        File.WriteAllText(script, $"@echo off\r\necho ready\r\n:wait\r\nif exist \"{go}\" exit 4\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n");
        var (_, events) = RunBuild(async ct =>
        {
            var p = await ManagedProcess.StartAsync(
                Shell($"echo ready; while [ ! -e '{go}' ]; do sleep 1; done; exit 4", script), Options(SaysReady()), ct);
            File.WriteAllText(go, "");
            await HangWatch.Within(p.WaitForExitAsync(ct));
            Assert.True(p.HasExited);
            Assert.Equal(4, p.ExitCode);
            Assert.Equal(ServiceStopReason.Exited, p.StopReason);
            p.Dispose(); // nothing more to record
        });
        var stopped = OnSpan(events, BuildEventTypes.ServiceStopped).Single();
        Assert.Equal(ServiceStopReason.Exited, ((ServiceStoppedPayload)stopped.Payload).Reason);
        Assert.Equal(4, ((ToolExitedPayload)OnSpan(events, BuildEventTypes.ToolExited).Single().Payload).ExitCode);
    }

    [Fact]
    public void An_Interrupt_Stops_It_At_Once_With_Reason_Signal()
    {
        int pid = 0;
        // The shutdown timeout is how long it waits for the killed process to be gone, and a slow runner has needed
        // more than the 10 s default (#316). A service that nothing killed would end with reason "exited".
        var options = Options(SaysReady(), BuildCancellationTests.HangGuard, shutdownTimeout: BuildCancellationTests.HangGuard);
        var (result, events) = RunBuild(async ct =>
        {
            var p = await ManagedProcess.StartAsync(ReadyThenSleep(120), options, ct);
            pid = p.Pid;
            BuildCancellationTests.Interrupt();
            Assert.True(p.HasExited, "the build token's cancellation stops it before the target resumes");
            await Task.Delay(Timeout.Infinite, ct);
        });
        Assert.Equal(130, result.ExitCode);
        Assert.False(IsAlive(pid));
        Assert.Equal(ServiceStopReason.Signal, ((ServiceStoppedPayload)OnSpan(events, BuildEventTypes.ServiceStopped).Single().Payload).Reason);
    }

    // #295: the service's root process exits by itself and leaves a child that holds its output open. The exit is still
    // being recorded (it waits for the output) when the interrupt arrives, on another thread.
    [Fact]
    public void An_Interrupt_Is_Not_Held_Up_By_What_An_Exited_Service_Left_Behind()
    {
        using var holder = new BuildCancellationTests.OutputHolder();
        using var timeline = new BuildCancellationTests.Timeline { Holder = holder };
        // The root stays until it is told to go, so that it can't exit before a slow runner has seen it ready.
        var plan = holder.Plan(
            $"{BuildCancellationTests.OutputHolder.Start}\r\necho ready\r\nfor /l %%i in (1,1,120) do (\r\n  if exist go exit 0\r\n  ping -n 2 127.0.0.1 >nul\r\n)\r\nexit 9",
            $"{BuildCancellationTests.OutputHolder.Start}\necho ready\ni=0\nwhile [ $i -lt 120 ]; do [ -e go ] && exit 0; sleep 1; i=$((i+1)); done\nexit 9");
        ManagedProcess? service = null;
        // An interrupt that waits for the stop being recorded gives up only after the shutdown timeout. That is made so
        // long here that "it took less" is no statement about the speed of the machine.
        var options = Options(SaysReady(), BuildCancellationTests.HangGuard, shutdownTimeout: BuildCancellationTests.HangGuard);
        TimeSpan? interruptTook = null;
        LambdaBuild.Body = async ct =>
        {
            service = await ManagedProcess.StartAsync(plan, options, ct);
            holder.WaitForStart();
            timeline.Mark("service ready");
            holder.Create("go");
            timeline.Check(BuildCancellationTests.WaitUntil(() => service.IsStopping, BuildCancellationTests.HangGuard), "the root exits by itself");
            timeline.Mark("exit being recorded, interrupt sent");
            var clock = Stopwatch.StartNew();
            BuildCancellationTests.Interrupt();
            timeline.Mark("interrupt handled");
            interruptTook = clock.Elapsed;
            await Task.Delay(Timeout.Infinite, ct);
        };
        LambdaBuild.Second = _ => Task.CompletedTask;
        var (result, events) = BuildCancellationTests.RunWithProcess(new LambdaBuild(), nameof(LambdaBuild.Next), timeline);

        timeline.CheckDidNotWaitForHolder();
        timeline.Check(interruptTook < options.ShutdownTimeout, $"the interrupt does not wait out the shutdown timeout, took {interruptTook}");
        timeline.CheckCancelled(result, events, nameof(LambdaBuild.First));
        var stops = OnSpan(events, BuildEventTypes.ServiceStopped).Select(e => ((ServiceStoppedPayload)e.Payload).Reason).ToList();
        timeline.Check(stops.SequenceEqual(new[] { ServiceStopReason.Exited }), $"one stop, reason exited; got [{string.Join(", ", stops)}]");
        timeline.Check(service!.ExitCode == 0, $"service exit code 0, was {service.ExitCode}");
    }

    [Fact]
    public async Task Exiting_Before_Ready_Is_Reported_While_A_Child_Still_Holds_The_Output()
    {
        using var holder = new BuildCancellationTests.OutputHolder();
        var plan = holder.Plan($"{BuildCancellationTests.OutputHolder.Start}\r\nexit 3", $"{BuildCancellationTests.OutputHolder.Start}\nexit 3");
        // The child is there until the test ends, so this returns only if the start doesn't wait for it. The bound is
        // a hang guard, and shorter than the five minutes after which the child ends by itself.
        var start = Task.Run(() => ManagedProcess.StartAsync(plan, Options(Readiness.When(_ => Task.FromResult(false), "never"), BuildCancellationTests.HangGuard)));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => HangWatch.Within(start));
        Assert.True(ex.Message.Contains("exited with code 3", StringComparison.Ordinal), ex.Message);
    }

    [Fact]
    public void A_Service_Can_Serve_Later_Targets_And_Is_Stopped_When_The_Build_Ends()
    {
        ManagedProcess? kept = null;
        var (result, events) = RunBuild(
            async ct => { kept = await ManagedProcess.StartAsync(ReadyThenSleep(), Options(SaysReady()), ct); },
            _ => { Assert.False(kept!.HasExited, "still running in the next target"); return Task.CompletedTask; });
        Assert.Equal(0, result.ExitCode);
        Assert.True(kept!.HasExited);
        Assert.Equal(ServiceStopReason.Requested, kept.StopReason);

        // Its stop is on the stream, parented to the target that started it, before build.finished.
        var types = events.Select(e => e.Type).ToList();
        Assert.True(types.IndexOf(BuildEventTypes.ServiceStopped) < types.LastIndexOf(BuildEventTypes.BuildFinished));
        var first = events.Single(e => e.Type == BuildEventTypes.TargetStarted && e.TargetId == nameof(LambdaBuild.First));
        Assert.Equal(first.SpanId, OnSpan(events, BuildEventTypes.ServiceStopped).Single().ParentSpanId);
    }

    [Fact]
    public async Task Graceful_Stop_Sends_SIGTERM_First()
    {
        if (Windows) return;
        var p = await ManagedProcess.StartAsync(
            Shell("trap 'echo bye; exit 0' TERM; echo ready; while true; do sleep 0.1; done", ""),
            new ManagedProcessOptions
            {
                Kind = "graceful",
                Readiness = SaysReady(),
                GracefulStopTimeout = HangWatch.Guard,
                Output = TextWriter.Null,
            });
        await p.DisposeAsync();
        Assert.Equal(0, p.ExitCode);
        Assert.Contains("bye", p.Tail);
    }

    [Fact]
    public async Task Outside_A_Build_It_Works_Without_Events()
    {
        Assert.False(BuildEvents.IsActive);
        var output = new StringWriter();
        var p = await ManagedProcess.StartAsync(ReadyThenSleep(), new ManagedProcessOptions
        {
            Kind = "standalone",
            Readiness = SaysReady(),
            PollInterval = TimeSpan.FromMilliseconds(50),
            Output = output,
        });
        await p.DisposeAsync();
        Assert.Contains("ready", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("ready", p.Tail.First(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Options_Are_Validated()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => ManagedProcess.StartAsync(Sleep(), new ManagedProcessOptions { Kind = " " }));
        await Assert.ThrowsAsync<ArgumentException>(() => ManagedProcess.StartAsync(Sleep(), new ManagedProcessOptions { Kind = "k", ReadyTimeout = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentException>(() => ManagedProcess.StartAsync(Sleep(), new ManagedProcessOptions { Kind = "k", GracefulStopTimeout = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentException>(() => Readiness.Http(new Uri("ftp://localhost/")));
        Assert.Throws<ArgumentOutOfRangeException>(() => Readiness.Tcp("localhost", 0));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("dev.localhost", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("contoso.com", false)]
    [InlineData("localhost.contoso.com", false)]
    public void Loopback_Hosts(string host, bool expected) => Assert.Equal(expected, Readiness.IsLoopbackHost(host));

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    // Alive and not a zombie (containers whose PID 1 doesn't reap leave killed orphans as zombies).
    private static bool IsAlive(int pid)
    {
        if (!BuildCancellationTests.IsRunning(pid)) return false;
        if (!OperatingSystem.IsLinux()) return true;
        try { return File.ReadAllText($"/proc/{pid}/stat").Split(' ')[2] != "Z"; }
        catch (IOException) { return false; }
    }
}

/// <summary>Keeps <see cref="ManagedProcessTests"/> from running in parallel with the rest of the suite.</summary>
[CollectionDefinition(nameof(ManagedProcessTests), DisableParallelization = true)]
public sealed class ManagedProcessCollection;
