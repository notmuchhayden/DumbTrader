using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using DumbTrader.Models;

namespace DumbTrader.Services;

// Simulation only. No broker, account, allocation, or live order dependencies.
internal sealed class MinutePaper
{
    internal const decimal RoundTripPercent=0.20m;
    internal sealed record Result(string Event,string Reason,decimal? Price=null,decimal? NetPercent=null);
    private SupervisorScriptOrder? pending;
    private decimal entry,stop,trail;
    private DateTimeOffset? last;
    internal bool Active => pending!=null || entry>0;
    internal DateTimeOffset? Last => last;

    internal async Task<Result?> StepAsync(SupervisorCatalog catalog,SupervisorAssignment strategy,
        SupervisorInstrument item,SupervisorBar[] bars,SupervisorBook? book,DateTimeOffset now,CancellationToken token)
    {
        if (bars.Length==0 || bars[^1].ClosedAt>now || bars[^1].ClosedAt<=last) return null;
        var bar=bars[^1];
        bool gap=last.HasValue && bar.ClosedAt!=last.Value.AddMinutes(1);
        last=bar.ClosedAt;
        if (gap && Active || now-bar.ClosedAt>=TimeSpan.FromMinutes(1) || bar.Volume<=0)
        {
            entry=0;
            pending=null;
            return new("incomplete","연속봉·수신 시각 확인 불가, 손익 집계 제외");
        }
        // A limit is observable for one following close. Do not assume that
        // earlier intrabar touches occurred after the signal arrived.
        if (pending is { } order)
        {
            pending=null;
            if (bar.Close>order.LimitPrice) return new("expired","다음 종가가 매수 지정가 초과");
            entry=order.LimitPrice;
            stop=order.StopLossPrice??0;
            trail=order.TrailingStopPercent??0;
            if (bar.Close<=stop) return Exit(bar.Close,"체결 시점 보호선 이탈");
            return new("fill","다음 종가 기준 가상 매수",entry);
        }
        if (entry>0 && bar.Low<=stop) return Exit(Math.Min(bar.Open,stop),"보호선 이탈");
        var valid=book!=null && book.Recent(now) && book.AsOfUtc<=now && book.ReceivedUtc<=now;
        var held=entry>0 ? 1 : 0;
        var input=new SupervisorScriptInput(bars,bar.Close,SupervisorOrderRules.StockTick(bar.Close,item.IsEtf),
            held,0,held,0,0,entry,held==0,false)
        {
            Market="Stock",Symbol=item.Symbol,BestBid=valid ? book!.Bid??0 : 0,BestAsk=valid ? book!.Ask??0 : 0
        };
        var signal=await catalog.EvaluateAsync(strategy,input,token).ConfigureAwait(false);
        if (entry>0)
        {
            if (signal?.Side==SupervisorOrderSide.Sell) return Exit(bar.Close,"전략 청산 종가");
            if (trail>0) stop=Math.Max(stop,bar.High*(1-trail/100));
            return new("holding","보유 관찰",entry);
        }
        if (signal?.Side!=SupervisorOrderSide.Buy) return new("wait",input.EntryWaitReason??"진입 조건 대기");
        pending=signal;
        return new("signal","다음 1분 종가 확인 대기",signal.LimitPrice);
    }

    private Result Exit(decimal price,string reason)
    {
        var net=(price/entry-1)*100-RoundTripPercent;
        entry=0;
        return new("exit",reason,price,net);
    }
}

internal sealed partial class MarketSupervisor
{
    private readonly Channel<(Settings Config,string Symbol,SupervisorBar Bar)> _paperMinutes =
        Channel.CreateBounded<(Settings,string,SupervisorBar)>(new BoundedChannelOptions(512)
            { FullMode=BoundedChannelFullMode.DropOldest,SingleReader=true });

