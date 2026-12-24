using System.Globalization;
using DumbTrader.Models;

namespace DumbTrader.Services;

/// <summary>Shared history and execution rules for single-instrument Roslyn signals. Index 0 is the current bar.</summary>
public sealed class SignalWindow
{
    public readonly record struct Bar(DateTime Time, double Open, double High, double Low, double Close, double Volume)
    {
        public double Range => High - Low;
        public double Typical => (High + Low + Close) / 3;
        internal bool Valid => Low > 0 && Low <= Math.Min(Open, Close) && High >= Math.Max(Open, Close)
            && double.IsFinite(High) && Volume >= 0 && Time != default;
    }

    internal const string WarmupKey = "DumbTrader.SignalWindow.Warmup";

    private sealed class History
    {
        public readonly List<Bar> Bars = [];
        public DateTime LastEntrySignal, LastExitSignal;
        public int Side, Quantity, Age;
        public double Entry, Extreme, Stop;
    }

    private readonly History history;
    private readonly bool stock;
    private readonly ScriptRiskSettings? sizing;
    private readonly string symbol, strategy;
    private readonly LoggingService? log;

    public Bar this[int offset] => history.Bars[^(offset + 1)];
    public double Price => this[0].Close;
    public double Entry => history.Entry;
    public int Age => history.Age;
    public int Side => history.Side;
    public double Atr { get; }

    public IEnumerable<Bar> Range(int count, int offset = 0) =>
        Enumerable.Range(offset, count).Select(i => this[i]);

    public double Mean(int count, int offset = 0) => Range(count, offset).Average(b => b.Close);
    public double Highest(int count, int offset = 0) => Range(count, offset).Max(b => b.High);
    public double Lowest(int count, int offset = 0) => Range(count, offset).Min(b => b.Low);
    public double Return(int period, int offset = 0) => this[offset].Close / this[offset + period].Close - 1;

    public double TrueRange(int offset) => Math.Max(this[offset].High, this[offset + 1].Close)
        - Math.Min(this[offset].Low, this[offset + 1].Close);

    public double Ema(int period, int oldest, int offset = 0)
    {
        double value = this[oldest].Close;
        for (int i = oldest - 1; i >= offset; --i)
            value += (this[i].Close - value) * 2 / (period + 1);
        return value;
    }

    private static DateTime Stamp(string date, string time = "000000") =>
        DateTime.TryParseExact(date + time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var value) ? value : default;

    private static Bar Current(DateTime time, double open, double high, double low, double price, long volume)
    {
        if (open <= 0) open = price;
        return new Bar(time, open, Math.Max(high, Math.Max(price, open)),
            Math.Min(low > 0 ? low : price, Math.Min(open, price)), price, volume);
    }

    public static SignalWindow? Stock(string strategy, int prior, StockInfo stock, RealS3_K3_Data data,
        DumbTraderDbContext? db, Dictionary<string, object> context, bool simulation, int seed, LoggingService? log,
        ScriptRiskSettings? sizing = null)
    {
        var date = simulation ? data.chetime : DateTime.UtcNow.AddHours(9).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var bar = Current(Stamp(date), data.open, data.high, data.low, data.price, data.volume);
        var state = Update(context, $"stock/{strategy}/{stock.shcode}/{simulation}", prior, bar, () =>
        {
            if (simulation && context.GetValueOrDefault(WarmupKey) is Bar[] frozen)
                return frozen.Where(x=>x.Time<bar.Time && x.Volume>0).TakeLast(prior).Reverse();
            if (db is null) return [];
            // Match BarExecution.Tradable so a cold start sees the same bars as a continuous replay.
            return LocalMarketReader.StockDays(db,stock.shcode).Where(x => x.jdiff_vol > 0 && string.Compare(x.date, date) < 0)
                .OrderByDescending(x => x.date).Take(prior)
                .Select(x => new { x.date, x.open, x.high, x.low, x.close, x.jdiff_vol }).ToList()
                .Select(x => new Bar(Stamp(x.date), x.open, x.high, x.low, x.close, x.jdiff_vol));
        });
        if (state is null) return null;
        var side = context.GetValueOrDefault("HasPosition") is true ? 1 : 0;
        long qty = context.GetValueOrDefault("PositionQuantity") is long q ? q : 0;
        return new(state, strategy, stock.shcode, true, side, qty, log, sizing ?? ScriptRiskSettings.Find(context));
    }

