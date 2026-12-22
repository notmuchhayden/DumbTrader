using DumbTrader.Models;

namespace DumbTrader.Services;

// Counterfactual positions only. No broker interface or order submission path.
// Use the same closed stock minutes and common strategy opportunities for every arm.
internal sealed class StockStopStudy
{
    internal sealed record Policy(string Name,decimal Activation=0,int Confirm=0,bool Adaptive=false,bool ThreeTicks=false);
    internal static readonly Policy[] Policies=[
        new("original"),new("three-ticks",ThreeTicks:true),new("adaptive",Adaptive:true),
        new("trail-0.5",0.5m),new("trail-1",1m),new("trail-1.5",1.5m),
        new("confirm-1",1m,1),new("confirm-3",1m,3),new("confirm-5",1m,5)];
    internal sealed record Observation(string Policy,string Event,decimal Price,decimal InitialStop,
        decimal SizeRatio,decimal? NetPercent=null,string? Reason=null);
    private sealed class Arm(Policy policy)
    {
        internal Policy Rule=policy;
        internal decimal Entry, Hard, Peak, Trail, Ratio;
        internal bool Pending;
        internal string? Sell;
        internal DateTimeOffset Entered;
    }
    private readonly Arm[] arms=Policies.Select(p=>new Arm(p)).ToArray();
    private DateTimeOffset? last;
    internal bool Holding=>arms.Any(a=>a.Entry>0 && !a.Pending);

    internal static decimal Distance(IReadOnlyList<SupervisorBar> bars,decimal tick,decimal spread)
    {
        if (bars.Count<15 || tick<=0 || spread<0) return 0;
        decimal total=0;
        for(int i=bars.Count-14;i<bars.Count;i++)
        {
            var b=bars[i];
            var previous=bars[i-1];
            if (b.ClosedAt!=previous.ClosedAt.AddMinutes(1) || b.Volume<=0 || previous.Volume<=0 ||
                b.High<b.Low || b.Low<=0) return 0;
            total+=Math.Max(b.High,previous.Close)-Math.Min(b.Low,previous.Close);
        }
        var support=bars[^1].Close-bars.TakeLast(3).Min(b=>b.Low);
        var risk=Math.Max(Math.Max(3*tick,2*spread),Math.Max(support,total*1.5m/14));
        return Math.Ceiling(risk/tick)*tick;
    }

    internal static bool Confirmed(IReadOnlyList<SupervisorBar> bars,int width)
    {
        if (width==0) return true;
        int end=bars.Count-1-bars[^1].ClosedAt.Minute%width;
        if (end<width-1) return false;
        var first=bars[end-width+1];
        return bars[end].ClosedAt==first.ClosedAt.AddMinutes(width-1) &&
            bars[end].Close>first.Open && bars[^1].Close>=first.Open;
    }

    internal List<Observation> Step(IReadOnlyList<SupervisorBar> bars,SupervisorScriptOrder? buy,bool sell,
        decimal tick,decimal spread,bool final=false,bool observeClose=false)
    {
        List<Observation> events=[];
        if (bars.Count==0 || bars[^1].ClosedAt<=last) return events;
        var b=bars[^1];
        bool gap=last.HasValue && last.Value.AddMinutes(1)!=b.ClosedAt;
        last=b.ClosedAt;
        var distance=buy==null ? 0 : Distance(bars,tick,spread);
        foreach(var a in arms)
        {
            var p=a.Rule;
            void Log(string action,decimal price,string? reason=null,decimal? net=null) =>
                events.Add(new(p.Name,action,price,a.Hard,a.Ratio,net,reason));
            void Close(decimal price,string reason)
            {
                Log("exit",price,reason,(price/a.Entry-1)*100-MinutePaper.RoundTripPercent);
                a.Entry=0; a.Sell=null;
            }
            if (a.Entry>0 && gap)
            {
                Log("incomplete",b.Close,"missing-minute");
                a.Entry=0; a.Sell=null; a.Pending=false;
                continue;
            }
            if (a.Pending)
            {
                a.Pending=false;
                if ((observeClose?b.Close:b.Low)>a.Entry) { Log("expired",b.Close); a.Entry=0; continue; }
                if (!observeClose) a.Entry=Math.Min(a.Entry,b.Open);
                a.Peak=a.Entry;
                a.Entered=b.ClosedAt;
                Log("fill",a.Entry);
                if (observeClose)
                {
                    if (b.Close<=a.Hard) Close(b.Close,"hard");
                    continue;
                }
            }
            if (a.Entry>0)
            {
                var active=a.Trail>0 && a.Peak>a.Entry && a.Peak>=a.Entry*(1+p.Activation/100m);
                var trail=active?a.Peak*(1-a.Trail/100m):0;
                // No look-ahead. A new peak can only affect the following minute.
                // The hard stop never waits for confirmation, even on a gap down.
                if (a.Sell is { } reason) Close(b.Open,reason);
                else if (p.Confirm==0 && b.Low<=Math.Max(trail,a.Hard))
                    Close(Math.Min(b.Open,Math.Max(trail,a.Hard)),trail>a.Hard?"trail":"hard");
                else if (b.Low<=a.Hard) Close(Math.Min(b.Open,a.Hard),"hard");
                else if (p.Confirm>0 && b.ClosedAt.Minute%p.Confirm==0 &&
                    b.ClosedAt>=a.Entered.AddMinutes(p.Confirm) && b.Close<=trail) a.Sell="confirmed-trail";
                else
                {
                    if (b.ClosedAt>a.Entered || b.Open==a.Entry) a.Peak=Math.Max(a.Peak,b.High);
                    a.Sell=sell?"strategy":null;
                }
                if (observeClose && a.Sell is { } observed) Close(b.Close,observed);
                if (final && a.Entry>0) Close(b.Close,"end");
                continue;
            }
            if (final || buy is not { Side:SupervisorOrderSide.Buy, StopLossPrice:>0 } || distance<=0 ||
                !Confirmed(bars,p.Confirm)) continue;
            var risk=buy.LimitPrice-buy.StopLossPrice.Value;
            if (risk<=0) continue;
            var width=p.ThreeTicks?3*tick:p.Adaptive?Math.Max(risk,distance):risk;
            if (width>=buy.LimitPrice) continue;
            a.Entry=buy.LimitPrice;
            a.Hard=a.Entry-width;
            a.Ratio=Math.Min(1,risk/width);
            a.Trail=p.ThreeTicks?0:buy.TrailingStopPercent??0;
            a.Pending=true;
            Log("signal",a.Entry);
        }
        return events;
    }
}
