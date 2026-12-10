using DumbTrader.Models;

namespace DumbTrader.Services;
internal static class SupervisorLabReplay
{
    internal const string Policy = "catalog-bar-limit-v2";
    internal static decimal? Feature(string filter, LabBar[] rows, int index, decimal tick) => filter switch
    {
        "spread" when rows[index] is { Bid: > 0 and var bid, Ask: > 0 and var ask } && ask >= bid && tick > 0 => (ask - bid) / tick,
        "peer_strength" => rows[index].PeerReturn,
        "volume_surge" when index >= 20 && rows[(index - 20)..index].Average(b => (decimal)b.Bar.Volume)is> 0 and var mean => rows[index].Bar.Volume / mean,
        _ => null
    };
    internal static bool Allows(string filter, decimal value, decimal threshold) => filter == "spread" ? value <= threshold : value >= threshold;
    internal static async Task<LabReport> RunAsync(LabSpec s, LabBar[] rows, SupervisorCatalog catalog, CancellationToken token, bool forward = false)
    {
        var trades = new List<LabTrade>();
        var windows = new List<LabWindow>();
        var bars = rows.Select(b => b.Bar).ToArray();
        var stock = s.Instrument.Market == "Stock";
        decimal Tick(decimal price) => stock ? SupervisorOrderRules.StockTick(price, s.Instrument.IsEtf) : s.Instrument.MasterTick;
        var multiplier = stock ? 1 : s.Instrument.TickValue / s.Instrument.MasterTick;
        var instrument = new StrategyInstrument(s.Instrument.Symbol, s.Instrument.Currency, (double)Tick(bars[0].Close), (double)(stock ? Tick(bars[0].Close) : s.Instrument.TickValue), (double)s.Instrument.Margin, s.Instrument.Market);
        decimal Cost(DateTimeOffset at, decimal price, bool sell)
        {
            var c = FeeTerm.At(s.Fees, instrument, at)?.Fees ?? s.Costs;
            return (decimal)c.Commission + price * ((decimal)c.CommissionRate + (sell ? (decimal)c.SellTaxRate : 0)) + Tick(price) * multiplier * (decimal)c.SlippageTicks;
        }

        async Task<SupervisorScriptOrder?> Signal(int i, int side, decimal entry)
        {
            var bar = bars[i];
            var input = new SupervisorScriptInput(bars[Math.Max(0, i - 99)..(i + 1)], bar.Close, Tick(bar.Close), side > 0 ? 1 : 0, side < 0 ? 1 : 0, side > 0 ? 1 : 0, 0, 0, entry, side == 0, side == 0 && !stock)
            {
                Market = s.Instrument.Market,
                Symbol = s.Instrument.Symbol,
                BestBid = rows[i].Bid ?? 0,
                BestAsk = rows[i].Ask ?? 0
            };
            return await catalog.EvaluateAsync(s.Strategy, input, token).ConfigureAwait(false);
        }

        var bounds = forward ? new[]
        {
            0,
            bars.Length
        }

        : new[]
        {
            0,
            StrategyEvaluationService.TrainingEnd(bars.Length),
            bars.Length * 7 / 10,
            bars.Length * 4 / 5,
            bars.Length
        };
        var names = forward ? new[]
        {
            "전진 모의"
        }

        : new[]
        {
            "학습",
            "워크포워드 1",
            "워크포워드 2",
            "최종 미사용"
        };
        for (int split = 0; split < bounds.Length - 1; split++)
        {
            int end = bounds[split + 1];
            int candidateBusyThrough = -1;
            for (int i = Math.Max(20, bounds[split]); i < end - 1; i++)
            {
                token.ThrowIfCancellationRequested();
                var order = await Signal(i, 0, 0);
                if (order is null)
                    continue;
                int side = order.Side == SupervisorOrderSide.Buy ? 1 : -1;
                int resume = i;
                foreach (var arm in new[]
                {
                    "기준",
                    "후보"
                }

                )
                {
                    var at = i;
                    LabTrade Empty(string reason) => new(split, bars[i].ClosedAt, arm, side, null, null, null, null, 0, 0, reason);
                    if (arm == "후보" && i <= candidateBusyThrough)
                    {
                        trades.Add(Empty("기존 모의 포지션"));
                        continue;
                    }

                    if (arm == "후보")
                    {
                        var last = Math.Min(i + s.WaitBars, end - 2);
                        while (at <= last && Feature(s.Filter, rows, at, Tick(bars[at].Close))is { } value && !Allows(s.Filter, value, s.Threshold))
                            at++;
                        if (at > last)
                        {
                            trades.Add(Empty("관망"));
                            continue;
                        }

                        if (Feature(s.Filter, rows, at, Tick(bars[at].Close))is null)
                        {
                            trades.Add(Empty("자료 부족"));
                            continue;
                        }
                    }

                    var limit = at == i ? order.LimitPrice : bars[at].Close;
                    var fill = bars[at + 1];
                    if (fill.Volume <= 0 || (side > 0 ? fill.Low > limit : fill.High < limit))
                    {
                        trades.Add(Empty("미체결"));
                        continue;
                    }

                    var entry = side > 0 ? Math.Min(limit, fill.Open) : Math.Max(limit, fill.Open);
                    var opened = (side > 0 ? fill.Open <= limit : fill.Open >= limit) ? fill.ClosedAt.AddMinutes(-s.Interval) : fill.ClosedAt;
                    if ((stock ? entry : s.Instrument.Margin) > s.Capital)
                    {
                        trades.Add(Empty("자금 부족"));
                        continue;
                    }

                    decimal extreme = entry;
                    DateTimeOffset? closed = null;
                    decimal? exit = null;
                    for (int k = at + 1; k < end - 1; k++)
                    {
                        var b = bars[k];
                        extreme = side > 0 ? Math.Max(extreme, b.Close) : Math.Min(extreme, b.Close);
                        bool stop = order.StopLossPrice is { } sl && (b.Close - sl) * side <= 0 || order.TrailingStopPercent is { } trail && (extreme - b.Close) * side >= extreme * trail / 100;
                        var closeOrder = stop ? null : await Signal(k, side, entry);
                        if (!stop && (closeOrder is null || closeOrder.Side == order.Side))
                            continue;
                        var next = bars[k + 1];
                        if (next.Volume <= 0)
                            continue;
                        var target = closeOrder?.LimitPrice ?? b.Close;
                        if (side > 0 ? next.High < target : next.Low > target)
                            continue;
                        exit = side > 0 ? Math.Max(target, next.Open) : Math.Min(target, next.Open);
                        closed = (side > 0 ? next.Open >= target : next.Open <= target) ? next.ClosedAt.AddMinutes(-s.Interval) : next.ClosedAt;
                        if (arm == "기준")
                            resume = k + 1;
                        else
                            candidateBusyThrough = k + 1;
                        break;
                    }

                    if (closed is null)
                    {
                        if (arm == "기준")
                            resume = end;
                        else
                            candidateBusyThrough = end;
                    }

                    var gross = (exit.GetValueOrDefault(entry) - entry) * side * multiplier;
                    var fees = Cost(opened, entry, side < 0) + (closed.HasValue ? Cost(closed.Value, exit!.Value, side > 0) : 0);
                    trades.Add(new(split, bars[i].ClosedAt, arm, side, opened, entry, closed, exit, closed.HasValue ? gross - fees : 0, closed.HasValue ? gross - 2 * fees : 0, closed.HasValue ? "청산" : "미청산"));
                }

                i = resume;
            }

            LabMetrics Metrics(string arm)
            {
                var samples = trades.Where(t => t.Split == split && t.Arm == arm).ToArray();
                var filled = samples.Where(t => t.Exit.HasValue).OrderBy(t => t.ExitAt).ToArray();
                decimal eq = s.Capital, peak = eq, dd = 0;
                foreach (var t in filled)
                {
                    eq += t.Net;
                    peak = Math.Max(peak, eq);
                    dd = Math.Max(dd, (peak - eq) / peak);
                }

                var net = filled.Sum(t => t.Net);
                return new(samples.Length, filled.Length, samples.Count(t => t.Outcome == "자료 부족"), filled.Length == 0 ? 0 : (decimal)filled.Count(t => t.Net > 0) / filled.Length, net, samples.Length == 0 ? 0 : net / samples.Length, filled.Sum(t => t.Stress), dd);
            }

            windows.Add(new(names[split], Metrics("기준"), Metrics("후보")));
        }

        if (forward)
            return new("paper", "등록 이후 완료된 전진 모의 구간", BarExecution.Hash(rows), windows.ToArray(), trades.ToArray());
        var test = windows.Skip(1).ToArray();
        var state = test.Any(w => w.Candidate.Missing > 0 || w.Baseline.Trades < s.MinTrades || w.Candidate.Trades < s.MinTrades) ? "waiting" : test.All(w => w.Candidate.Net > 0 && w.Candidate.Stress > 0 && w.Candidate.PerSignal > w.Baseline.PerSignal && w.Candidate.Drawdown <= s.MaxDrawdown) ? "pass" : "reject";
        return new(state, state switch
        {
            "waiting" => "구간별 완료 거래 또는 조건 관측 부족",
            "pass" => "미사용 구간 포함 순손익·낙폭 기준 통과",
            _ => "비용 차감 손익 또는 낙폭 기준 미달"
        }, BarExecution.Hash(rows), windows.ToArray(), trades.ToArray());
    }
}