    public static SignalWindow? Future(string strategy, int prior, OFutureContract contract, OFutureRealData data,
        DumbTraderDbContext? db, Dictionary<string, object> context, bool simulation, int? completed,
        string position, long quantity, LoggingService? log, ScriptRiskSettings? sizing = null)
    {
        int? interval = completed ?? data.SimulationIntervalMinutes;
        bool live = !simulation && interval is null;
        int minutes = interval ?? 0;
        string date = data.OverseasDate;
        string time = minutes == 0 ? "000000" : data.TradeTime;
        var bar = Current(Stamp(date, time), data.Open, data.High, data.Low, data.Price,
            live ? data.TotalQuantity : data.TradeQuantity);
        var state = Update(context, $"future/{strategy}/{contract.Symbol}/{simulation}/{interval}", prior, bar, () =>
        {
            if (simulation && context.GetValueOrDefault(WarmupKey) is Bar[] frozen)
                return frozen.Where(x=>x.Time<bar.Time && x.Volume>0).TakeLast(prior).Reverse();
            if (db is null) return [];
            if (minutes == 0)
                return LocalMarketReader.FutureDays(db,contract.Symbol).Where(x => x.Volume > 0 && string.Compare(x.TradeDate, date) < 0)
                    .OrderByDescending(x => x.TradeDate).Take(prior)
                    .Select(x => new { x.TradeDate, x.Open, x.High, x.Low, x.Close, x.Volume }).ToList()
                    .Select(x => new Bar(Stamp(x.TradeDate), x.Open, x.High, x.Low, x.Close, x.Volume));
            return LocalMarketReader.FutureMinutes(db,contract.Symbol,minutes).Where(x => x.Volume > 0
                    && (string.Compare(x.TradeDate, date) < 0 ||
                        (x.TradeDate == date && string.Compare(x.TradeTime, time) < 0)))
                .OrderByDescending(x => x.TradeDate).ThenByDescending(x => x.TradeTime).Take(prior)
                .Select(x => new { x.TradeDate, x.TradeTime, x.Open, x.High, x.Low, x.Close, x.Volume }).ToList()
                .Select(x => new Bar(Stamp(x.TradeDate, x.TradeTime), x.Open, x.High, x.Low, x.Close, x.Volume));
        });
        if (state is null) return null;
        int side = position switch { "LONG" => 1, "SHORT" => -1, _ => 0 };
        return new(state, strategy, contract.Symbol, false, side, quantity, log, sizing ?? ScriptRiskSettings.Find(context));
    }

    private static History? Update(Dictionary<string, object> context, string key, int prior,
        Bar bar, Func<IEnumerable<Bar>> load)
    {
        if (!bar.Valid) return null;
        prior = Math.Max(14, prior);
        if (context.GetValueOrDefault(key) is not History state)
        {
            state = new();
            state.Bars.AddRange(load().Where(x => x.Valid && x.Time < bar.Time).Reverse());
            context[key] = state;
        }
        var bars = state.Bars;
        if (bars.Count > 0 && bars[^1].Time > bar.Time) return null;
        if (bars.Count > 0 && bars[^1].Time == bar.Time)
            bars[^1] = bar;
        else
        {
            bars.Add(bar);
            if (bars.Count > prior + 1) bars.RemoveAt(0);
            if (state.Side != 0) state.Age++;
        }
        return bars.Count > prior ? state : null;
    }

