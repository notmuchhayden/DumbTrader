using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using DumbTrader.Services;

internal static class XingWorkerChecks
{
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long GetTimestamp() => Seconds;
        public override long TimestampFrequency => 1;
    }

    internal static void Run()
    {
        var clock = new Clock();
        var guard = new XingConnectionGuard(clock);
        guard.Session(true);
        var generation = guard.Generation;
        guard.Finish(generation, Guid.NewGuid(), true, false);
        Check(guard.Allow(generation, false), "single timeout");
        guard.Finish(generation, Guid.NewGuid(), true, false);
        var next = guard.Generation;
        Check(generation != next && !guard.Allow(next, false), "pause");
        clock.Seconds = 5;
        var probe = Guid.NewGuid();
        Check(!guard.Allow(next, true) && guard.Allow(next, false, probe) && !guard.Allow(next, false), "single read probe");
        guard.Finish(next, probe, true, false);
        clock.Seconds = 14;
        Check(!guard.Allow(guard.Generation, false), "backoff");
        clock.Seconds++;
        Check(guard.Allow(guard.Generation, false, probe), "new probe");
        guard.Finish(guard.Generation, probe, false, true);
        Check(!guard.Allow(generation, true) && guard.Allow(guard.Generation, true), "old state invalidated");
        guard.Session(false);
        Check(!guard.Allow(guard.Generation, false), "offline");
        Console.WriteLine("Xing pause, single probe, backoff and generation checks passed.");

        var queue = new XingTrQuerySchedulerService(clock);
        var owner = new object();
        using var started = new ManualResetEventSlim();
        Check(queue.Enqueue("t8412",owner,()=> { started.Set(); return 0; },priority:XingRequestPriority.Research)
            && started.Wait(TimeSpan.FromSeconds(4)), "initial chart request");
        using var cancel = new CancellationTokenSource();
        for (int i=0;i<4;i++)
            Check(queue.Enqueue("t8412",new object(),()=>0,priority:XingRequestPriority.Research,
                cancellationToken:cancel.Token), "bounded pending research");
        Check(!queue.Enqueue("t8412",new object(),()=>0,priority:XingRequestPriority.Research), "chart backlog cap");
        clock.Seconds+=7;
        cancel.Cancel();
        Check(queue.ChartPaused && queue.BarPreparationBudget("t8412",0,TimeSpan.Zero)==TimeSpan.Zero &&
            !queue.Enqueue("t8412",new object(),()=>0,priority:XingRequestPriority.Research),"chart-only cooldown");
        queue.Complete("t8412",owner);
        using var urgent = new ManualResetEventSlim();
        var account = new object();
        Check(queue.Enqueue("t0425",account,()=> { urgent.Set(); return 0; },priority:XingRequestPriority.Account)
            && urgent.Wait(TimeSpan.FromSeconds(4)), "account query during chart cooldown");
        queue.Complete("t0425",account);
        clock.Seconds+=20;
        Check(!queue.ChartPaused,"resume after chart cooldown");
        Console.WriteLine("Chart queue cap, stall isolation, account priority and cooldown passed.");

        var dispatcher = Dispatcher.CurrentDispatcher;
        var lost = false;
        var frame = new DispatcherFrame();
        using var bridge = new XingBridge(Path.Combine(AppContext.BaseDirectory,"DumbTrader.exe"),dispatcher,()=>
        {
            lost = true;
            frame.Continue = false;
        });
        var session = bridge.Create<IXASessionService>("session");
        var disconnected = false;
        session.AddDisconnectEventHandler(()=>disconnected=true);
        Check(!session.IsConnected && XingBridge.Host(session)==null,"worker must start offline");
        using var worker = Process.GetProcessById(bridge.Call(0, "ping").GetInt32());
        const uint userObjects = 1;
        var baseline = GetGuiResources(worker.Handle, userObjects);
        var query = bridge.Create<IXAQueryService>("query");
        Check(query.LoadFromResFile(Path.Combine(AppContext.BaseDirectory,"Res","t1101.res")), "load t1101");
        query.SetFieldData("t1101InBlock","shcode",0,"005930");
        Check(query.GetTrCode()=="t1101","query IPC");
        Check(((XingProxy)query).RateCounters("t1101").SequenceEqual(new[] {
            query.GetTRCountPerSec("t1101"), query.GetTRCountBaseSec("t1101"),
            query.GetTRCountRequest("t1101"), query.GetTRCountLimit("t1101") }), "counter IPC");
        ((IDisposable)query).Dispose();
        var feed = bridge.Create<IXARealService>("real");
        var path = XingTrInventory.FeedPath("OVC","symbol","symbol");
        Check(feed.LoadFromResFile(path) && XingWorker.RealFields(path).Contains("cgubun"),"OVC schema");
        ((IDisposable)feed).Dispose();
        // A leaked XAQuery sink or finalizer-only XAReal leaves native USER objects
        // receiving broadcast messages after the client has dropped its proxy.
        for (int i = 0; i < 128; i++)
        {
            using var read = (IDisposable)bridge.Create<IXAQueryService>("query");
            using var real = (IDisposable)bridge.Create<IXARealService>("real");
        }
        var after = GetGuiResources(worker.Handle, userObjects);
        Check(baseline > 0 && after > 0 && after <= baseline + 2, $"worker USER objects {baseline} -> {after}");
        Console.WriteLine($"Offline x86 worker, counter IPC and 128 release cycles passed. USER objects {baseline} -> {after}.");
        // Close only this fixture's private pipe, without connecting or starting any requests.
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_,_)=>frame.Continue=false;
        timeout.Start();
        bridge.CloseInput();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        Check(lost && disconnected && bridge.Closed && !session.IsConnected,"worker failure did not invalidate session");
        Console.WriteLine("Worker loss invalidated session and left desktop dispatcher running.");
    }

}
