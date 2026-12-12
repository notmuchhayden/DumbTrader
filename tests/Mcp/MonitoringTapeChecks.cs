using DumbTrader.Models;
using DumbTrader.Services;
using System.Text.Json;

internal static class MonitoringTapeChecks
{
    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException("모니터링 시세 · " + scenario);
    }

    private static readonly SupervisorInstrument Near = new("CME/NQH7", "OFuture", "NQH7", "NQ", "CME", "2027-03")
    {
        MasterTick = 0.25m, Currency = "USD", BaseProductCode = "NQ", TickValue = 5
    };

    private static readonly SupervisorInstrument Far = Near with
    {
        Id = "CME/NQM7", Symbol = "NQM7", ContractMonth = "2027-06"
    };

    internal static void Run()
    {
        var clock = new FixtureClock(DateTimeOffset.Parse("2026-11-20T01:15:08Z"));
        using var tape = new MonitoringTape(clock: clock);
        var stock = new SupervisorInstrument("KRX/000001", "Stock", "000001", "종목", "KOSPI", null);
        tape.Sync([stock, Near, Far, Near]);
        Stock();
        TimeChecks();
        Futures();
        Compare();
        tape.Sync([]);
        Check(tape.Read(stock).Latest == null && tape.Read(Far).Book == null, "구독 해제");

        void Stock()
        {
            var at = clock.Now;
            void Trade(long volume, long buy, long sell, long quantity, long price, string venue = "KRX") =>
                tape.StockTrade(null, new RealS3_K3_Data
                {
                    shcode = stock.Symbol, chetime = TimeZoneInfo.ConvertTime(clock.Now, MarketTime.Seoul).ToString("HHmmss"),
                    volume = volume, msvolume = buy, mdvolume = sell, cvolume = quantity, price = price,
                    exchname = venue, jnilvolume = 50
                });

            Trade(100, 50, 50, 10, 100, "NXT");
            Check(tape.Read(stock).Latest == null, "NXT 분리");
            Trade(100, 50, 50, 10, 100);
            Trade(100, 50, 50, 10, 100);
            clock.Now = at.AddSeconds(4);
            Trade(150, 60, 90, 50, 112);
            var snap = tape.Read(stock);
            Check(snap.Latest is { Volume: 60, Vwap: 110, FlowPercent: -60 } && snap.VolumeMultiple == 3, "순체결과 VWAP");
            var past = tape.Read(stock, cutoffUtc: at);
            Check(past.Latest is { Volume: 10, Close: 100, FlowPercent: null }, "발표 이후 정보 제외");
            var book = new StockRealOrderBookData
            {
                shcode = stock.Symbol, hotime = "101512",
                bidho10 = Enumerable.Range(1, 10).Select(i => 101 - i).ToArray(),
                offerho10 = Enumerable.Range(101, 10).ToArray(),
                bidrem10 = Enumerable.Repeat(50L, 10).ToArray(),
                offerrem10 = Enumerable.Repeat(50L, 10).ToArray()
            };
            tape.StockBook(null, book);
            Check(tape.Read(stock).Book is { SpreadTicks: 1, ImbalancePercent: 0, BidSize: 500 }, "주식 10단");
            book.bidho10[0] = 110;
            tape.StockBook(null, book);
            Check(tape.Read(stock).Book?.SpreadTicks == null, "호가 역전");
            clock.Now = at.AddMinutes(1);
            Trade(200, 100, 100, 50, 115);
            Check(tape.Read(stock).Candles.Length == 2 && tape.Read(stock, 5).Candles.Length == 1, "분봉 주기 전환");
            clock.Now = at.AddHours(8);
            Trade(250, 150, 100, 50, 999);
            Check(tape.Read(stock).Latest?.Close == 115 && tape.Read(stock).Status == "정규장 외", "시간외 체결 제외");
        }

        void TimeChecks()
        {
            var trade = new OFutureRealData { OverseasDate = "20261101", TradeTime = "013000", KoreaDate = "20261101", KoreaTradeTime = "153000" };
            Check(MonitoringTape.FutureTradeTime(trade, "CME") == null, "서머타임 중복");
            trade.OverseasDate = trade.KoreaDate = "20260308";
            trade.TradeTime = "023000";
            trade.KoreaTradeTime = "173000";
            Check(MonitoringTape.FutureTradeTime(trade, "CME") == null, "서머타임 누락");
            Check(MonitoringTape.FutureTradeTime(trade, "?") == null, "미확인 거래소");
        }

        void FutureTick(SupervisorInstrument item, double price, long quantity, long total, long buy, long sell)
        {
            var local = TimeZoneInfo.ConvertTime(clock.Now, MarketTime.FutureZone(item.Exchange)!);
            var kst = TimeZoneInfo.ConvertTime(clock.Now, MarketTime.Seoul);
            tape.FutureTrade(null, new OFutureRealData
            {
                Symbol = item.Symbol, Price = price, TradeQuantity = quantity, TotalQuantity = total,
                BuyTradeQuantity = buy, SellTradeQuantity = sell, OverseasDate = local.ToString("yyyyMMdd"),
                TradeTime = local.ToString("HHmmss"), KoreaDate = kst.ToString("yyyyMMdd"), KoreaTradeTime = kst.ToString("HHmmss")
            });
        }

        void Book(SupervisorInstrument item, int bid, bool invalid = false, string? hotime = null)
        {
            var book = new OFutureOrderBook
            {
                Symbol = item.Symbol, InvalidDepth = invalid,
                Time = hotime ?? TimeZoneInfo.ConvertTime(clock.Now, MarketTime.FutureZone(item.Exchange)!).ToString("HHmmss")
            };
            for (int i = 0; i < 5; i++)
            {
                book.BidPrices[i] = bid - i * .25;
                book.AskPrices[i] = bid + (i + 1) * .25;
                book.BidSizes[i] = 48;
                book.AskSizes[i] = 72;
            }
            tape.FutureBook(null, book);
        }

        void Futures()
        {
            clock.Now = DateTimeOffset.Parse("2026-11-20T14:59:59Z");
            var opened = clock.Now.AddHours(-2);
            var closed = clock.Now.AddHours(2);
            tape.SetSession(Near, opened, closed);
            tape.SetSession(Far, opened, closed);
            FutureTick(Near, 100, 10, 1000, 500, 500);
            clock.Now = clock.Now.AddSeconds(1);
            FutureTick(Near, 110, 80, 1080, 530, 550);
            FutureTick(Near, 110, 80, 1080, 530, 550);
            FutureTick(Far, 112, 10, 720, 350, 370);
            tape.Sync([Near, Near, Far, stock]);
            Book(Near, 110);
            Book(Far, 112);
            var snap = tape.Read(Near);
            Check(snap.Candles.Length == 2 && snap.Latest is { Cvd: -20, Volume: 80 } && snap.Profile.Sum(x => x.Volume) == 90,
                "한국 자정과 누적 체결 중복");
            Check(snap.Book is { BidSize: 240, AskSize: 360, ImbalancePercent: -20 } && snap.Book.IsFresh(clock.Now), "5단 잔량");
            Check(tape.Compare(Near, Far) is { CalendarSpread: 2, FarVolumePercent: 40 }, "동시 월물 가격차");
            Check(MonitoringTape.Spreads(Far, Near, tape.Read(Far), snap).Single().Value == 2,
                "차트 원월물 기준 방향 고정");
            Check(MonitoringTape.Spreads(Far with { TickValue = 10 }, Near, tape.Read(Far), snap).Length == 0 &&
                MonitoringTape.Spreads(Far, Near, tape.Read(Far) with { OpenedUtc = null }, snap).Length == 0,
                "다른 규격·세션 미확인 비교 제외");
            Check(tape.Compare(Far, Near).CalendarSpread == null, "방향 뒤바뀐 가격차 제외");
            var frozen = JsonSerializer.Deserialize<MonitoringSnapshot>(JsonSerializer.Serialize(snap))!;
            clock.Now = clock.Now.AddSeconds(1);
            FutureTick(Far, 113, 10, 730, 360, 370);
            Book(Far, 113);
            Check(tape.Compare(Near, Far).CalendarSpread == null, "시각 다른 월물 차단");
            Book(Near, 111, hotime: "235955");
            Check(tape.Read(Near).Book is { AtUtc: null } && !tape.Read(Near).Book!.IsFresh(clock.Now), "OVH 날짜 미확인");
            Book(Near, 111, invalid: true);
            Check(tape.Read(Near).Book?.ImbalancePercent == null && frozen.BookAt(clock.Now)?.ImbalancePercent == -20, "파싱 오류와 동결 호가");
            clock.Now = clock.Now.AddSeconds(6);
            Check(!tape.Read(Far).Book!.IsFresh(clock.Now) && tape.Read(Far).BookStatus == "호가 지연", "5초 초과 지연");
            FutureTick(Near, 113, 0, 0, 0, 0);
            Check(tape.Read(Near).Latest == null, "거래량 0");
            FutureTick(Near, 114, 5, 5, 0, 5);
            tape.Disconnect();
            Check(tape.Read(Near).Status == "연결 단절" && tape.Read(Near).Latest?.Close == 114, "연결 단절");
            tape.Login("0000", "");
            FutureTick(Near, 115, 1, 600, 100, 500);
            Check(tape.Read(Near).Latest is { Cvd: 0, Volume: 1 }, "재접속 기준점");
            clock.Now = closed.AddMinutes(1);
            FutureTick(Near, 119, 10, 610, 110, 500);
            Check(tape.Read(Near).Latest?.Close == 115 && tape.Read(Near).Status == "거래 시간 외", "정비 시간");
            tape.Sync([Far]);
            FutureTick(Near, 400, 10, 620, 120, 500);
            Check(tape.Read(Far).Latest == null && tape.Read(Near).Latest == null, "선택 월물 변경 후 지연 응답");
        }

        void Compare()
        {
            tape.Sync([Near, Far]);
            var start = DateTimeOffset.Parse("2026-11-23T12:00:00Z");
            clock.Now = start;
            foreach (var item in new[] { Near, Far }) tape.SetSession(item, start, start.AddHours(1));
            for (int i = 0; i < 7; i++)
            {
                clock.Now = start.AddMinutes(5 * i);
                foreach (var item in new[] { Near, Far }) FutureTick(item, 100 + i * i, 10, (i + 1) * 10, (i + 1) * 10, 0);
            }
            Check(tape.Compare(Near, Far) is { Samples: 5, Correlation: 1 }, "동시 구간 5분 수익률 상관");
            var a = tape.Read(Near, 5);
            var b = tape.Read(Far, 5);
            Check(MonitoringTape.Correlations(tape.Read(Near, 10), tape.Read(Far), out _).Single().Value == 1,
                "선택 주기와 독립적인 5분 이동 상관");
            var constant = b with { FiveMinuteCandles = b.FiveMinuteCandles.Select(c => c with { Close = 100 }).ToArray() };
            Check(MonitoringTape.Correlations(a, constant, out _).Length == 0, "분산 0 상관 제외");
            var interrupted = b with { Candles = b.Candles.Where((_, index) => index != 4).ToArray() };
            Check(MonitoringTape.PairReturns(a, b, 5).Last().Second == 25 &&
                MonitoringTape.PairReturns(a, interrupted, 5).Length == 0, "비교 수익률 공백 제외");
            Check(MonitoringTape.Volatility(a, 5, out _).Last().Value > 0 &&
                MonitoringTape.Volatility(a with { ClosedUtc = null }, 5, out _).Length == 0, "검증된 세션에서만 변동성 계산");
        }
    }
}
