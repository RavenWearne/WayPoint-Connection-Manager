namespace WayPoint.App;

/// <summary>Deterministic scheduler hooks for exercising asynchronous tree searches without sleeps or a WPF message loop.</summary>
internal sealed record ConnectionTreeSearchTestHooks(
    Func<TimeSpan, CancellationToken, Task> DelayAsync,
    Func<string, Action, CancellationToken, Task> PublishAsync);
