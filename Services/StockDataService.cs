using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace DumbTrader.Services
{
    /// <summary>
    /// 주식 조회 응답을 차트와 시세 모델로 변환하고 갱신을 알린다.
    /// </summary>
    public class StockDataService : IStockDataService
    {
        private readonly IDbContextFactory<DumbTraderDbContext> _contexts;
        private readonly XingQueryExecutor _queries;
        internal long? SessionEpoch => _queries.SessionEpoch;
        internal MarketDataService? MarketData { get; init; }
        public event EventHandler<IReadOnlyList<StockMinuteBar>>? StockMinuteBarsUpdated;

        // 이벤트 핸들러 목록
        public event EventHandler<StockCurrentAskBidPriceData>? CurrentAskBidPriceDataUpdated; // (t1101)
        public event EventHandler<StockCurrentPriceData>? CurrentPriceDataUpdated; // (t8407)
        public event EventHandler? StockListUpdated; // (t8430)
        public event EventHandler<StockChartDataInfo>? StockChartDataInfoUpdated; // (t8410)

        public StockDataService(IDbContextFactory<DumbTraderDbContext> contexts, XingQueryExecutor queries)
        {
            _contexts = contexts;
            _queries = queries;
        }

        public bool RequestLatestStockMinuteBars(string symbol, DateTime marketDate)
        {
            if (string.IsNullOrWhiteSpace(symbol) || StockMinuteBarStore.MarketNow.Date != marketDate.Date) return false;
            DateTime marketTime = default;
            return _queries.TryReadResource("t1302", query =>
            {
                marketTime = StockMinuteBarStore.MarketNow;
                if (marketTime.Date != marketDate.Date)
                    throw new XingQueryException("expired", "거래일이 변경되었습니다.");
                XingTrInput.Set(query, "t1302InBlock", ("shcode", symbol), ("gubun", "1"),
                    ("time", ""), ("cnt", "060"), ("exchgubun", "K"));
            }, result => ReceiveStockMinuteBars(result, symbol, marketTime), priority: XingRequestPriority.Background);
        }

        private void ReceiveStockMinuteBars(XingTrResponse query, string symbol, DateTime marketTime)
        {
            const string block = "t1302OutBlock1";
            var bars = new List<StockMinuteBar>();
            for (var row = 0; row < query.GetBlockCount(block); row++)
            {
                string Field(string field) => query.GetFieldData(block, field, row).Trim();
                if (!DateTime.TryParseExact(Field("chetime"), "HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time)) continue;
                var minute = marketTime.Date.AddHours(time.Hour).AddMinutes(time.Minute);
                if (minute.AddMinutes(1) > marketTime) continue;
                if (!long.TryParse(Field("open"), out var open) || !long.TryParse(Field("high"), out var high)
                    || !long.TryParse(Field("low"), out var low) || !long.TryParse(Field("close"), out var close)
                    || !long.TryParse(Field("cvolume"), out var volume)
                    || open <= 0 || close <= 0 || low <= 0 || high < Math.Max(open, close)
                    || low > Math.Min(open, close) || volume < 0) continue;
                bars.Add(new(symbol, minute.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    minute.ToString("HHmm", CultureInfo.InvariantCulture), open, high, low, close, volume, true));
            }
            if (bars.Count > 0) StockMinuteBarsUpdated?.Invoke(this, bars);
        }

        internal bool ExecuteStockChartRequest(string shcode, DateTime sdate, DateTime edate, XingRequestPriority priority,
            CancellationToken token = default, Action<string>? onError = null)
        {
            var origin=MarketData?.CaptureChart("Stock");
            return _queries.TryReadResource("t8410", query => XingTrInput.Set(query, "t8410InBlock",
                ("shcode", shcode), ("gubun", "2"), ("qrycnt", "2000"),
                ("sdate", sdate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                ("edate", edate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                ("cts_date", ""), ("comp_yn", "Y"), ("sujung", "Y")),
                result =>
                {
                    if (result.GetFieldData("t8410OutBlock", "shcode", 0).Trim() != shcode.Trim() ||
                        result.GetBlockCount("t8410OutBlock1") == 0)
                    {
                        onError?.Invoke("종목 불일치 또는 일봉 응답 없음");
                        return;
                    }
                    t8410ReceiveData(result, shcode, origin);
                }, token, onError, priority: priority, decompress: "t8410OutBlock1",
                sharedInput: FormattableString.Invariant($"{shcode}|{sdate:yyyyMMdd}|{edate:yyyyMMdd}"));
        }

        // 주식 현재가 호가 조회 (t1101)
        public bool RequestCurrentAskBidPrice(string shcode)
        {
            if (string.IsNullOrWhiteSpace(shcode)) return false;
            shcode = shcode.Trim().ToUpperInvariant();
            return _queries.TryReadResource("t1101",
                query => XingTrInput.Set(query, "t1101InBlock", ("shcode", shcode)),
                result => t1101ReceiveData(result, shcode), sharedInput: shcode);
        }
        // 주식 현재가 호가 데이터 수신 처리
        private void t1101ReceiveData(XingTrResponse t1101, string shcode)
        {
            if (t1101.GetFieldData("t1101OutBlock", "shcode", 0).Trim() != shcode.Trim()) return;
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
            if (num is < 1 or > 50 || string.IsNullOrWhiteSpace(shcode)) return false;
            var codes = shcode.Trim().ToUpperInvariant();
            if (codes.Length != num * 6 || !codes.All(char.IsAsciiLetterOrDigit)) return false;
            var requested = Enumerable.Range(0, num).Select(index => codes.Substring(index * 6, 6)).ToHashSet(StringComparer.Ordinal);
            return _queries.TryReadResource("t8407", query => XingTrInput.Set(query, "t8407InBlock",
                ("nrec", num.ToString(CultureInfo.InvariantCulture)), ("shcode", codes)),
                response => ReceiveCurrentPrices(response, requested), sharedInput: codes);
        }

        // 주식 현재가 데이터 수신 처리
        private void ReceiveCurrentPrices(XingTrResponse response, HashSet<string> requested)
        {
            const string block = "t8407OutBlock1";
            for (var index = 0; index < response.GetBlockCount(block); index++)
            {
                string Field(string name) => response.GetFieldData(block, name, index).Trim();
                int Int(string name) => int.Parse(Field(name), CultureInfo.InvariantCulture);
                long Long(string name) => long.Parse(Field(name), CultureInfo.InvariantCulture);
                float Single(string name) => float.Parse(Field(name), CultureInfo.InvariantCulture);
                var symbol = Field("shcode");
                if (!requested.Contains(symbol)) continue;
                var price = new StockCurrentPriceData
                {
                    shcode = symbol, hname = Field("hname"), price = Int("price"), sign = Field("sign"),
                    change = Int("change"), diff = Single("diff"), volume = Long("volume"),
                    offerho = Int("offerho"), bidho = Int("bidho"), cvolume = Int("cvolume"), chdegree = Single("chdegree"),
                    open = Int("open"), high = Int("high"), low = Int("low"), value = Long("value"),
                    offerrem = Long("offerrem"), bidrem = Long("bidrem"), totofferrem = Long("totofferrem"),
                    totbidrem = Long("totbidrem"), jnilclose = Int("jnilclose"), uplmtprice = Int("uplmtprice"), dnlmtprice = Int("dnlmtprice")
                };
                CurrentPriceDataUpdated?.Invoke(this, price);
            }
        }

        // 주식차트(년월일) 데이터 요청 (t8410)
        public bool RequestStockChartData(string shcode, DateTime sdate, DateTime edate,
            XingRequestPriority priority = XingRequestPriority.Interactive)
        {
            if (string.IsNullOrWhiteSpace(shcode) || sdate > edate) return false;
            return ExecuteStockChartRequest(shcode, sdate, edate, priority);
        }

        // 주식차트(년월일) 데이터 수신 처리
        private void t8410ReceiveData(XingTrResponse t8410, string shcode,ChartOrigin? origin)
        {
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

            using var db = _contexts.CreateDbContext();
            var received = t8410.ReceivedAtUtc;
            var marketDate = TimeZoneInfo.ConvertTimeFromUtc(received, MarketTime.Seoul).Date;
            var currentDate = MarketTime.DateKey(marketDate);
            List<StockChartData> page=[];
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

                var existingData = db.StockChartDatas.Find(data.shcode, data.date);
                if (existingData == null)
                {
                    db.StockChartDatas.Add(data);
                }
                else
                {
                    data.SessionOpen ??= existingData.SessionOpen;
                    data.SessionClose ??= existingData.SessionClose;
                    var previousReceipt = existingData.ReceivedAtUtc;
                    var entry = db.Entry(existingData);
                    data.ReceivedAtUtc = previousReceipt;
                    entry.CurrentValues.SetValues(data);
                    var confirmsClose = MarketTime.TryTime(data.date, data.SessionClose ?? "153000", out var close)
                        && MarketTime.TryUtc(close, MarketTime.Seoul, out var closeUtc)
                        && received >= closeUtc.UtcDateTime && (previousReceipt is null || previousReceipt < closeUtc.UtcDateTime);
                    if (entry.State == EntityState.Modified || confirmsClose)
                        existingData.ReceivedAtUtc = received;
                }
                if (origin!=null) page.Add(data);
            }

            db.SaveChanges();

            try
            {
                if (origin!=null && db.Stocks.AsNoTracking().FirstOrDefault(s=>s.shcode==shcode) is { } master)
                    MarketData?.RecordStockDays(origin,master,page,received);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                System.Diagnostics.Trace.TraceWarning("시장 이력 종목 조회 실패 {0}",ex.SqliteErrorCode);
            }
            StockChartDataInfoUpdated?.Invoke(this, stockChartDataInfo);
        }


        private long? _syncedMasterEpoch;

        // 종목 리스트 요청 (t8430)
        public bool RequestStockList()
        {
            return _queries.TryReadResource("t8430",
                query => XingTrInput.Set(query, "t8430InBlock", ("gubun", "0")), t8430ReceiveData);
        }

        public async Task<int> SyncStockMasterAsync(bool force = false, CancellationToken cancellationToken = default)
        {
            var epoch = _queries.SessionEpoch;
            if (!force)
            {
                await using var checkDb = await _contexts.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                var existingCount = await checkDb.Stocks.CountAsync(cancellationToken).ConfigureAwait(false);
                if (existingCount > 0 && epoch is not null && _syncedMasterEpoch == epoch)
                    return existingCount;
                if (epoch is null)
                    return existingCount;
            }
            else if (epoch is null)
            {
                return 0;
            }

            var syncedCount = 0;
            await _queries.ReadAsync("t8430",
                (query, _) => XingTrInput.Set(query, "t8430InBlock", ("gubun", "0")),
                query => new XingTrResponse("t8430", query),
                response =>
                {
                    syncedCount = SaveStockListResponse(response);
                    _syncedMasterEpoch = epoch;
                    StockListUpdated?.Invoke(this, EventArgs.Empty);
                    return false;
                },
                cancellationToken,
                XingRequestPriority.Interactive,
                paged: false,
                lifetime: TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            return syncedCount;
        }

        // 종목 리스트 가져오기
        private void t8430ReceiveData(XingTrResponse t8430)
        {
            SaveStockListResponse(t8430);
            _syncedMasterEpoch = _queries.SessionEpoch;
            // 종목 리스트 업데이트 이벤트 발생
            StockListUpdated?.Invoke(this, EventArgs.Empty);
        }

        private int SaveStockListResponse(XingTrResponse t8430)
        {
            using var db = _contexts.CreateDbContext();
            var existingMap = db.Stocks.ToDictionary(s => s.shcode, StringComparer.Ordinal);
            int count = t8430.GetBlockCount("t8430OutBlock");
            var saved = 0;
            for (int i = 0; i < count; i++)
            {
                var shcode = t8430.GetFieldData("t8430OutBlock", "shcode", i).Trim();
                if (string.IsNullOrWhiteSpace(shcode)) continue;
                var stock = new StockInfo
                {
                    shcode = shcode,
                    hname = t8430.GetFieldData("t8430OutBlock", "hname", i).Trim(),
                    expcode = t8430.GetFieldData("t8430OutBlock", "expcode", i).Trim(),
                    etfgubun = t8430.GetFieldData("t8430OutBlock", "etfgubun", i).Trim(),
                    gubun = t8430.GetFieldData("t8430OutBlock", "gubun", i).Trim()
                };
                if (!existingMap.TryGetValue(shcode, out var existingStock))
                {
                    db.Stocks.Add(stock);
                    existingMap[shcode] = stock;
                }
                else
                {
                    db.Entry(existingStock).CurrentValues.SetValues(stock);
                }
                saved++;
            }
            db.SaveChanges();
            return saved;
        }

        public async Task<List<StockInfo>> GetStockListAsync()
        {
            await using var db = await _contexts.CreateDbContextAsync();
            return await db.Stocks.AsNoTracking().ToListAsync();
        }
        public List<StockInfo> GetStockList()
        {
            using var db = _contexts.CreateDbContext();
            return db.Stocks.AsNoTracking().ToList();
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
