# TAMP003 — `async` lambda passed to `Executes(Action)`

> Canonical URL: <https://github.com/tamp-build/tamp/blob/main/docs/analyzers/TAMP003.md>

**Default severity: warning.** An `async` lambda with an `await` in it is passed to a method named `Executes`, and the parameter it is passed to is an `Action`. It becomes `async void`: control returns at the first `await`, nobody waits for the rest, and an exception in it is not reported as a failed target.

## Example

```csharp
Target Probe => _ => _
    .Executes(async () => { await HttpProbe.GetAsync("https://example.com"); });
```

With Tamp.Core 1.5.0 or later this is **correct** and not reported: the lambda is passed to `Executes(Func<Task>)`, and the target ends when the work has.

You see the warning when the only `Executes` that fits takes an `Action`: with a Tamp.Core older than 1.5.0, or with a method of your own.

```csharp
static ITargetDefinition Executes(ITargetDefinition t, Action body) => t.Executes(body);

Target Probe => _ => Executes(_, async () => { await Work(); });   // a helper of your own
```

The rule compares each argument with the parameter at the same position.

## The fix

- Update Tamp.Core to 1.5.0 or later.
- In a method of your own, take a `Func<Task>`, or add an overload that does.
- To stop the work when the build is cancelled, use the overload that passes a token: `.Executes(async ct => { await Work(ct); })`.

Do not wait inside a synchronous lambda with `.Result` or `.Wait()` instead: an exception then arrives wrapped in an `AggregateException`.
