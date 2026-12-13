using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DumbTrader.Services;
using DumbTrader.ViewModels;
using DumbTrader.Views;

internal static class MarketDataRotationChecks
{
    internal static Task RunAsync(string folder, bool realTime)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await RunCoreAsync(folder,realTime); done.SetResult(); }
                catch (Exception error) { done.SetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        owner.SetApartmentState(ApartmentState.STA);
        owner.Start();
        return done.Task;
    }

    private static async Task RunCoreAsync(string folder,bool realTime)
    {
        var close = new DateTimeOffset(2026,12,11,6,30,0,TimeSpan.Zero);
        var sunday = close.AddDays(2);
        var clock = new MarketDataChecks.Clock(sunday);
        var factory = new MarketDataChecks.Factory(Path.Combine(folder,"market.db"));
        using (var db = factory.CreateDbContext()) db.EnsureCreatedAndExtended();
        var store = new MarketDataStore(factory);
        var scheduler = new XingTrQuerySchedulerService();
        using var service = new MarketDataService(store,new(factory),clock,scheduler:scheduler);
        using var tape = new MonitoringTape(clock:clock);
        var data = new MonitoringData(tape,factory:factory,marketData:service);
        var supervisorStore = new SupervisorStore(Path.Combine(folder,"decisions.db"));
        var catalog = new SupervisorCatalog(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor"));
        using var supervisor = new MarketSupervisor(null!,null!,supervisorStore,catalog,clock,new LoggingService());
        var manual = new MonitoringMarket("Stock",supervisor.Monitoring,data,()=>{});
        manual.Main="시장 지수"; manual.Lower="업종 대비 강도"; manual.Aux="외국인";
        var board = new MonitoringMarket("Stock",supervisor.Monitoring,data,()=>{},preview:true);
        var items = Enumerable.Range(100000,203).Select(i=>new SupervisorInstrument("Stock/KOSPI/"+i,
            "Stock",i.ToString(),"테스트","KOSPI",null)).ToArray();
        var scan = new SupervisorUniverse(items.ToDictionary(i=>i.Id),items.Select(i=>
            new SupervisorCandidate(i,100,null,null)).ToArray(),"fixture") { ScannedAt=sunday };
        var token=CancellationToken.None;
        await Task.Run(async () =>
        {
            for (int i=0;i<items.Length;i++)
            {
                MonitoringPoint[] Series(int offset) => Enumerable.Range(0,90).Select(n=>new MonitoringPoint(
                    close.AddMinutes(n-89),offset+n,close)).ToArray();
                await service.RecordResearchAsync(items[i],new(items[i].Id,1) {
                    Index=i==0 ? Series(2400) : [], InvestorForeign=i==0 ? Series(200) : [],
                    RelativeStrength=Series(i) },null,()=>true,token);
            }
        });
        var chart = new MonitoringChart();
        var size = new Size(960,480);
        var bitmap = new RenderTargetBitmap(960,480,96,96,PixelFormats.Pbgra32);
        var elapsed=Stopwatch.StartNew();
        var times=new List<double>();
        for (int step=0;step<406;step++)
        {
            var delay = TimeSpan.FromSeconds(step*5)-elapsed.Elapsed;
            if (realTime && delay>TimeSpan.Zero) await Task.Delay(delay);
            clock.Now=sunday.AddSeconds(step*5);
            var sw=Stopwatch.StartNew();
            board.RotateFrom(manual,scan,clock.Now,step==0,step!=0);
            var index=step%203;
            for (;;)
            {
                board.Tick(clock.Now,token);
                var plot=board.Plot;
                if (board.Item?.Id!=items[index].Id) throw new Exception("unexpected rotated symbol");
                if (plot?.Panels.All(p=>p.Historical && p.Points.Length==90)==true)
                {
                    if (plot.Panels[1].Points[0].Value!=index) throw new Exception("late chart from previous target");
                    chart.Plot=plot;
                    chart.Measure(size); chart.Arrange(new Rect(size)); chart.UpdateLayout();
                    bitmap.Clear(); bitmap.Render(chart);
                    times.Add(sw.Elapsed.TotalMilliseconds);
                    break;
                }
                if (sw.Elapsed>TimeSpan.FromSeconds(5)) throw new TimeoutException("no valid plot at "+step);
                await Task.Delay(realTime ? 250 : 10);
            }
            if (step%203==202 || step==0)
                Console.WriteLine($"step {step+1}, first {times[0]:F1}ms, P95 {times.Order().ElementAt((int)((times.Count-1)*.95)):F1}ms, working set {Environment.WorkingSet/1048576d:F1}MB, TR {scheduler.Transmissions}");
        }
        board.Stop();
        if (scheduler.Transmissions!=0 || times.Order().ElementAt(385)>500)
            throw new Exception("rolling chart acceptance failed");
    }
}
