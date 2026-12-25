using System;
using System.Threading;
using System.Threading.Tasks;

namespace GraphiteCompanion.Services;

public sealed class MonitoringService : IAsyncDisposable
{
    private readonly SemaphoreSlim lifecycle=new(1,1);
    private CancellationTokenSource? cancellation;
    private Task? loop;
    private volatile MetricRequest request=new();
    public event Action<MetricSnapshot>? Updated;
    public bool Running=>cancellation is {IsCancellationRequested:false}&&loop is {IsCompleted:false};
    public void Configure(MetricRequest value)=>request=value with {IntervalMs=Math.Clamp(value.IntervalMs,250,5000)};
    private bool desired, disposed;
    private Task? draining;
    public Task SetActiveAsync(bool active) => ChangeState(active, false);

    private async Task ChangeState(bool active, bool dispose)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed |= dispose;
            desired = active && !disposed;
            if (!desired && cancellation != null)
            {
                cancellation.Cancel();
                if (loop != null) await Task.WhenAny(loop, Task.Delay(2500)).ConfigureAwait(false);
            }
            Reconcile();
        }
        finally { lifecycle.Release(); }
    }

    private void Reconcile()
    {
        if (loop is { IsCompleted: true })
        {
            cancellation?.Dispose();
            cancellation = null;
            loop = null;
        }
        if (!desired) return;
        if (cancellation == null)
        {
            cancellation = new();
            var token = cancellation.Token;
            loop = Task.Run(() => Run(token));
        }
        else if (cancellation.IsCancellationRequested && loop != null && draining != loop)
        {
            draining = loop;
            _ = ResumeAfterStop(loop);
        }
    }

    private async Task ResumeAfterStop(Task previous)
    {
        try { await previous.ConfigureAwait(false); } catch { /* Run reports sensor failures. */ }
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (draining == previous) draining = null;
            if (loop == previous) Reconcile();
        }
        finally { lifecycle.Release(); }
    }
    private async Task Run(CancellationToken token)
    {
        try
        {
            using var sampler=new HardwareSampler();
            while(!token.IsCancellationRequested)
            {
                long started=System.Diagnostics.Stopwatch.GetTimestamp();var snapshot=sampler.Read(request);snapshot=snapshot with{CollectionDurationMs=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds};if(!token.IsCancellationRequested)Updated?.Invoke(snapshot);
                await Task.Delay(request.IntervalMs,token);
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){if(!token.IsCancellationRequested)Updated?.Invoke(new(DateTime.UtcNow,new(),"Мониторинг недоступен: "+ex.Message));}
    }
    public async ValueTask DisposeAsync()=>await ChangeState(false, true);
}
