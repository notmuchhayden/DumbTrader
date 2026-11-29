using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace DumbTrader.Services
{
    /// <summary>
    /// 증권(주식) 데이터 요청을 담당하는 서비스. IXAQueryService를 래핑하여 더 직관적인 API 제공
    /// </summary>
    public class StockDataService : IStockDataService
    {
        private readonly Dictionary<string, IXAQueryService> _xaQueryServices;
        private readonly Dictionary<string, string> _queryResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler> _queryHandlers = new(StringComparer.OrdinalIgnoreCase);
        private readonly DumbTraderDbContext _dbContext;
        private readonly XingTrQuerySchedulerService _queryScheduler;
        private (string Symbol, DateTime MarketTime)? _minuteRequest;
        public event EventHandler<IReadOnlyList<StockMinuteBar>>? StockMinuteBarsUpdated;

        // 이벤트 핸들러 목록
        public event EventHandler<StockCurrentAskBidPriceData>? CurrentAskBidPriceDataUpdated; // (t1101)
        public event EventHandler<StockCurrentPriceData>? CurrentPriceDataUpdated; // (t8407)
        public event EventHandler? StockListUpdated; // (t8430)
        public event EventHandler<StockChartDataInfo>? StockChartDataInfoUpdated; // (t8410)

        public StockDataService(DumbTraderDbContext dbContext, XingTrQuerySchedulerService queryScheduler)
        {
            _dbContext = dbContext;
            _queryScheduler = queryScheduler;

            _xaQueryServices = new Dictionary<string, IXAQueryService>();
            AddQuery("t1101", "Res\\t1101.res", t1101ReceiveData);
            AddQuery("t8407", "Res\\t8407.res", t8407ReceiveData);
            AddQuery("t8410", "Res\\t8410.res", t8410ReceiveData);
            AddQuery("t1302", "Res\\t1302.res", ReceiveStockMinuteBars);
            AddQuery("t8430", "Res\\t8430.res", t8430ReceiveData);
        }

        public bool RequestLatestStockMinuteBars(string symbol, DateTime marketDate)
        {
            var query = GetQueryService("t1302");
            return query is not null && EnqueueQuery("t1302", query, () =>
            {
                var marketTime = StockMinuteBarStore.MarketNow;
                if (marketTime.Date != marketDate.Date) return -1;
                _minuteRequest = (symbol, marketTime);
                const string block = "t1302InBlock";
                query.ClearBlockdata(block);
                query.SetFieldData(block, "shcode", 0, symbol);
                query.SetFieldData(block, "gubun", 0, "1");
                query.SetFieldData(block, "time", 0, "");
                query.SetFieldData(block, "cnt", 0, "060");
                query.SetFieldData(block, "exchgubun", 0, "K");
                return query.Request(false);
            });
        }

        private void ReceiveStockMinuteBars(string trCode)
        {
            if (_minuteRequest is not { } request || GetQueryService(trCode) is not { } query) return;
            _minuteRequest = null;
            const string block = "t1302OutBlock1";
            var bars = new List<StockMinuteBar>();
            for (var row = 0; row < query.GetBlockCount(block); row++)
            {
                string Field(string field) => query.GetFieldData(block, field, row).Trim();
                if (!DateTime.TryParseExact(Field("chetime"), "HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time)) continue;
                var minute = request.MarketTime.Date.AddHours(time.Hour).AddMinutes(time.Minute);
                if (minute.AddMinutes(1) > request.MarketTime) continue;
                if (!long.TryParse(Field("open"), out var open) || !long.TryParse(Field("high"), out var high)
                    || !long.TryParse(Field("low"), out var low) || !long.TryParse(Field("close"), out var close)
                    || !long.TryParse(Field("cvolume"), out var volume)
                    || open <= 0 || close <= 0 || low <= 0 || high < Math.Max(open, close)
                    || low > Math.Min(open, close) || volume < 0) continue;
                bars.Add(new(request.Symbol, minute.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    minute.ToString("HHmm", CultureInfo.InvariantCulture), open, high, low, close, volume, true));
            }
            if (bars.Count > 0) StockMinuteBarsUpdated?.Invoke(this, bars);
        }

        private void AddQuery(string trCode, string resourcePath, XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler handler)
        {
            _queryResources[trCode] = resourcePath;
            _queryHandlers[trCode] = handler;
            _xaQueryServices[trCode] = CreateQuery(trCode, resourcePath, handler);
        }

        private IXAQueryService CreateQuery(string trCode, string resourcePath, XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler handler)
        {
            var query = new XAQueryService();
            if (!query.LoadFromResFile(resourcePath))
                throw new InvalidOperationException($"주식 TR 리소스 로드 실패: {resourcePath}");
            query.AddReceiveDataEventHandler(code =>
            {
                if (!ReferenceEquals(GetQueryService(trCode), query)) return;
                try
                {
                    handler(code);
                }
                finally
                {
                    _queryScheduler.Complete(trCode, query);
                }
            });
            query.AddReceiveMessageEventHandler((bool isSystemError, string messageCode, string message) =>
            {
                if (isSystemError && ReferenceEquals(GetQueryService(trCode), query))
                    _queryScheduler.Fail(trCode, query, $"{messageCode}: {message}");
            });
            return query;
        }

        private void ReplaceQuery(string trCode, IXAQueryService expectedQuery)
        {
            if (!ReferenceEquals(GetQueryService(trCode), expectedQuery)) return;
            _xaQueryServices[trCode] = CreateQuery(trCode, _queryResources[trCode], _queryHandlers[trCode]);
            if (expectedQuery is IDisposable disposable) disposable.Dispose();
        }

        private bool EnqueueQuery(string trCode, IXAQueryService query, Func<int> send)
        {
            return _queryScheduler.Enqueue(trCode, query, send,
                resetQuery: () => ReplaceQuery(trCode, query),
                onRejected: reason => Console.WriteLine($"[{trCode}] {reason}"));
        }

        private bool ExecuteStockChartRequest(string shcode, DateTime sdate, DateTime edate)
        {
            var t8410 = GetQueryService("t8410");
            if (t8410 == null)
                return false;
            return EnqueueQuery("t8410", t8410, () =>
            {
                t8410.ClearBlockdata("t8410InBlock");
                t8410.SetFieldData("t8410InBlock", "shcode", 0, shcode);
                t8410.SetFieldData("t8410InBlock", "gubun", 0, "2");
                t8410.SetFieldData("t8410InBlock", "qrycnt", 0, "2000");
                t8410.SetFieldData("t8410InBlock", "sdate", 0, sdate.ToString("yyyyMMdd"));
                t8410.SetFieldData("t8410InBlock", "edate", 0, edate.ToString("yyyyMMdd"));
                t8410.SetFieldData("t8410InBlock", "cts_date", 0, "");
                t8410.SetFieldData("t8410InBlock", "comp_yn", 0, "Y");
                t8410.SetFieldData("t8410InBlock", "sujung", 0, "Y");
                return t8410.Request(false);
            });
        }

        //tcode로 IXAQueryService 가져오기
        public IXAQueryService? GetQueryService(string tcode)
        {
            _xaQueryServices.TryGetValue(tcode, out var service);
            return service;
        }

        // 주식 현재가 호가 조회 (t1101)
        public bool RequestCurrentAskBidPrice(string shcode)
        {
            var t1101 = GetQueryService("t1101");
            if (t1101 == null)
                return false;
            return EnqueueQuery("t1101", t1101, () =>
            {
                t1101.ClearBlockdata("t1101InBlock");
                t1101.SetFieldData("t1101InBlock", "shcode", 0, shcode);
                return t1101.Request(false);
            });
        }
        // 주식 현재가 호가 데이터 수신 처리
        private void t1101ReceiveData(string trcode)
        {
            var t1101 = GetQueryService("t1101");
            if (t1101 == null)
                return;
            var currentStockPrice = new StockCurrentAskBidPriceData
            {
                hname = t1101.GetFieldData("t1101OutBlock", "hname", 0).Trim(),
                price = int.Parse(t1101.GetFieldData("t1101OutBlock", "price", 0).Trim()),
                sign = t1101.GetFieldData("t1101OutBlock", "sign", 0).Trim(),
                change = int.Parse(t1101.GetFieldData("t1101OutBlock", "change", 0).Trim()),
                diff = float.Parse(t1101.GetFieldData("t1101OutBlock", "diff", 0).Trim()),
                volume = long.Parse(t1101.GetFieldData("t1101OutBlock", "volume", 0).Trim()),
                jnilclose = int.Parse(t1101.GetFieldData("t1101OutBlock", "jnilclose", 0).Trim()),

                offer = long.Parse(t1101.GetFieldData("t1101OutBlock", "offer", 0).Trim()),
                bid = long.Parse(t1101.GetFieldData("t1101OutBlock", "bid", 0).Trim()),
                preoffercha = long.Parse(t1101.GetFieldData("t1101OutBlock", "preoffercha", 0).Trim()),
                prebidcha = long.Parse(t1101.GetFieldData("t1101OutBlock", "prebidcha", 0).Trim()),
                hotime = t1101.GetFieldData("t1101OutBlock", "hotime", 0).Trim(),
                yeprice = int.Parse(t1101.GetFieldData("t1101OutBlock", "yeprice", 0).Trim()),
                yevolume = long.Parse(t1101.GetFieldData("t1101OutBlock", "yevolume", 0).Trim()),
                yesign = t1101.GetFieldData("t1101OutBlock", "yesign", 0).Trim(),
                yechange = int.Parse(t1101.GetFieldData("t1101OutBlock", "yechange", 0).Trim()),
                yediff = float.Parse(t1101.GetFieldData("t1101OutBlock", "yediff", 0).Trim()),
                tmoffer = long.Parse(t1101.GetFieldData("t1101OutBlock", "tmoffer", 0).Trim()),
                tmbid = long.Parse(t1101.GetFieldData("t1101OutBlock", "tmbid", 0).Trim()),
                ho_status = t1101.GetFieldData("t1101OutBlock", "ho_status", 0).Trim(),
                shcode = t1101.GetFieldData("t1101OutBlock", "shcode", 0).Trim(),
                uplmtprice = int.Parse(t1101.GetFieldData("t1101OutBlock", "uplmtprice", 0).Trim()),
                dnlmtprice = int.Parse(t1101.GetFieldData("t1101OutBlock", "dnlmtprice", 0).Trim()),
                open = int.Parse(t1101.GetFieldData("t1101OutBlock", "open", 0).Trim()),
                high = int.Parse(t1101.GetFieldData("t1101OutBlock", "high", 0).Trim()),
                low = int.Parse(t1101.GetFieldData("t1101OutBlock", "low", 0).Trim()),
                krx_midprice = int.Parse(t1101.GetFieldData("t1101OutBlock", "krx_midprice", 0).Trim()),
                krx_offermidsumrem = int.Parse(t1101.GetFieldData("t1101OutBlock", "krx_offermidsumrem", 0).Trim()),
                krx_bidmidsumrem = int.Parse(t1101.GetFieldData("t1101OutBlock", "krx_bidmidsumrem", 0).Trim()),
                krx_midsumrem = int.Parse(t1101.GetFieldData("t1101OutBlock", "krx_midsumrem", 0).Trim()),
                krx_midsumremgubun = t1101.GetFieldData("t1101OutBlock", "krx_midsumremgubun", 0).Trim()
            };

            // 호가 1~10
            for (int i = 0; i < 10; i++)
            {
                currentStockPrice.offerho10[i] = int.Parse(t1101.GetFieldData("t1101OutBlock", $"offerho{i + 1}", 0).Trim());
                currentStockPrice.bidho10[i] = int.Parse(t1101.GetFieldData("t1101OutBlock", $"bidho{i + 1}", 0).Trim());
                currentStockPrice.offerrem10[i] = long.Parse(t1101.GetFieldData("t1101OutBlock", $"offerrem{i + 1}", 0).Trim());
                currentStockPrice.bidrem10[i] = long.Parse(t1101.GetFieldData("t1101OutBlock", $"bidrem{i + 1}", 0).Trim());
                currentStockPrice.preoffercha10[i] = long.Parse(t1101.GetFieldData("t1101OutBlock", $"preoffercha{i + 1}", 0).Trim());
                currentStockPrice.prebidcha10[i] = long.Parse(t1101.GetFieldData("t1101OutBlock", $"prebidcha{i + 1}", 0).Trim());
            }

            CurrentAskBidPriceDataUpdated?.Invoke(this, currentStockPrice);
        }

        // 주식 현재가 조회 (t8407)
        public bool RequestCurrentPrice(string shcode, int num)
        {
            var t8407 = GetQueryService("t8407");
            if (t8407 == null)
                return false;
            return EnqueueQuery("t8407", t8407, () =>
            {
                t8407.ClearBlockdata("t8407InBlock");
                t8407.SetFieldData("t8407InBlock", "nrec", 0, num.ToString());
                t8407.SetFieldData("t8407InBlock", "shcode", 0, shcode);
                return t8407.Request(false);
            });
        }

        // 주식 현재가 데이터 수신 처리
        private void t8407ReceiveData(string trcode)
        {
            var t8407 = GetQueryService("t8407");
            if (t8407 == null)
                return;
            var currentStockPrice = new StockCurrentPriceData
            {
                shcode = t8407.GetFieldData("t8407OutBlock", "shcode", 0).Trim(),
                hname = t8407.GetFieldData("t8407OutBlock", "hname", 0).Trim(),
                price = int.Parse(t8407.GetFieldData("t8407OutBlock", "price", 0).Trim()),
                sign = t8407.GetFieldData("t8407OutBlock", "sign", 0).Trim(),
                change = int.Parse(t8407.GetFieldData("t8407OutBlock", "change", 0).Trim()),
                diff = float.Parse(t8407.GetFieldData("t8407OutBlock", "diff", 0).Trim()),
                volume = long.Parse(t8407.GetFieldData("t8407OutBlock", "volume", 0).Trim()),
                offerho = int.Parse(t8407.GetFieldData("t8407OutBlock", "offerho", 0).Trim()),
                bidho = int.Parse(t8407.GetFieldData("t8407OutBlock", "bidho", 0).Trim()),
                cvolume = int.Parse(t8407.GetFieldData("t8407OutBlock", "cvolume", 0).Trim()),
                chdegree = float.Parse(t8407.GetFieldData("t8407OutBlock", "chdegree", 0).Trim()),
                open = int.Parse(t8407.GetFieldData("t8407OutBlock", "open", 0).Trim()),
                high = int.Parse(t8407.GetFieldData("t8407OutBlock", "high", 0).Trim()),
                low = int.Parse(t8407.GetFieldData("t8407OutBlock", "low", 0).Trim()),
                value = long.Parse(t8407.GetFieldData("t8407OutBlock", "value", 0).Trim()),
                offerrem = long.Parse(t8407.GetFieldData("t8407OutBlock", "offerrem", 0).Trim()),
                bidrem = long.Parse(t8407.GetFieldData("t8407OutBlock", "bidrem", 0).Trim()),
                totofferrem = long.Parse(t8407.GetFieldData("t8407OutBlock", "totofferrem", 0).Trim()),
                totbidrem = long.Parse(t8407.GetFieldData("t8407OutBlock", "totbidrem", 0).Trim()),
                jnilclose = int.Parse(t8407.GetFieldData("t8407OutBlock", "jnilclose", 0).Trim()),
                uplmtprice = int.Parse(t8407.GetFieldData("t8407OutBlock", "uplmtprice", 0).Trim()),
                dnlmtprice = int.Parse(t8407.GetFieldData("t8407OutBlock", "dnlmtprice", 0).Trim())
            };
            CurrentPriceDataUpdated?.Invoke(this, currentStockPrice);
        }

        // 주식차트(년월일) 데이터 요청 (t8410)
        public bool RequestStockChartData(string shcode, DateTime sdate, DateTime edate)
        {
            if (string.IsNullOrWhiteSpace(shcode) || sdate > edate) return false;
            return ExecuteStockChartRequest(shcode, sdate, edate);
        }

        // 주식차트(년월일) 데이터 수신 처리
        private void t8410ReceiveData(string trcode)
        {
            var t8410 = GetQueryService("t8410");
            if (t8410 == null)
                return;
            StockChartDataInfo stockChartDataInfo = new StockChartDataInfo()
            {
                // t8410OutBlock (단일 정보)
                shcode = t8410.GetFieldData("t8410OutBlock", "shcode", 0).Trim(),
                jisiga = int.Parse(t8410.GetFieldData("t8410OutBlock", "jisiga", 0).Trim()),
                jihigh = int.Parse(t8410.GetFieldData("t8410OutBlock", "jihigh", 0).Trim()),
                jilow = int.Parse(t8410.GetFieldData("t8410OutBlock", "jilow", 0).Trim()),
                jiclose = int.Parse(t8410.GetFieldData("t8410OutBlock", "jiclose", 0).Trim()),
                jivolume = long.Parse(t8410.GetFieldData("t8410OutBlock", "jivolume", 0).Trim()),
                disiga = int.Parse(t8410.GetFieldData("t8410OutBlock", "disiga", 0).Trim()),
                dihigh = int.Parse(t8410.GetFieldData("t8410OutBlock", "dihigh", 0).Trim()),
                dilow = int.Parse(t8410.GetFieldData("t8410OutBlock", "dilow", 0).Trim()),
                diclose = int.Parse(t8410.GetFieldData("t8410OutBlock", "diclose", 0).Trim()),
                highend = int.Parse(t8410.GetFieldData("t8410OutBlock", "highend", 0).Trim()),
                lowend = int.Parse(t8410.GetFieldData("t8410OutBlock", "lowend", 0).Trim()),
                cts_date = t8410.GetFieldData("t8410OutBlock", "cts_date", 0).Trim(),
                s_time = t8410.GetFieldData("t8410OutBlock", "s_time", 0).Trim(),
                e_time = t8410.GetFieldData("t8410OutBlock", "e_time", 0).Trim(),
                dshmin = t8410.GetFieldData("t8410OutBlock", "dshmin", 0).Trim(),
                rec_count = int.Parse(t8410.GetFieldData("t8410OutBlock", "rec_count", 0).Trim()),
                svi_uplmtprice = int.Parse(t8410.GetFieldData("t8410OutBlock", "svi_uplmtprice", 0).Trim()),
                svi_dnlmtprice = int.Parse(t8410.GetFieldData("t8410OutBlock", "svi_dnlmtprice", 0).Trim())
            };

            // t8410OutBlock1 (복수 정보)
            int decompSize = t8410.Decompress("t8410OutBlock1"); // 압축 해제
            if (decompSize < 0)
            {
                // TODO : 압축 해제 실패 처리
                return;
            }

            var received = DateTime.UtcNow;
            var marketDate = TimeZoneInfo.ConvertTimeFromUtc(received, MarketTime.Seoul).Date;
            var currentDate = MarketTime.DateKey(marketDate);
            int count = t8410.GetBlockCount("t8410OutBlock1");
            for (int i = 0; i < count; i++)
            {
                var data = new StockChartData
                {
                    shcode = stockChartDataInfo.shcode,
                    date = t8410.GetFieldData("t8410OutBlock1", "date", i).Trim(),
                    open = long.Parse(t8410.GetFieldData("t8410OutBlock1", "open", i).Trim()),
                    high = long.Parse(t8410.GetFieldData("t8410OutBlock1", "high", i).Trim()),
                    low = long.Parse(t8410.GetFieldData("t8410OutBlock1", "low", i).Trim()),
                    close = long.Parse(t8410.GetFieldData("t8410OutBlock1", "close", i).Trim()),
                    jdiff_vol = long.Parse(t8410.GetFieldData("t8410OutBlock1", "jdiff_vol", i).Trim()),
                    value = long.Parse(t8410.GetFieldData("t8410OutBlock1", "value", i).Trim()),
                    jongchk = long.Parse(t8410.GetFieldData("t8410OutBlock1", "jongchk", i).Trim()),
                    rate = float.Parse(t8410.GetFieldData("t8410OutBlock1", "rate", i).Trim()),
                    pricechk = long.Parse(t8410.GetFieldData("t8410OutBlock1", "pricechk", i).Trim()),
                    ratevalue = long.Parse(t8410.GetFieldData("t8410OutBlock1", "ratevalue", i).Trim()),
                    sign = t8410.GetFieldData("t8410OutBlock1", "sign", i).Trim(),
                    ReceivedAtUtc = received
                };

                if (data.date == currentDate &&
                    MarketTime.TryTime(data.date, stockChartDataInfo.s_time, out var sessionOpen) &&
                    MarketTime.TryTime(data.date, stockChartDataInfo.e_time, out var sessionClose) &&
                    sessionOpen < sessionClose)
                {
                    data.SessionOpen = stockChartDataInfo.s_time;
                    data.SessionClose = stockChartDataInfo.e_time;
                }

                var existingData = _dbContext.StockChartDatas.Find(data.shcode, data.date);
                if (existingData == null)
                {
                    _dbContext.StockChartDatas.Add(data);
                }
                else
                {
                    data.SessionOpen ??= existingData.SessionOpen;
                    data.SessionClose ??= existingData.SessionClose;
                    var previousReceipt = existingData.ReceivedAtUtc;
                    var entry = _dbContext.Entry(existingData);
                    data.ReceivedAtUtc = previousReceipt;
                    entry.CurrentValues.SetValues(data);
                    var confirmsClose = MarketTime.TryTime(data.date, data.SessionClose ?? "153000", out var close)
                        && MarketTime.TryUtc(close, MarketTime.Seoul, out var closeUtc)
                        && received >= closeUtc.UtcDateTime && (previousReceipt is null || previousReceipt < closeUtc.UtcDateTime);
                    if (entry.State == EntityState.Modified || confirmsClose)
                        existingData.ReceivedAtUtc = received;
                }
            }

            _dbContext.SaveChanges();

            StockChartDataInfoUpdated?.Invoke(this, stockChartDataInfo);
        }


        // 종목 리스트 요청 (t8430)
        public bool RequestStockList()
        {
            var t8430 = GetQueryService("t8430");
            if (t8430 == null)
                return false;
            return EnqueueQuery("t8430", t8430, () =>
            {
                t8430.ClearBlockdata("t8430InBlock");
                t8430.SetFieldData("t8430InBlock", "gubun", 0, "0");
                return t8430.Request(false);
            });
        }
        // 종목 리스트 가져오기
        private void t8430ReceiveData(string trcode)
        {
            var t8430 = GetQueryService("t8430");
            if (t8430 == null)
                return;
            int count = t8430.GetBlockCount("t8430OutBlock");
            for (int i = 0; i < count; i++)
            {
                var stock = new StockInfo
                {
                    shcode = t8430.GetFieldData("t8430OutBlock", "shcode", i).Trim(),
                    hname = t8430.GetFieldData("t8430OutBlock", "hname", i).Trim(),
                    expcode = t8430.GetFieldData("t8430OutBlock", "expcode", i).Trim(),
                    etfgubun = t8430.GetFieldData("t8430OutBlock", "etfgubun", i).Trim(),
                    gubun = t8430.GetFieldData("t8430OutBlock", "gubun", i).Trim()
                };
                // DB에 저장
                var existingStock = _dbContext.Stocks.Find(stock.shcode);
                if (existingStock == null)
                {
                    _dbContext.Stocks.Add(stock);
                }
                else
                {
                    _dbContext.Stocks.Update(stock);
                }
            }
            _dbContext.SaveChanges();

            // 종목 리스트 업데이트 이벤트 발생
            StockListUpdated?.Invoke(this, EventArgs.Empty);
        }

        public async Task<List<StockInfo>> GetStockListAsync()
        {
            return await _dbContext.Stocks.ToListAsync();
        }
        public List<StockInfo> GetStockList()
        {
            return _dbContext.Stocks.ToList();
        }

        // IStockDataService 구현
        public void Buy()
        {
            // TODO: 매수 구현 및 동기화 처리
        }

        public void Sell()
        {
            // TODO: 매도 구현 및 동기화 처리
        }
    }
}