    private SignalWindow(History state, string strategy, string symbol, bool stock,
        int side, long quantity, LoggingService? log, ScriptRiskSettings? sizing)
    {
        history = state;
        this.strategy = strategy;
        this.symbol = symbol;
        this.stock = stock;
        this.sizing = sizing;
        this.log = log;
        Atr = Enumerable.Range(0, 14).Average(TrueRange);

        // Only a confirmed ledger fill changes the position, including on live ticks.
        if (side != state.Side) SetPosition(side, sizing is { EntryPrice: > 0 } ? sizing.EntryPrice : this[0].Open);
        state.Quantity = (int)Math.Clamp(quantity, 0L, int.MaxValue);
        if (Side != 0 && (Price - state.Extreme) * Side > 0)
            state.Extreme = Price;
    }

    private void SetPosition(int side, double price)
    {
        history.Side = side;
        history.Entry = history.Extreme = price;
        history.Stop = 0;
        history.Age = side == 0 ? 0 : 1;
    }

    /// <summary>Direction is +1/-1/0. Guides are optional for signals without a directional price trigger.</summary>
    public ScriptResult Decide(int direction, bool exit, bool filter, string detail,
        string lineName, double line, string stepName, double step, double risk, int maxBars,
        double longGuide = 0, double shortGuide = 0, double allocation = 1)
    {
        if (!double.IsFinite(Atr) || !double.IsFinite(line) || !double.IsFinite(step))
            return new(true, "HOLD", 0);

        bool holding = Side != 0;
        if (holding && Atr > 0)
        {
            double stop = history.Extreme - Side * risk * Atr;
            if (history.Stop == 0 || Side * (stop - history.Stop) > 0)
                history.Stop = Math.Max(0, stop);
        }
        double boundary = history.Stop;
        bool stopped = holding && boundary > 0 && Side * (Price - boundary) <= 0;
        bool expired = holding && history.Age >= maxBars;
        int order = holding ? (exit || stopped || expired ? -Side : 0)
            : (filter && Atr > 0 && (!stock || direction == 1) ? direction : 0);
        // A confirmed fill can require protection before the next bar. An
        // exit still suppresses both repeated exits and same-bar re-entry.
        if (history.LastExitSignal == this[0].Time || !holding && history.LastEntrySignal == this[0].Time)
            order = 0;

        int count = holding ? history.Quantity : 0;
        if (!holding && sizing is not null)
        {
            count = order == 0 ? 0 : sizing.EntryQuantity(Price, order > 0 ? "BUY" : "SELL");
            if (stock && allocation < 1)
                count = (int)Math.Clamp(Math.Floor(sizing.AvailableCapital * allocation / Price), 0, count);
        }
        if (count == 0) order = 0;
        string action = order > 0 ? "BUY" : order < 0 ? "SELL" : "HOLD";
        string reason = stopped ? "추적 손절" : expired ? "기간 만료" : holding ? "전략 청산" : "진입";
        var traces = new List<StrategyTraceValue>
        {
            new(lineName, StrategyTraceKind.Line, line > 0 ? line : null),
            new(stepName, StrategyTraceKind.Step, step > 0 ? step : null),
            new("진입 필터", StrategyTraceKind.Band, filter ? 1 : 0, detail),
            new("진입", StrategyTraceKind.Condition, !holding && order != 0 ? Price : null, $"{action} · {detail}"),
            new("청산", StrategyTraceKind.Condition, holding && order != 0 ? Price : null, $"{reason} · {detail}")
        };
        var levels = new List<StockStrategyPriceLevel>();
        if (stock && step > 0) levels.Add(new(stepName, step));
        if (boundary > 0)
        {
            traces.Add(new("ATR 추적 손절", StrategyTraceKind.Step, boundary));
            if (stock) levels.Add(new("ATR 추적 손절", boundary));
        }
        if (order != 0)
        {
            if (holding) history.LastExitSignal = this[0].Time;
            else history.LastEntrySignal = this[0].Time;
            log?.Log($"[{strategy}] {symbol} {action} {count} · {Price:G} · {reason} · {detail}");
        }
        return new(true, action, order == 0 ? 0 : count)
        {
            StockPriceLevels = levels,
            FuturePriceLevels = stock ? null : new(Math.Max(0, longGuide), Math.Max(0, shortGuide), boundary),
            Traces = traces
        };
    }
}