    private async Task ObserveMinuteStrategyAsync(CancellationToken token)
    {
        var feed=_feedCoordinator!;
        var data=_calendar!;
        var states=new Dictionary<string,MinutePaper>();
        var studies=new Dictionary<string,StockStopStudy>();
        AnalysisRun? session=null;
        SupervisorAssignment? strategy=null;
        var directory=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DumbTrader","supervisor");
        await foreach(var (config,symbol,bar) in _paperMinutes.Reader.ReadAllAsync(token))
        {
            try
            {
                if (!IsAnalysisCurrent(config) || config.Epoch is not long epoch || epoch!=data.Epoch ||
                    !config.Accounts.Any(a=>a.Market=="Stock") || _market?.IsManual("Stock",symbol)==true) continue;
                if (config.Analysis!=session)
                {
                    states.Clear();
                    studies.Clear();
                    session=config.Analysis;
                    strategy=null;
                }
                var item=feed.AnalysisTargets("Stock").FirstOrDefault(i=>i.Symbol==symbol);
                if (item==null && !states.ContainsKey(symbol)) continue;
                item??=LatestScan?.Instruments.Values.FirstOrDefault(i=>i.Market=="Stock" && i.Symbol==symbol);
                if (item==null || IsManual(item)) continue;
                var now=_clock.GetUtcNow();
                if (bar.ClosedAt>now || !StockScanAllowed(now,false)) continue;
                if (!states.TryGetValue(symbol,out var paper)) states[symbol]=paper=new();
                strategy??=await _catalog.AssignAsync("paper","paper",_catalog.Strategies["minute-breakout"],now,token).ConfigureAwait(false);
                var book=feed.AnalysisBook(item,epoch);
                var bars=feed.AnalysisBars(item,1,epoch,now).Where(b=>b.ClosedAt<=bar.ClosedAt).TakeLast(15).ToArray();
                if (bars.Length<15 || bars[0].ClosedAt!=bar.ClosedAt.AddMinutes(-14))
                {
                    var stored=await data.GetBarsAsync(new(item,1,15),new(MarketUse.LocalOnly,now),token).ConfigureAwait(false);
                    bars=bars.Concat(stored.Items.Where(b=>b.Valid && b.ReceivedUtc<=now && b.ClosedUtc<=bar.ClosedAt)
                        .Select(b=>new SupervisorBar(b.ClosedUtc,b.Open,b.High,b.Low,b.Close,b.Volume)))
                        .DistinctBy(b=>b.ClosedAt).OrderBy(b=>b.ClosedAt).TakeLast(15).ToArray();
                }
                if (!IsAnalysisCurrent(config) || data.Epoch!=epoch || bars.LastOrDefault()?.ClosedAt!=bar.ClosedAt) continue;
                var original=bars.TakeLast(11).ToArray();
                var result=await paper.StepAsync(_catalog,strategy,item,original,book,now,token).ConfigureAwait(false);
                if (result==null || !IsAnalysisCurrent(config)) continue;
                Directory.CreateDirectory(directory);
                var day=MarketTime.KoreaDay(now);
                var line=JsonSerializer.Serialize(new { at=now, instrument=item.Id, bar=bar.ClosedAt, count=original.Length,
                    strategy=strategy.StrategyId,hash=strategy.SourceHash,simulation=true,costPercent=MinutePaper.RoundTripPercent,
                    result.Event,result.Reason,result.Price,result.NetPercent },JsonSerializerOptions.Web);
                await File.AppendAllTextAsync(Path.Combine(directory,$"minute-paper-{day:yyyyMMdd}.jsonl"),line+Environment.NewLine,token).ConfigureAwait(false);
                // Independent shadow accounts. Do not let study failure discard the original paper position.
                try
                {
                    if (now-bar.ClosedAt>=TimeSpan.FromMinutes(1) || bar.Volume<=0)
                    { studies.Remove(symbol); continue; }
                    if (!studies.TryGetValue(symbol,out var study)) studies[symbol]=study=new();
                    var tick=SupervisorOrderRules.StockTick(bar.Close,item.IsEtf);
                    bool valid=book!=null && book.Recent(now) && book.AsOfUtc<=now && book.ReceivedUtc<=now;
                    var bid=valid?book!.Bid??0:0;
                    var ask=valid?book!.Ask??0:0;
                    SupervisorScriptInput Input(int held)=>new(original,bar.Close,tick,held,0,held,0,0,
                        held*bar.Close,held==0,false){Market="Stock",Symbol=symbol,BestBid=bid,BestAsk=ask};
                    var buy=bid>0 && ask>=bid && bars.Length==15
                        ? await _catalog.EvaluateAsync(strategy,Input(0),token).ConfigureAwait(false) : null;
                    var sell=study.Holding &&
                        (await _catalog.EvaluateAsync(strategy,Input(1),token).ConfigureAwait(false))?.Side==SupervisorOrderSide.Sell;
                    if (!IsAnalysisCurrent(config) || data.Epoch!=epoch) continue;
                    var events=study.Step(bars,buy,sell,tick,ask-bid,observeClose:true);
                    if (events.Count==0) continue;
                    var report=JsonSerializer.Serialize(new {at=now,instrument=item.Id,bar=bar.ClosedAt,
                        strategy=strategy.StrategyId,hash=strategy.SourceHash,simulation=true,
                        costPercent=MinutePaper.RoundTripPercent,bid,ask,tick,events},JsonSerializerOptions.Web);
                    await File.AppendAllTextAsync(Path.Combine(directory,$"stop-study-{day:yyyyMMdd}.jsonl"),
                        report+Environment.NewLine,token).ConfigureAwait(false);
                }
                catch(Exception ex) when(!token.IsCancellationRequested)
                {
                    studies.Remove(symbol);
                    XingDiagnostics.Write($"stop_study_error type={ex.GetType().Name}");
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested) { return; }
            catch(Exception ex)
            {
                states.Remove(symbol);
                XingDiagnostics.Write($"minute_paper_error type={ex.GetType().Name}");
            }
        }
    }
}
