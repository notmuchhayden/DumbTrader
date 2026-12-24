using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

internal static class MarketDataChecks
{
    internal sealed class Factory(string path) : IDbContextFactory<DumbTraderDbContext>
    {
        public DumbTraderDbContext CreateDbContext() => new(new DbContextOptionsBuilder<DumbTraderDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource=path, Pooling=false }.ToString()).Options);
    }
    internal sealed class Clock(DateTimeOffset time) : TimeProvider
    {
        internal DateTimeOffset Now = time;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal static async Task StatsAsync(string path)
    {
        var factory = new MarketReadContextFactory(path);
        using var db = factory.CreateDbContext();
        Console.WriteLine($"Stock day {await db.StockChartDatas.CountAsync()} {await db.StockChartDatas.MinAsync(b=>b.date)}..{await db.StockChartDatas.MaxAsync(b=>b.date)}");
        Console.WriteLine($"Stock min {await db.StockMinuteBars.CountAsync()} {await db.StockMinuteBars.MinAsync(b=>b.TradeDate)}..{await db.StockMinuteBars.MaxAsync(b=>b.TradeDate)}");
        Console.WriteLine($"Future day {await db.OFutureDailyBars.CountAsync()} {await db.OFutureDailyBars.MinAsync(b=>b.TradeDate)}..{await db.OFutureDailyBars.MaxAsync(b=>b.TradeDate)}");
        Console.WriteLine($"Future min {await db.OFutureMinuteBars.CountAsync()} {await db.OFutureMinuteBars.MinAsync(b=>b.TradeDate)}..{await db.OFutureMinuteBars.MaxAsync(b=>b.TradeDate)}");
    }

    // Only copy the four public price tables. Never attach the account/order database
    // to a connection capable of modifying it.
    internal static async Task MigrateCopyAsync(string source)
    {
        var path = Path.Combine(Path.GetTempPath(),"dt-migrate-" + Guid.NewGuid().ToString("N") + ".db");
        var factory = new Factory(path);
        var token = CancellationToken.None;
        try
        {
            await using var read = new MarketReadContextFactory(source).CreateDbContext();
            await using var copy = factory.CreateDbContext();
            copy.EnsureCreatedAndExtended();
            async Task Copy<T>(IQueryable<T> query) where T:class
            {
                int count = 0;
                await foreach (var row in query.AsNoTracking().AsAsyncEnumerable())
                {
                    copy.Add(row);
                    if (++count % 512 == 0) { await copy.SaveChangesAsync(); copy.ChangeTracker.Clear(); }
                }
                await copy.SaveChangesAsync();
                copy.ChangeTracker.Clear();
                Console.WriteLine($"{typeof(T).Name}: {count} copied");
            }
            await Copy(read.StockMinuteBars);
            await Copy(read.StockChartDatas);
            await Copy(read.OFutureMinuteBars);
            await Copy(read.OFutureDailyBars);
            await copy.Database.OpenConnectionAsync();
            var sourceDb = (SqliteConnection)copy.Database.GetDbConnection();
            using var backup = new SqliteConnection("Data Source=:memory:");
            backup.Open();
            sourceDb.BackupDatabase(backup);
            long Measure(SqliteConnection db,string sql)
            {
                using var cmd=db.CreateCommand();
                cmd.CommandText=sql;
                return Convert.ToInt64(cmd.ExecuteScalar());
            }
            const string size="SELECT page_count*page_size FROM pragma_page_count(),pragma_page_size()";
            var initial=Measure(sourceDb,size);
            var now = DateTimeOffset.UtcNow;
            var imported = await new MarketDataStore(factory).ImportAsync(now,token,2);
            imported += await new MarketDataStore(factory).ImportAsync(now,token);
            var repeat = await new MarketDataStore(factory).ImportAsync(now,token);
            var stocks = await copy.StockMinuteBars.CountAsync()+await copy.StockChartDatas.CountAsync();
            var futures = await copy.OFutureMinuteBars.CountAsync()+await copy.OFutureDailyBars.CountAsync();
            var count = await copy.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM MarketBars").SingleAsync();
            var quarantine = await copy.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM MarketUnverifiedContracts").SingleAsync();
            Console.WriteLine($"input {stocks+futures}, stock history {count}, unverified futures {quarantine}, excluded {stocks-count}, repeat {repeat}");
            var stockMismatch=Measure(sourceDb,"""
                WITH original AS (
                  SELECT shcode AS symbol,date AS day,'0900' AS tm,1440 AS width,open,high,low,close,jdiff_vol AS volume
                  FROM StockChartDatas
                  UNION ALL SELECT Symbol,TradeDate,substr(TradeTime,1,4),1,Open,High,Low,Close,Volume FROM StockMinuteBars
                ), imported AS (
                  SELECT substr(s.Target,15) AS symbol,
                    strftime('%Y%m%d',(b.EventUtc/10000000-62135596800)+32400,'unixepoch') AS day,
                    strftime('%H%M',(b.EventUtc/10000000-62135596800)+32400,'unixepoch') AS tm,
                    s.Minutes AS width,json_extract(Payload,'$.Open'),json_extract(Payload,'$.High'),
                    json_extract(Payload,'$.Low'),json_extract(Payload,'$.Close'),json_extract(Payload,'$.Volume')
                  FROM MarketBars b JOIN MarketSeries s ON b.SeriesId=s.Id WHERE s.Environment='legacy'
                )
                SELECT count(*) FROM (SELECT * FROM imported EXCEPT SELECT * FROM original)
                """);
            var futureMismatch=Measure(sourceDb,"""
                WITH original AS (
                  SELECT 'OFutureDailyBars' AS origin,rowid AS id,Symbol,TradeDate,'' AS tm,1440 AS width,Open,High,Low,Close,Volume
                  FROM OFutureDailyBars UNION ALL
                  SELECT 'OFutureMinuteBars',rowid,Symbol,TradeDate,TradeTime,IntervalMinutes,Open,High,Low,Close,Volume FROM OFutureMinuteBars
                )
                SELECT count(*) FROM (
                  SELECT Source,LegacyId,Symbol,TradeDate,TradeTime,Minutes,json_extract(Payload,'$[0]'),
                    json_extract(Payload,'$[1]'),json_extract(Payload,'$[2]'),json_extract(Payload,'$[3]'),
                    json_extract(Payload,'$[4]') FROM MarketUnverifiedContracts
                  EXCEPT SELECT * FROM original
                )
                """);
            using var restored = new SqliteConnection("Data Source=:memory:");
            restored.Open();
            backup.BackupDatabase(restored);
            const string total = """
                SELECT (SELECT count(*) FROM StockMinuteBars)+(SELECT count(*) FROM StockChartDatas)+
                  (SELECT count(*) FROM OFutureMinuteBars)+(SELECT count(*) FROM OFutureDailyBars)
                """;
            if (Measure(restored,total)!=stocks+futures || Measure(restored,"SELECT count(*) FROM MarketBars")!=0 ||
                Measure(restored,"SELECT count(*) FROM pragma_integrity_check WHERE integrity_check!='ok'")!=0)
                throw new InvalidOperationException("backup restoration failure");
            Console.WriteLine($"DB bytes {initial} -> {Measure(sourceDb,size)}, stock mismatches {stockMismatch}, futures {futureMismatch}, restore passed.");
            if (stockMismatch+futureMismatch!=0 || imported!=count+quarantine || repeat!=0 || quarantine!=futures)
                throw new InvalidOperationException("migration totals mismatch");
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static async Task RunAsync()
    {
        static void Check(bool ok,string message)
        {
            if (!ok) throw new InvalidOperationException("Market data: " + message);
        }
        var path = Path.Combine(Path.GetTempPath(),"dt-market-" + Guid.NewGuid().ToString("N") + ".db");
        var factory = new Factory(path);
        try
        {
            var friday = new DateTimeOffset(2026,12,11,6,30,0,TimeSpan.Zero);
            var clock = new Clock(friday.AddDays(2));
            var stock = new SupervisorInstrument("Stock/KOSPI/123456","Stock","123456","테스트","KOSPI",null);
            var query = new BarQuery(stock,1,90);
            var key = MarketDataService.BarsKey("local",query);
            var ctx = new MarketReadContext(MarketUse.Research,clock.Now);
            var token = CancellationToken.None;
            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.EnsureCreatedAndExtended();
                db.EnsureCreatedAndExtended();
                db.Stocks.Add(new StockInfo { shcode=stock.Symbol,gubun="1" });
                await db.SaveChangesAsync();
            }
            var bell = new DateTimeOffset(2026,12,11,0,0,0,TimeSpan.Zero);
            using var migrationDb = new SqliteConnection("Data Source=:memory:");
            migrationDb.Open();
            var migration = new OpenFactory(migrationDb);
            using (var db = migration.CreateDbContext()) db.EnsureCreatedAndExtended();
            var archive = new MarketDataStore(migration);
            foreach (var width in new[] { 1,5,10 })
            {
                var label = bell.AddMinutes(width);
                var time = $"09{width:00}00";
                Check(LocalMarketReader.BrokerClose("t8412","20261211",time,width,MarketTime.Seoul,stock.Id)==label &&
                    LocalMarketReader.BrokerClose("o3103","20261211",time,width,MarketTime.Seoul,stock.Id)==label.AddMinutes(width) &&
                    LocalMarketReader.BrokerClose("t8412","20261211","090000",width,MarketTime.Seoul,stock.Id)==null,
                    "KRX broker close label is distinct from future or feed open");
                var oldKey = key with { Environment="migration", Minutes=width, Spec="regular/v1" };
                await archive.SaveAsync([MarketDataStore.Bar(oldKey,new(label,label.AddMinutes(width),
                    100,101,99,100,33,"t8412",friday))],friday,token);
            }
            var hkKey = MarketDataService.BarsKey("migration",new(new("OFuture/HKEX/HSIZ26@2026-12",
                "OFuture","HSIZ26","fixture","HKEX","2026-12"),5));
            var hkLegacy = hkKey with { Spec=hkKey.Spec.Replace(MarketDataStore.HkMinuteSpec,"regular/v1") };
            await archive.SaveAsync([MarketDataStore.Bar(hkLegacy,new(bell.AddMinutes(80),bell.AddMinutes(85),
                100,101,99,100,33,"o3103",friday))],friday,token);
            using (var db = migration.CreateDbContext())
            {
                db.Database.ExecuteSqlRaw("DELETE FROM MarketSchema WHERE Version IN (2,3)");
                db.EnsureCreatedAndExtended();
                db.EnsureCreatedAndExtended();
                Check(db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM MarketBars").Single()==8,
                    "migration preserves originals and does not duplicate on restart");
            }
            foreach (var width in new[] { 1,5,10 })
            {
                var migrated = await archive.ReadAsync<MarketBar>(key with { Environment="migration", Minutes=width },
                    MarketTable.MarketBars,ctx,1,token);
                Check(migrated.Single().Value is { } bar && bar.OpenUtc==bell && bar.ClosedUtc==bell.AddMinutes(width)
                    && bar.ReceivedUtc==friday && bar.Volume==33,"v1 to v2 close and receipt");
            }
            var correctedHk = (await archive.ReadAsync<MarketBar>(hkKey,MarketTable.MarketBars,ctx,1,token)).Single().Value;
            Check(correctedHk.OpenUtc==bell.AddMinutes(75) && correctedHk.ClosedUtc==bell.AddMinutes(80) &&
                correctedHk.ReceivedUtc==friday,"Hong Kong o3103 corrected once");
            var snapshot = new CodexSupervisorAnalyst.BarSnapshot(5,21,friday,105,90,100,50,99,true,0);
            Check(snapshot.UsableAt(friday) && !(snapshot with { Complete=false, Count=7 }).UsableAt(friday) &&
                !(snapshot with { Complete=false, LiveCount=1 }).UsableAt(friday) &&
                !snapshot.UsableAt(friday.AddMinutes(7)) && !snapshot.UsableAt(friday.AddSeconds(-1)),
                "AI partial, live-only, stale and future snapshots require repair");
            var minute = new StockMinuteBarStore(factory);
            await minute.SaveAsync([new(stock.Symbol,"20261101","0900",1,2,1,2,1,true)],clock.Now.Date,true);
            using (var db = factory.CreateDbContext()) Check(await db.StockMinuteBars.CountAsync()==1,"retention");
            var store = new MarketDataStore(factory);
            var service = new MarketDataService(store,new(factory),clock);
            var rows = Enumerable.Range(0,90).Select(i => new MarketBar(friday.AddMinutes(i-90),
                friday.AddMinutes(i-89),100,103,99,102,33,"t8412",friday.AddMinutes(1))).ToArray();
            var latest11 = rows[^11..];
            Check(CodexSupervisorAnalyst.RecentMinutes(latest11,friday)==11 &&
                CodexSupervisorAnalyst.RecentMinutes(latest11,friday.AddMinutes(1))==0 &&
                CodexSupervisorAnalyst.RecentMinutes(latest11.Where((b,i)=>i!=6).ToArray(),friday)==4 &&
                (snapshot with { Minutes=1,Complete=false,Count=11,Consecutive=11 }).UsableAt(friday) &&
                !(snapshot with { Minutes=1,Complete=false,Count=11,Consecutive=10 }).UsableAt(friday),
                "short readiness requires 11 contiguous current minutes");
            var recentHistory=Enumerable.Range(0,180).Select(i=>rows[0] with {
                OpenUtc=friday.AddMinutes(i-180),ClosedUtc=friday.AddMinutes(i-179) }).ToArray();
            Check(MarketDataService.TailRepair(recentHistory,friday.AddMinutes(3)) &&
                !MarketDataService.TailRepair(recentHistory,friday.AddMinutes(41)) &&
                !MarketDataService.TailRepair(recentHistory.Where((b,i)=>i!=40).ToArray(),friday),
                "tail repair does not conceal deeper gaps");
            await store.SaveAsync(rows.Where((b,i)=>i!=31).Select(b=>MarketDataStore.Bar(key,b)),clock.Now,token);
            var partial = await service.GetBarsAsync(query,ctx with { Purpose=MarketUse.Preview },token);
            Check(partial.Status == MarketStatus.Partial && partial.MissingRanges?.Length == 1,"interior missing minute");
            var gap = await service.GetBarsAsync(new(stock,5,18),ctx,token);
            Check(gap.Status == MarketStatus.Partial && gap.MissingRanges is [var missing] &&
                missing == new MarketRange(rows[30].OpenUtc,rows[34].ClosedUtc) &&
                gap.Items.Length == 17 && gap.Items.All(b => b.OpenUtc != rows[30].OpenUtc),
                "missing minute must not produce a five minute bar");
            await store.SaveAsync(rows.Select(b=>MarketDataStore.Bar(key,b)),clock.Now,token);
            var full = await service.GetBarsAsync(query,ctx,token);
            Check(full.Status==MarketStatus.Complete && full.Items.Length==90 && full.LastEventUtc==friday,"weekend restoration");
            var display = await service.StockMinutesAsync(stock.Symbol,[],clock.Now.Date,token);
            Check(display.Count==90 && display[0].TradeTime=="1400" && display[^1].TradeTime=="1529",
                "stock dashboard history");
            var five = await service.GetBarsAsync(new(stock,5,18),ctx,token);
            Check(five.Items.Length==18 && five.Items.All(b=>b.Volume==165),"archived 1m to 5m");
            foreach (int width in new[]{3,15})
            {
                var localView = await service.GetBarsAsync(new(stock,width,90/width),ctx,token);
                Check(localView.Status==MarketStatus.Complete && localView.Items.Length==90/width &&
                    localView.Items.All(b=>b.Volume==33*width && b.Source=="aggregate/1m"),"local 1m to "+width+"m");
            }
            var split = rows[0].OpenUtc.AddMinutes(3);
            var segmented = await new LocalMarketReader(factory).LoadAsync(store,key with { Minutes=5 },
                new(stock,5,18),ctx,[new(stock.Id,"20261211",rows[0].OpenUtc,split,"fixture",friday),
                    new(stock.Id,"20261211",split,friday,"fixture",friday)],token);
            Check(segmented.All(b=>b.OpenUtc>=split) && segmented.Length==17, "never aggregate across segments");
            var trailing = await service.GetBarsAsync(new(stock,5,17),ctx with { AsOfUtc=friday.AddMinutes(-1) },token);
            Check(trailing.Status==MarketStatus.Complete && trailing.Items.Length==17 &&
                trailing.Items[^1].ClosedUtc==friday.AddMinutes(-5),"four trailing minutes preserve full closed history");
            var ten = await service.GetBarsAsync(new(stock,10,9),ctx,token);
            Check(ten.Items.Length==9 && ten.Items.All(b=>b.Volume==330),"archived 1m to 10m");
            Check(!MarketTime.TryUtc(new DateTime(2026,11,1,1,30,0),MarketTime.FutureZone("CME")!,out _) &&
                !MarketTime.TryUtc(new DateTime(2026,3,8,2,30,0),MarketTime.FutureZone("CME")!,out _),"DST invalid or ambiguous");
            var contract = new SupervisorInstrument("OFuture/CME/TEST@2027-03","OFuture","TEST","fixture","CME","2027-03");
            var night = new TradingSession("local/"+contract.Id,"20261211",friday.AddHours(-17),friday.AddHours(3),"fixture",friday.AddHours(-18));
            await store.SaveAsync([],clock.Now,token,session:night);
            Check(MarketSessionResolver.LastClose(new(contract,5),friday,[night])==friday &&
                MarketSessionResolver.LastClose(new(contract,5),clock.Now,[night])==night.EndUtc,"overnight session");
            var hk = new SupervisorInstrument("OFuture/HKEX/HSIZ26@2026-12","OFuture","HSIZ26","fixture","HKEX","2026-12");
            var outer = new TradingSession("local/"+hk.Id,"20261211",bell.AddHours(-15),bell.AddHours(8),"o3105",bell);
            await store.SaveAsync([],clock.Now,token,session:outer);
            var hkHours = await service.SessionsAsync(hk,friday,token);
            Check(hkHours.Length==3 && hkHours[^1].EndUtc==bell.AddHours(-5) &&
                hkHours[1].StartUtc==bell.AddMinutes(75) &&
                LocalMarketReader.BrokerClose("o3103","20261211","092000",5,MarketTime.FutureZone("HKEX")!,hk.Id)==bell.AddMinutes(80) && !hkHours.Any(s=>s.StartUtc<=bell.AddHours(4) && bell.AddHours(4)<s.EndUtc) &&
                MarketSessionResolver.LastClose(new(hk,5),bell.AddHours(4.5),hkHours)==bell.AddHours(4),
                "verified HKEX index lunch excluded from chart gaps");
            var cus=hk with { Symbol="CUSF27",Id="OFuture/HKEX/CUSF27@2027-01",ContractMonth="2027-01" };
            var cusOuter=outer with { Target="local/"+cus.Id,StartUtc=bell.AddHours(-13),
                EndUtc=bell.AddHours(10.5),ReceivedUtc=bell.AddHours(-14) };
            await store.SaveAsync([],clock.Now,token,session:cusOuter);
            var cusHours=await service.SessionsAsync(cus,bell,token);
            Check(cusHours.Length==2 && cusHours[0].StartUtc==bell.AddMinutes(30) &&
                cusHours[0].EndUtc==cusOuter.EndUtc && cusHours[1].StartUtc==cusOuter.StartUtc &&
                cusHours[1].EndUtc==bell.AddHours(-5) &&
                await service.IsClosedAsync(cus,bell.AddMinutes(13),token) &&
                !await service.IsClosedAsync(cus,bell.AddMinutes(30),token) &&
                !await service.IsClosedAsync(cus,bell.AddHours(4),token) &&
                MarketCalendar.CusBreak(cus,bell.AddHours(10.5)) && !MarketCalendar.CusBreak(cus,bell.AddHours(11)) &&
                MarketSessionResolver.LastClose(new(cus,1),bell,cusHours)==bell.AddHours(-5),
                "CUS breaks 04:00-09:30 and 19:30-20:00 KST, no index lunch");
            var sessionEdge=new[] { bell.AddHours(-5),bell.AddMinutes(31) }.Select(end=>
                new MarketBar(end.AddMinutes(-1),end,1,1,1,1,1,"o3103",end)).ToArray();
            Check(CoveragePlanner.Assess(new(cus,1,2),new(MarketUse.LocalOnly,bell.AddMinutes(31)),
                sessionEdge,cusHours,"DB").Status==MarketStatus.Complete,
                "do not mark CUS intermission as missing minutes");
            Check(MarketCalendar.CusSegments(cusOuter with { EndUtc=bell.AddHours(3) }).First().EndUtc==bell.AddHours(3),
                "CUS cut-off cannot extend a shortened contract session");
            await store.SaveAsync([],clock.Now,token,session:outer with { Target="calendar/"+hk.Id,
                Source="calendar/open/test",EndUtc=bell.AddHours(3), ReceivedUtc=bell.AddMinutes(-1) });
            Check((await service.SessionsAsync(hk,friday,token)) is [{ Source:"calendar/open/test" }],
                "authoritative short session beats newer broad contract header");
            var earlyClose=new DateTimeOffset(2026,12,24,4,30,0,TimeSpan.Zero);
            var eve=outer with { TradingDay="20261224",StartUtc=earlyClose.AddHours(-19.5),
                EndUtc=earlyClose.AddHours(4),ReceivedUtc=earlyClose.AddHours(-1) };
            await store.SaveAsync([],earlyClose,token,session:eve);
            var eveHours=(await service.SessionsAsync(hk,earlyClose,token))
                .Where(s=>s.TradingDay==eve.TradingDay).ToArray();
            Check(eveHours.Length==2 && eveHours[0].StartUtc==earlyClose.AddMinutes(-195) &&
                eveHours[0].EndUtc==earlyClose && eveHours[1].StartUtc==eve.StartUtc &&
                eveHours[1].EndUtc==earlyClose.AddHours(-9.5) &&
                MarketSessionResolver.LastClose(new(hk,1),earlyClose.AddHours(2),eveHours)==earlyClose,
                "HKFE half day retains prior night and ends at 12:30 HKT despite a full-day o3105 span");
            foreach (var close in new[]{earlyClose,earlyClose.AddDays(7),earlyClose.AddDays(43)})
            {
                Check(!await service.IsClosedAsync(hk,close.AddMinutes(-30),token) &&
                    !await service.IsClosedAsync(hk,close.AddTicks(-1),token) &&
                    await service.IsClosedAsync(hk,close,token) &&
                    await service.IsClosedAsync(hk,close.AddHours(5),token) &&
                    await service.IsClosedAsync(hk,close.AddHours(13),token) &&
                    !await service.IsClosedAsync(cus,close.AddHours(2),token),
                    "HKFE index only: no lunch interruption or evening reopening on half days");
            }
            Check(!MarketCalendar.IndexSegments(eve with { StartUtc=eve.StartUtc.AddDays(1),
                EndUtc=eve.EndUtc.AddDays(1) }).Any() && await service.IsClosedAsync(hk,earlyClose.AddDays(1),token),
                "next contract header cannot restore a cancelled evening or holiday");
            Check(MarketCalendar.HongKongBreak(hk with { Symbol="HBIZ26",Exchange="HKFE" },earlyClose) &&
                !MarketCalendar.HongKongBreak(hk with { Symbol="MCAZ26" },earlyClose),
                "biotech index follows the half day, MSCI contracts are excluded");
            var eveService=new MarketDataService(new(factory),new(factory),new Clock(earlyClose.AddHours(1)));
            var afterClose=await eveService.GetBarsAsync(new(hk,1,210),
                new(MarketUse.LiveAnalysis,earlyClose.AddHours(1)),token);
            Check(afterClose.Reason=="SessionBreak","no live gap repair after half-day close");
            await store.SaveAsync([],earlyClose,token,session:eve with { Target="calendar/"+hk.Id,
                Source="calendar/open/test",StartUtc=earlyClose.AddHours(1),EndUtc=earlyClose.AddHours(2) });
            Check(!await service.IsClosedAsync(hk,earlyClose.AddHours(1),token),
                "explicit contract calendar wins over the bundled half-day rule");
            var corrected = rows[^1] with { ReceivedUtc=clock.Now, Close=101 };
            await store.SaveAsync([MarketDataStore.Bar(key,corrected)],clock.Now,token);
            await store.SaveAsync([MarketDataStore.Bar(key,corrected),MarketDataStore.Bar(key,rows[^1])],clock.Now,token);
            service = new(new(factory),new(factory),clock);
            var replay = await service.GetBarsAsync(query,new(MarketUse.Replay,clock.Now,friday.AddHours(1)),token);
            var latest = await service.GetBarsAsync(query,ctx,token);
            Check(replay.Items[^1].Close==102 && latest.Items[^1].Close==101 && latest.Items[^1].Revision==91,"revision and restart");
            var early = await service.GetBarsAsync(query,new(MarketUse.Replay,clock.Now,friday),token);
            Check(early.Items.Length==0,"late receipt");
            var other = new SupervisorInstrument("OFuture/CME/TEST@2027-03","OFuture","TEST","선물","CME","2027-06");
            Check((await service.GetBarsAsync(new(other,1),ctx,token)).Status==MarketStatus.Unavailable,"contract mismatch");
            var futureKey = MarketDataService.BarsKey("local",new(contract,1));
            await store.SaveAsync([MarketDataStore.Bar(futureKey,rows[^1] with { Source="o3103" })],clock.Now,token);
            var cmeChart = await service.FutureChartAsync(contract,friday.Date.AddDays(-2),friday.Date,token);
            Check(cmeChart.Minutes.Length==1 && cmeChart.Minutes[0].TradeTime=="002900","CME dashboard history");
            var research = new MonitoringResearchSnapshot(stock.Id,1)
            {
                Index = [new(friday,2740,friday)], InvestorForeign = [new(friday,10,friday)],
                RelativeStrength = [new(friday,1.7m,friday)]
            };
            await service.RecordResearchAsync(stock,research,null,()=>true,token);
            using var tape = new MonitoringTape();
            var ui = new MonitoringData(tape,factory:factory,marketData:service);
            var panels = new[] { "시장 지수","업종 대비 강도","외국인" };
            var chart = await ui.StoredChartAsync(stock,1,clock.Now,token,panels);
            Check(chart?.Series?.Count == 3 && chart.Bars.Length == 90 && ui.Capture(stock,clock.Now)==null,"display history isolated");
            var peer = stock with { Id="Stock/KOSPI/654321",Symbol="654321" };
            var second = await ui.StoredChartAsync(peer,1,clock.Now,token,panels);
            Check(second?.Series?.Count==2 && !second.Series.ContainsKey("업종 대비 강도"),"market vs instrument scope");
            var closed = new MonitoringSnapshot
            {
                StartedUtc=friday.AddHours(-1),Candles=[new(friday,friday,100,101,99,100,8,100,5,20,true)],
                Books=[new(friday,friday,[99],[101],[3],[2],20,2)],
                Profile=[new(100,8)]
            };
            using (var collector=new MarketDataService(store,new(factory),clock))
                collector.Observe(contract,1,closed);
            var future = await ui.StoredChartAsync(contract,1,clock.Now,token,["CVD","5단 잔량","가격대별 거래량"]);
            Check(future?.Depth?.BidSize==3 && future.Profile is [{Volume:8}] &&
                future.Series!["CVD"] is [{Value:5}],"CVD, profile and book persisted after stop");
            Check((await service.Store.ReportAsync("local",token)).Contains("시장 지수"),"DB diagnostics");
            using (var db = factory.CreateDbContext())
            {
                db.StockChartDatas.Add(new() { shcode=stock.Symbol,date="20261211",open=101,low=99,high=110,close=105,jdiff_vol=123 });
                await db.SaveChangesAsync();
            }
            await store.ImportAsync(clock.Now,token,1);
            Check(await new MarketDataStore(factory).ImportAsync(clock.Now,token)==1 &&
                await store.ImportAsync(clock.Now,token)==0,"migration resume");
            await store.FreezeAsync("test","[1]",clock.Now,token);
            await store.FreezeAsync("test","[1]",clock.Now,token);
            try { await store.FreezeAsync("test","[2]",clock.Now,token); throw new Exception("dataset replaced"); }
            catch (InvalidOperationException) { }
            await BackfillAsync(factory,clock,stock);
            await CalendarAndRollbackAsync(factory,clock,stock);
            var today = MarketTime.KoreaStart(new DateOnly(2026,12,21)).AddHours(10);
            var bundled = MarketCalendar.Bundled(today);
            var verified = MarketCalendar.Contiguous(bundled,today);
            if (verified.Length != 15 || verified[0].StartUtc != today.AddHours(-1) ||
                verified[0].EndUtc != today.AddHours(5.5) ||
                verified.Single(s=>s.TradingDay=="20261225").StartUtc != verified.Single(s=>s.TradingDay=="20261225").EndUtc ||
                verified[^1].StartUtc != today.AddDays(14) ||
                MarketCalendar.Contiguous(bundled,today.AddDays(15)).Length != 0 ||
                MarketCalendar.Contiguous(bundled.Where(s=>s.TradingDay!="20261222").ToArray(),today).Length != 1)
                throw new Exception("KRX holiday, special opening, gap or expiry");
            MarketBar traded = new(today.AddMinutes(-1),today,100,101,99,100,10,"t8412",today);
            var shortDay = MarketCalendar.ConfirmToday(("090000","120000"),today,[traded],verified);
            if (shortDay == null || shortDay.EndUtc != today.AddHours(2) ||
                MarketCalendar.ConfirmToday(("090000","153000"),today,[traded],[shortDay]) != null ||
                MarketCalendar.ConfirmToday(("090000","153000"),today.AddMinutes(3),[traded],[]) != null ||
                MarketCalendar.ConfirmToday(("090000","153000"),today,[traded with { Volume=0 }],[]) != null ||
                MarketCalendar.ConfirmToday(("090000","153000"),today,[traded],[]) == null)
                throw new Exception("KRX live session confirmation");
            using (var calendarService = new MarketDataService(new(factory),new(factory),new Clock(today)))
            {
                await calendarService.ImportCalendarAsync(null,token);
                var windows = calendarService.StockCalendar(today);
                var dayWindow = TradingWindow.Resolve(stock,TradingProfile.Default with { Horizon="Day" },
                    windows,today,ScalpingPolicy.Observation);
                Check(dayWindow?.EntryUntil == today.AddHours(5).AddMinutes(20) &&
                    dayWindow.Flatten == today.AddHours(5).AddMinutes(25) &&
                    calendarService.CalendarNotice.Contains("09:00~15:30"),"startup calendar and KST cutoffs");
                await calendarService.ImportCalendarAsync(Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".missing"),token);
                Check(calendarService.StockCalendar(today).Length == 0 && calendarService.CalendarNotice.Contains("차단"),
                    "bad explicit file cannot fall through to stored calendar");
            }
            await StorageFailuresAsync(factory,clock,stock);
            var fiveKey=MarketDataService.BarsKey("local",new(stock,5));
            await store.SaveAsync(five.Items.Select(b=>MarketDataStore.Bar(fiveKey,b)),clock.Now,token);
            var regimes=await service.RegimeAsync("Stock",[stock,peer],clock.Now,token);
            Check(regimes[stock.Symbol].Bars.SequenceEqual(five.Items.Select(b=>b.ToSupervisor())) &&
                !regimes.ContainsKey(peer.Symbol),"batch regime reuses the archived 5m input");
            await IndicatorRecoveryAsync(factory,clock,target:stock with { Symbol="876543",Id="Stock/KOSDAQ/876543",Exchange="KOSDAQ" });
            var durations = new List<double>();
            for (int i=0; i<406; i++)
            {
                var id = (100000 + i%203).ToString();
                var item = stock with { Id="Stock/KOSPI/"+id,Symbol=id };
                var sw = Stopwatch.StartNew();
                var result = await ui.StoredChartAsync(item,1,clock.Now.AddSeconds(i*5),token,panels);
                durations.Add(sw.Elapsed.TotalMilliseconds);
                Check(result?.Series?.Count==2,"rolling market series");
            }
            Console.WriteLine($"203 × 2 local rotations (virtual 5s steps), read P95 {durations.Order().ElementAt(385):F1}ms");
            Console.WriteLine("Market data: long history, coverage, as-of, restart, revision, panels passed. " + service.Diagnostics);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static async Task IndicatorRecoveryAsync(Factory factory,Clock clock,SupervisorInstrument target)
    {
        var at=clock.Now.AddDays(-2);
        var seen=at.AddSeconds(3);
        MonitoringPoint[] P(decimal value)=>[new(at,value,seen)];
        var input=new MonitoringResearchSnapshot(target.Id,1)
        {
            Index=P(1), Breadth=P(2), RelativeStrength=P(3), Program=P(4), InvestorForeign=P(5),
            InvestorInstitution=P(6), InvestorIndividual=P(7), Arbitrage=P(8), NonArbitrage=P(9),
            TradeFlow=P(10), TradeStrength=P(11)
        };
        var names=new[]{"시장 지수","시장 상승 비율","업종 대비 강도","프로그램","외국인","기관","개인",
            "차익","비차익","순체결 비율 · 조회","체결강도 · 조회"};
        using (var writer=new MarketDataService(new(factory),new(factory),clock))
            await writer.RecordResearchAsync(target,input,"111",()=>true,default);
        using var reader=new MarketDataService(new(factory),new(factory),clock);
        for (var i=0;i<names.Length;i++)
        {
            var q=new SeriesQuery(target,names[i],1,1,"111");
            var before=await reader.GetSeriesAsync(q,new(MarketUse.Replay,clock.Now,at),default);
            var after=await reader.GetSeriesAsync(q,new(MarketUse.Replay,clock.Now,seen),default);
            if (before.Items.Length!=0 || after.Items is not [var point] || point.Value!=i+1 ||
                point.ReceiptOnly!=(i is 1 or 2) || (point.Unit=="raw")!=(i is >=3 and <=8) ||
                point.ReceivedUtc!=seen || point.AtUtc!=at)
                throw new Exception($"Indicator attribution {names[i]}");
        }
        if ((await reader.GetSeriesAsync(new(target,"업종 대비 강도",1,1,"222"),
            new(MarketUse.LocalOnly,clock.Now),default)).Items.Length!=0) throw new Exception("sector leaked");
        Console.WriteLine("11 indicator histories: provenance, units, receipt cutoff and sector scope passed.");
    }

    private sealed class OpenFactory(SqliteConnection connection) : IDbContextFactory<DumbTraderDbContext>
    {
        public DumbTraderDbContext CreateDbContext() => new(new DbContextOptionsBuilder<DumbTraderDbContext>()
            .UseSqlite(connection).Options);
    }

    private static async Task StorageFailuresAsync(Factory factory,Clock clock,SupervisorInstrument stock)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token=deadline.Token;
        var key=MarketDataService.BarsKey("local",new(stock,1));
        using var service=new MarketDataService(new(factory),new(factory),clock);
        var context=new MarketReadContext(MarketUse.LocalOnly,clock.Now);
        var latest=(await service.GetBarsAsync(new(stock,1,1),context,token)).Items.Single();
        var rejected=MarketDataStore.Bar(key,latest with { Close=100,ReceivedUtc=clock.Now.AddSeconds(1) });
        using (var locked=factory.CreateDbContext())
        {
            await locked.Database.OpenConnectionAsync(token);
            using var tx=locked.Database.BeginTransaction();
            var elapsed=Stopwatch.StartNew();
            if (await service.SaveAsync([rejected],()=>true,token) || elapsed.Elapsed>TimeSpan.FromSeconds(6))
                throw new Exception("writer lock did not fail within the bound");
            tx.Rollback();
        }
        using var memory=new SqliteConnection("Data Source=:memory:");
        memory.Open();
        var limited=new OpenFactory(memory);
        using (var db=limited.CreateDbContext()) db.EnsureCreatedAndExtended();
        using var small=new MarketDataService(new(limited),new(limited),clock);
        if (!await small.SaveAsync([MarketDataStore.Bar(key,latest)],()=>true,token)) throw new Exception("seed data");
        using (var pragma=memory.CreateCommand())
        {
            pragma.CommandText="PRAGMA page_count";
            var pages=Convert.ToInt64(pragma.ExecuteScalar());
            pragma.CommandText="PRAGMA max_page_count="+pages;
            pragma.ExecuteScalar();
        }
        if (await small.SaveAsync([rejected with { Payload=new string('x',1024*1024) }],()=>true,token))
            throw new Exception("SQLite capacity limit ignored");
        foreach (var source in new[]{service,small})
        {
            var after=await source.GetBarsAsync(new(stock,1,1),context,token);
            if (after.Items.Length!=1 || after.Items[0].Close!=latest.Close || !source.Diagnostics.Contains("저장 실패 1"))
                throw new Exception("failed write damaged history");
        }
        Console.WriteLine("SQLite busy/full preserved the last committed bar.");
    }

    private static async Task CalendarAndRollbackAsync(Factory factory,Clock clock,SupervisorInstrument stock)
    {
        var token = CancellationToken.None;
        var target = stock with { Symbol="998877",Id="Stock/KOSPI/998877" };
        var query = new BarQuery(target,1440,LastSessions:20);
        var key = MarketDataService.BarsKey("local",query);
        var store = new MarketDataStore(factory);
        using var service = new MarketDataService(store,new(factory),clock);
        var ctx = new MarketReadContext(MarketUse.LocalOnly,clock.Now);
        var friday = MarketTime.KoreaStart(new DateOnly(2026,12,11));
        var days = Enumerable.Range(1,40).Select(n=>friday.AddDays(-n))
            .Where(d=>MarketTime.KoreaDay(d).DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Take(20).Reverse().ToArray();
        var rows = days.Select(d=>MarketDataStore.Bar(key,new(d.AddHours(9),d.AddHours(15.5),
            100,103,99,102,500,"t8410",d.AddHours(16)))).ToArray();
        await store.SaveAsync(rows.Take(19),clock.Now,token);
        var before = await service.GetBarsAsync(query,ctx,token);
        if (before.Items.Length!=19 || before.Status!=MarketStatus.Partial) throw new Exception("missing sessions");
        try { await store.SaveAsync(rows,clock.Now,token,()=>false); throw new Exception("stale write"); }
        catch (OperationCanceledException) { }
        if ((await service.GetBarsAsync(query,ctx,token)).Items.Length!=19) throw new Exception("transaction rollback");
        await store.SaveAsync(rows,clock.Now,token);
        if ((await service.GetBarsAsync(query,ctx,token)).Status!=MarketStatus.Partial)
            throw new Exception("missing Friday was inferred as a holiday");
        await store.SaveAsync([],clock.Now,token,session:new("local/"+target.Id,"20261211",friday,friday,
            "calendar/closed",friday.AddDays(-3)));
        var after = await service.GetBarsAsync(query,ctx,token);
        if (after.Status!=MarketStatus.Complete || after.Items.Length!=20)
            throw new Exception("confirmed holiday and 20 sessions");
        var earlier = await service.GetBarsAsync(query,ctx with { KnownAtUtc=days[10].AddHours(16) },token);
        if (earlier.Items.Length!=11) throw new Exception("visibility limit");
        var rejected = ctx with { Authorized=()=>false };
        try { await service.GetBarsAsync(query,rejected,token); throw new Exception("revoked access"); }
        catch (OperationCanceledException) { }
        const string calendar="""
        [{"target":"KRX","day":"20261214","source":"test","segments":[]},
         {"target":"KRX","day":"20261215","source":"test","segments":[
           {"startUtc":"2026-12-15T00:00:00Z","endUtc":"2026-12-15T02:00:00Z"},
           {"startUtc":"2026-12-15T03:00:00Z","endUtc":"2026-12-15T04:00:00Z"}]}]
        """;
        var sessionRows=MarketCalendar.Parse(calendar,clock.Now);
        await store.SaveAsync([],clock.Now,token,calendar:sessionRows);
        var version=store.Version;
        await store.SaveAsync([],clock.Now,token,calendar:MarketCalendar.Parse(calendar,clock.Now.AddSeconds(1)));
        var tuesday=MarketTime.KoreaStart(new DateOnly(2026,12,15));
        if (version!=store.Version || !await service.IsClosedAsync(stock,tuesday.AddDays(-1).AddHours(12),token) ||
            !await service.IsClosedAsync(stock,tuesday.AddHours(11.5),token) ||
            await service.IsClosedAsync(stock,tuesday.AddHours(12.5),token) ||
            await service.LastCloseAsync(new(stock,1),tuesday.AddHours(15),token)!=tuesday.AddHours(13))
            throw new Exception("split session and early closing");
        try { MarketCalendar.Parse(calendar.Replace("T03:00","T01:00"),clock.Now); throw new Exception("overlap"); }
        catch (InvalidDataException) { }
        Console.WriteLine("20-session calendar, split sessions, early close, rollback, authorization, known-at passed.");
    }

    private static async Task BackfillAsync(Factory factory,Clock clock,SupervisorInstrument stock)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        owner.SetApartmentState(ApartmentState.STA);
        owner.Start();
        var dispatcher = await ready.Task.WaitAsync(token);
        try
        {
            var session = DispatchProxy.Create<IXASessionService,XingQueryChecks.SessionProxy>();
            var fake = new XingQueryChecks.FakeBroker();
            var logs = Directory.CreateTempSubdirectory("chart-events-");
            using var journal = new XingTrafficLog(logs.FullName);
            if (journal.DisplayChart("t8412","analysis_result",1,"MissingRange",clock.Now,"first")!="first" ||
                journal.DisplayChart("t8412","analysis_result",1,"MissingRange",clock.Now.AddSeconds(5),"again")!="" ||
                journal.DisplayChart("o3103","analysis_result",1,"MissingRange",clock.Now,"other")!="other" ||
                journal.DisplayChart("t8412","analysis_result",1,"Complete",clock.Now,"ok")!="ok" ||
                !journal.DisplayChart("t8412","analysis_result",1,"MissingRange",clock.Now.AddMinutes(1),"next").Contains("1건 생략"))
                throw new Exception("chart display coalescing must preserve recoveries and separate markets");
            var scheduler = new XingTrQuerySchedulerService { TrafficLog = journal };
            using var executor = await dispatcher.InvokeAsync(() => new XingQueryExecutor(scheduler,session,
                new LoggingService(),dispatcher,fake.CreateQuery)).Task;
            var catalog = new BrokerQueryCatalog(executor,clock);
            var coordinator = new BackfillCoordinator(executor,clock);
            using var service = new MarketDataService(new(factory),new(factory),clock,catalog,session,
                scheduler:scheduler,backfill:coordinator);
            var target=stock with { Id="Stock/KOSPI/005930",Symbol="005930" };
            int reserved=0;
            var context = new MarketReadContext(MarketUse.Research,clock.Now,
                Reserve:()=>Interlocked.Increment(ref reserved)<=1,Authorized:()=>true);
            var query = new BarQuery(target,1,41);
            using var stop = new CancellationTokenSource();
            var cancel = service.GetBarsAsync(query,context,stop.Token);
            var work = Enumerable.Range(0,20).Select(_=>service.GetBarsAsync(query,context,token)).ToArray();
            var sent=await fake.NextAsync(token);
            while (coordinator.Joined < 20) await Task.Delay(10,token);
            stop.Cancel();
            try { await cancel; throw new InvalidOperationException("not cancelled"); }
            catch (OperationCanceledException) { }
            await dispatcher.InvokeAsync(() =>
            {
                sent.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=target.Symbol }];
                sent.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,41).Select(i=>new Dictionary<string,string>
                {
                    ["date"]="20261211",["time"]=new TimeOnly(15,30).AddMinutes(-i).ToString("HHmmss"),
                    ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="4"
                }).ToArray());
            }).Task;
            var results = await Task.WhenAll(work).WaitAsync(token);
            if (results.Any(r=>r.Status!=MarketStatus.Complete || r.Items.Length!=41 || !r.Persisted))
                throw new InvalidOperationException($"incomplete response {results[0].Status} {results[0].Reason}");
            using var restarted = new MarketDataService(new(factory),new(factory),clock,catalog,session,backfill:coordinator);
            var pinned=await restarted.GetBarsAsync(query,context with { Purpose=MarketUse.Chart },token);
            if (pinned.Status!=MarketStatus.Complete || pinned.Items.Length!=41 || pinned.Source!="DB" ||
                reserved!=1 || scheduler.Transmissions!=1 || fake.TryTake())
                throw new InvalidOperationException("pinning a complete weekend chart caused a repeated request");
            var tools = new MarketResearchTools(catalog,restarted);
            var evidence = await tools.ExecuteAsync("get_market_bars","market/data/0",target,null,"1","41",null,null,context,token);
            if (!evidence.Data.Contains("\"count\":41") || evidence.SupportsEntry || reserved!=1 || fake.TryTake() ||
                scheduler.Transmissions!=1 || CodexSupervisorAnalyst.MarketSchema.Contains("run_tr"))
                throw new InvalidOperationException("Unexpected TR on AI restart or unsafe evidence.");
            Console.WriteLine("20 consumers + cancellation, one transmission, zero on pin and AI restart.");
            var first = new DateOnly(2026,12,7);
            var epoch = executor.SessionEpoch!.Value;
            Task<BackfillCoordinator.Batch> Range(int start,int end) =>
                coordinator.FillAsync(target,1,first.AddDays(start),first.AddDays(end),epoch,"local",
                    ()=>true,()=>true,null,token);
            var left=Range(0,2);
            var leftPage=await fake.NextAsync(token);
            var right=Range(1,4);
            async Task Respond(XingQueryChecks.Sent page,string day,bool next=false)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    page.Query.IsNext=next;
                    page.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=target.Symbol,
                        ["cts_date"]=day, ["cts_time"]="093000" }];
                    page.Query.RespondRows("t8412OutBlock1",new Dictionary<string,string> {
                        ["date"]=day,["time"]="093000",["open"]="101",["high"]="103",["low"]="99",
                        ["close"]="102",["jdiff_vol"]="6" });
                }).Task;
            }
            await Respond(leftPage,"20261209");
            var rightPage=await fake.NextAsync(token);
            if (rightPage.Input["sdate"]!="20261210" || rightPage.Input["edate"]!="20261211")
                throw new InvalidOperationException("duplicate overlap");
            await Respond(rightPage,"20261211");
            if ((await left).Bars.Length!=1 || (await right).Bars.Length!=2 || scheduler.Transmissions!=3)
                throw new InvalidOperationException("partial merge");
            int pages=0;
            var limited=coordinator.FillAsync(target,1,first,first.AddDays(4),epoch,"local",
                ()=>true,()=>++pages==1,(data,valid,t)=>service.SaveAsync(data.Select(b=>
                    MarketDataStore.Bar(MarketDataService.BarsKey("local",query),b)),valid,t),token);
            await Respond(await fake.NextAsync(token),"20261210",true);
            var partial=await limited.WaitAsync(token);
            var restored=await restarted.GetBarsAsync(new(target,1,60,MarketSessionResolver.Dates(target,
                first.AddDays(3),first.AddDays(3))),new(MarketUse.LocalOnly,clock.Now),token);
            if (partial.Failure==null || partial.Bars.Length!=1 || !partial.Persisted || restored.Items.Length!=1 ||
                scheduler.Transmissions!=4 || fake.TryTake()) throw new InvalidOperationException("lost earlier page");
            var flowContext=context with { Reserve=()=>true };
            var flow=service.GetInvestorDaysAsync(target,"2026-12-11","2026-12-11",flowContext,token);
            var flowPage=await fake.NextAsync(token);
            if (flowPage.Code!="t1702") throw new Exception("unexpected flow provider");
            await dispatcher.InvokeAsync(()=>flowPage.Query.Respond("t1702OutBlock1",
                new() { ["date"]="20261211",["tjj0016"]="20",["tjj0018"]="-12",["close"]="120" })).Task;
            var firstFlow=await flow;
            var secondFlow=await restarted.GetInvestorDaysAsync(target,"2026-12-11","2026-12-11",flowContext,token);
            if (firstFlow.Status!=MarketStatus.Complete || secondFlow.Source!="DB" ||
                secondFlow.Items is not [{ForeignNet:20,InstitutionNet:-12}] || scheduler.Transmissions!=5)
                throw new InvalidOperationException("dated investor data "+firstFlow.Reason);
            using var schema=System.Text.Json.JsonDocument.Parse(CodexSupervisorAnalyst.MarketSchema);
            if (schema.RootElement.GetProperty("properties").TryGetProperty("QueryId",out _) ||
                !CodexSupervisorAnalyst.MarketSchema.Contains("get_market_bars"))
                throw new Exception("AI schema exposed the old protocol");
            var flags=new[] { "DUMBTRADER_MARKET_STOCK_LIVE", "DUMBTRADER_MARKET_STOCK_CHART","DUMBTRADER_BACKFILL" };
            var original=flags.ToDictionary(k=>k,Environment.GetEnvironmentVariable);
            try
            {
                var sample=results[0].Items.Select(b=>b.ToSupervisor()).ToArray();
                var invalid=sample.Select(b=>b with { High=1 }).ToArray();
                Environment.SetEnvironmentVariable(flags[0],"Compare");
                if (!ReferenceEquals(service.ValidateLiveBars(target,1,epoch,invalid,clock.Now),invalid))
                    throw new Exception("comparison overrode live reads");
                Environment.SetEnvironmentVariable(flags[0],"Enabled");
                if (!service.ValidateLiveBars(target,1,epoch,sample,clock.Now).SequenceEqual(sample))
                    throw new Exception("live normalization drift");
                var recent = await service.RecentConfirmedAsync(target,1,epoch,token);
                if (recent == null || !recent.SequenceEqual(sample) || fake.TryTake() ||
                    await restarted.RecentConfirmedAsync(target,1,epoch,token) != null ||
                    await service.RecentConfirmedAsync(target,1,epoch-1,token) != null)
                    throw new Exception("DB reuse must match the exact live response and session");
                var savedTime = clock.Now;
                clock.Now = savedTime.AddSeconds(30);
                if (await service.RecentConfirmedAsync(target,1,epoch,token) != null)
                    throw new Exception("expired confirmation reused");
                clock.Now = savedTime;
                try { service.ValidateLiveBars(target,1,epoch,invalid,clock.Now); throw new Exception("bad live bar"); }
                catch (InvalidOperationException) { }
                try { service.ValidateLiveBars(target,1,epoch-1,sample,clock.Now); throw new Exception("stale epoch"); }
                catch (OperationCanceledException) { }
                Environment.SetEnvironmentVariable(flags[1],"Legacy");
                if (service.Mode(target,"CHART")!=MarketMode.Legacy || service.Mode(target,"AI")!=MarketMode.Enabled)
                    throw new Exception("consumer rollback isolation");
                Environment.SetEnvironmentVariable(flags[2],"0");
                var noRemote = await service.GetBarsAsync(new(target,10),flowContext,token);
                var unavailable=await tools.ExecuteAsync("get_instrument_info","market/data/1",target,null,null,null,null,null,flowContext,token);
                if (noRemote.Status==MarketStatus.Complete || !unavailable.Data.Contains("LocalOnly") ||
                    scheduler.Transmissions!=5 || fake.TryTake()) throw new Exception("disabled backfill emitted a TR");
            }
            finally { foreach (var pair in original) Environment.SetEnvironmentVariable(pair.Key,pair.Value); }
            await SupervisorChecks.CheckAnalystAsync(executor,token,service,clock);
            if (scheduler.Transmissions!=5 || fake.TryTake()) throw new Exception("unexpected AI history request");
            var paired = stock with { Id="Stock/KOSPI/999991", Symbol="999991" };
            int sends=0;
            var live = new MarketReadContext(MarketUse.LiveAnalysis,clock.Now.AddDays(-2).AddMinutes(-1),
                Reserve:()=>++sends==1,Authorized:()=>true);
            var pairId = Guid.NewGuid();
            // Existing, non-empty, gapped local history must not suppress the paired remote repair.
            var partialKey = MarketDataService.BarsKey(service.EnvironmentId,new(paired,1,21));
            var seed = Enumerable.Range(0,15).Where(i=>i!=7).Select(i=>
            {
                var end = live.AsOfUtc.AddMinutes(-i);
                return MarketDataStore.Bar(partialKey,new(end.AddMinutes(-1),end,100,103,99,101,4,"t8412",end));
            });
            await service.Store.SaveAsync(seed,clock.Now,token);
            var initial = await service.GetBarsAsync(new(paired,1,21),live with { Purpose=MarketUse.LocalOnly },token);
            if (initial.Items.Length != 14 || initial.Status != MarketStatus.Partial || initial.MissingRanges?.Length != 1)
                throw new Exception("partial history fixture");
            var minute = service.GetBarsAsync(new(paired,1,21) { MinutePairId=pairId },live,token);
            var page1 = await fake.NextAsync(token);
            if (page1.Code!="t8412" || page1.Input["ncnt"]!="1" || page1.Input["qrycnt"]!="220")
                throw new Exception("paired history request");
            await dispatcher.InvokeAsync(() =>
            {
                page1.Query.IsNext = true;
                page1.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=paired.Symbol }];
                page1.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,110).Select(i=>new Dictionary<string,string>
                {
                    ["date"]="20261211",["time"]=new TimeOnly(15,30).AddMinutes(-i).ToString("HHmmss"),
                    ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="4"
                }).ToArray());
            }).Task;
            var oneMinute = await minute;
            var fiveMinutes = await service.GetBarsAsync(new(paired,5,21) { MinutePairId=pairId },live,token);
            if (oneMinute.Status!=MarketStatus.Complete || oneMinute.Items.Length!=21 || fiveMinutes.Status!=MarketStatus.Complete ||
                fiveMinutes.Items.Length!=21 || fiveMinutes.Items.Any(b=>b.Volume!=20 || b.Source!="aggregate/1m") ||
                sends!=1 || scheduler.Transmissions!=6 || fake.TryTake())
                throw new Exception($"paired charts {oneMinute.Items.Length} {fiveMinutes.Items.Length} {fiveMinutes.Reason} sends={sends}");
            var lastDay = new DateOnly(2026,12,11);
            BarQuery Daily(int lookback) => new(paired,1440,lookback+1,
                MarketSessionResolver.Dates(paired,lastDay.AddDays(-lookback),lastDay));
            var shortRead = service.GetBarsAsync(Daily(0),flowContext,token);
            var daily = await fake.NextAsync(token);
            if (daily.Code!="t8410" || daily.Input["sdate"]!="20261113") throw new Exception("daily window");
            await dispatcher.InvokeAsync(() =>
            {
                daily.Query.Output["t8410OutBlock"]=[new(){ ["shcode"]=paired.Symbol }];
                daily.Query.RespondRows("t8410OutBlock1",new[]{"20261210","20261211"}.Select(day=>new Dictionary<string,string>
                {
                    ["date"]=day,["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="4"
                }).ToArray());
            }).Task;
            var narrow = await shortRead;
            var wide = await service.GetBarsAsync(Daily(1),flowContext with { Reserve=()=>false },token);
            if (narrow.Items.Length!=1 || wide.Items.Length!=2 || narrow.Items[0].OpenUtc!=wide.Items[1].OpenUtc ||
                scheduler.Transmissions!=7 || fake.TryTake())
                throw new Exception($"daily history scope {narrow.Items.Length} {wide.Items.Length} {wide.Reason}");
            await VerifyPreOpenAsync(factory,stock,executor,session,scheduler,dispatcher,fake,epoch,token);
            await CaptureAndReconnectAsync(factory,clock,target,catalog,session,coordinator,dispatcher,fake,epoch,token);
            journal.Dispose();
            var lines = logs.GetFiles("chart-*.jsonl").SelectMany(f=>File.ReadLines(f.FullName)).ToArray();
            var events = lines.Select(line=>System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(line)).ToArray();
            if (!events.Any(e=>e.GetProperty("action").GetString()=="analysis_window" &&
                e.GetProperty("coverage").GetString()=="Complete" && e.GetProperty("rows").GetInt32()==21))
                throw new Exception("candidate coverage must include complete five-minute windows");
            var pairEvents = events.Where(e=>e.GetProperty("groupId").GetString()==pairId.ToString() &&
                e.GetProperty("action").GetString()!="analysis_result").ToArray();
            if (!events.Any(e=>e.GetProperty("groupId").GetString()==pairId.ToString() &&
                e.GetProperty("action").GetString()=="analysis_result" && e.GetProperty("coverage").GetString()=="Complete"))
                throw new Exception("missing final analysis coverage");
            if (pairEvents.Length!=2 || pairEvents[0].GetProperty("action").GetString()!="preload" ||
                pairEvents[0].GetProperty("rows").GetInt32()!=109 || pairEvents[1].GetProperty("action").GetString()!="local_5m" ||
                pairEvents[1].GetProperty("aggregated").GetInt32()!=21 ||
                events.Count(e=>e.GetProperty("action").GetString()=="backfill_join")!=coordinator.Joined ||
                !events.Any(e=>e.GetProperty("code").GetString()=="t8410" && e.GetProperty("action").GetString()=="cache_hit") ||
                lines.Any(line=>line.Contains(paired.Id))) throw new Exception("chart reuse telemetry");
            logs.Delete(true);
            Console.WriteLine("Semantic analyst CLI fixture and evidence passed, extra TR 0.");
            Console.WriteLine("Overlapping windows, page budget recovery, DB investor flow, live checks and rollback passed.");
        }
        finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
    }

    private static async Task VerifyPreOpenAsync(Factory factory, SupervisorInstrument stock,
        XingQueryExecutor executor, IXASessionService session, XingTrQuerySchedulerService scheduler,
        Dispatcher dispatcher, XingQueryChecks.FakeBroker fake, long epoch, CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("preopen-");
        var open = MarketTime.KoreaStart(new DateOnly(2026,12,14)).AddHours(9);
        var clock = new Clock(open.AddMinutes(-15));
        var catalog = new BrokerQueryCatalog(executor,clock);
        using var service = new MarketDataService(new(factory),new(factory),clock,catalog,session,scheduler:scheduler);
        using var news = new SupervisorNews(clock);
        var options = new StrategyCandidateRepository(root.FullName);
        var analyst = new CodexSupervisorAnalyst(new(options),options,new(catalog,service),
            new(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor")),news,clock,
            new(Path.Combine(root.FullName,"warm.db")),scheduler:scheduler);
        var full = stock with { Id="Stock/KOSPI/991100", Symbol="991100" };
        var partial = stock with { Id="Stock/KOSPI/991101", Symbol="991101" };
        var close = open.AddDays(-3).AddHours(6.5);
        foreach (var item in new[]{full,partial})
        {
            var key = MarketDataService.BarsKey(service.EnvironmentId,new(item,1,21));
            var seed = Enumerable.Range(0,item == full ? 105 : 10).Select(i =>
            {
                var end = close.AddMinutes(-i);
                return MarketDataStore.Bar(key,new(end.AddMinutes(-1),end,100,103,99,101,4,"t8412",end));
            });
            await service.Store.SaveAsync(seed,clock.Now,token);
        }
        var sends = 0;
        var warming = analyst.PrepareBarsAsync([full,partial],epoch,()=>true,
            ()=>Interlocked.Increment(ref sends)==1,token,open);
        var request = await fake.NextAsync(token);
        if (request.Code!="t8412" || request.Input["shcode"]!=partial.Symbol ||
            request.Input["ncnt"]!="1" || request.Input["qrycnt"]!="220")
            throw new Exception("pre-open must repair the partial pair only");
        await dispatcher.InvokeAsync(() =>
        {
            request.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=partial.Symbol }];
            request.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,220).Select(i=>new Dictionary<string,string>
            {
                ["date"]="20261211",["time"]=new TimeOnly(15,30).AddMinutes(-i).ToString("HHmmss"),
                ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="4"
            }).ToArray());
        }).Task;
        var prepared = await warming;
        var repaired = await service.GetBarsAsync(new(partial,5,21),new(MarketUse.LocalOnly,clock.Now),token);
        if (!new[]{1,3,5}.All(w=>prepared[full.Id].Any(b=>b.Minutes==w && b.Complete && !b.UsableAt(clock.Now))) ||
            !new[]{1,3,5,10}.All(w=>prepared[partial.Id].Any(b=>b.Minutes==w && b.Complete && !b.UsableAt(clock.Now))) ||
            repaired.Status!=MarketStatus.Complete || repaired.Items.Length!=21 || sends!=1 || fake.TryTake())
            throw new Exception("pre-open repair or stale history safety");
        var extra = stock with { Id="Stock/KOSPI/991102", Symbol="991102" };
        var supplement = analyst.PrepareBarsAsync([extra],epoch,()=>true,
            ()=>Interlocked.Increment(ref sends)==2,token,fiveOnly:true);
        var fiveRequest = await fake.NextAsync(token);
        if (fiveRequest.Code!="t8412" || fiveRequest.Input["shcode"]!=extra.Symbol || fiveRequest.Input["ncnt"]!="5")
            throw new Exception("background preparation must request only 5m");
        await dispatcher.InvokeAsync(() =>
        {
            fiveRequest.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=extra.Symbol }];
            fiveRequest.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,21).Select(i=>new Dictionary<string,string>
            {
                ["date"]="20261211",["time"]=new TimeOnly(15,30).AddMinutes(-5*i).ToString("HHmmss"),
                ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="40"
            }).ToArray());
        }).Task;
        var supplemented = await supplement;
        if (supplemented.GetValueOrDefault(extra.Id) is not [{ Minutes:5, Complete:true }] || sends!=2 || fake.TryTake())
        {
            var cached = await service.GetBarsAsync(new(extra,5,21),new(MarketUse.LocalOnly,clock.Now),token);
            throw new Exception($"bounded 5m supplement sends={sends} results={supplemented.Count} cached={cached.Items.Length} reason={cached.Reason} received={cached.Items.LastOrDefault()?.ReceivedUtc} now={clock.Now}");
        }
        Console.WriteLine("Background 5m-only preparation and pre-open paired repair passed.");
        // 105 minutes supply 21 five-minute buckets but only ten full 10m bars.
        // Use the broker's 10m page once, without inventing earlier one-minute samples.
        clock.Now = open.AddHours(4);
        var gap = stock with { Id="Stock/KOSPI/991103", Symbol="991103" };
        var minuteKey = MarketDataService.BarsKey(service.EnvironmentId,new(gap,1,21));
        await service.Store.SaveAsync(Enumerable.Range(0,105).Select(i=>
        {
            var end = clock.Now.AddMinutes(-i);
            return MarketDataStore.Bar(minuteKey,new(end.AddMinutes(-1),end,100,103,99,101,4,"t8412",end));
        }),clock.Now,token);
        var native = analyst.PrepareBarsAsync([gap],epoch,()=>true,()=>Interlocked.Increment(ref sends)==3,
            token,supplement:true);
        var ten = await fake.NextAsync(token);
        if (ten.Code!="t8412" || ten.Input["shcode"]!=gap.Symbol || ten.Input["ncnt"]!="10")
            throw new Exception("repair should request only the missing native 10m interval");
        await dispatcher.InvokeAsync(() =>
        {
            ten.Query.Output["t8412OutBlock"]=[new(){ ["shcode"]=gap.Symbol }];
            ten.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,21).Select(i=>new Dictionary<string,string>
            {
                ["date"]="20261214",["time"]=new TimeOnly(13,0).AddMinutes(-10*i).ToString("HHmmss"),
                ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="40"
            }).ToArray());
        }).Task;
        var ready = (await native)[gap.Id];
        if (sends!=3 || fake.TryTake() || !new[]{1,3,5,10}.All(width=>ready.Any(b=>
            b.Minutes==width && b.Complete && b.UsableAt(clock.Now))))
            throw new Exception("one native repair should complete the analysis windows");
        Console.WriteLine("Native 10m supplement completed all four analysis windows with one request.");
        await VerifyPreviousSessionAsync(factory,stock,executor,session,scheduler,dispatcher,fake,epoch,token);
    }

    private static async Task VerifyPreviousSessionAsync(Factory factory,SupervisorInstrument stock,
        XingQueryExecutor executor,IXASessionService session,XingTrQuerySchedulerService scheduler,
        Dispatcher dispatcher,XingQueryChecks.FakeBroker fake,long epoch,CancellationToken token)
    {
        var open=MarketTime.KoreaStart(new DateOnly(2026,12,23)).AddHours(9);
        var clock=new Clock(open.AddMinutes(-15));
        var catalog=new BrokerQueryCatalog(executor,clock);
        using var service=new MarketDataService(new(factory),new(factory),clock,catalog,session,
            scheduler:scheduler,backfill:new(executor,clock));
        var sessions=MarketCalendar.Bundled(clock.Now);
        if (MarketDataService.OpeningMinuteCount(sessions,open.AddMinutes(13))!=13 ||
            MarketDataService.OpeningMinuteCount(sessions,open.AddMinutes(39))!=null ||
            MarketDataService.PreviousStockSession(sessions,open)?.TradingDay!="20261222" ||
            MarketDataService.PreviousStockSession(sessions,open.AddDays(5))?.TradingDay!="20261224" ||
            MarketDataService.PreviousStockSession(sessions.Where(s=>s.TradingDay!="20261222").ToArray(),open)!=null)
            throw new Exception("previous session must respect holidays and unknown weekdays");
        await service.Store.SaveAsync([],clock.Now,token,calendar:sessions);
        var item=stock with { Id="Stock/KOSPI/991104",Symbol="991104" };
        int sends=0;
        bool Reserve()=>Interlocked.Increment(ref sends)==1;
        var repair=service.RepairPreviousStockAsync(item,clock.Now,()=>true,Reserve,token);
        var request=await fake.NextAsync(token);
        if (request.Code!="t8412" || request.Input["shcode"]!=item.Symbol ||
            request.Input["qrycnt"]!="1000" || request.Input["sdate"]!="20261222" ||
            request.Input["edate"]!="20261222" || request.Input["ncnt"]!="1")
            throw new Exception("previous-session repair needs an explicit trading date");
        await dispatcher.InvokeAsync(()=>
        {
            request.Query.Output["t8412OutBlock"]=[new(){["shcode"]=item.Symbol}];
            request.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,220).Select(i=>new Dictionary<string,string>
            {
                ["date"]="20261222",["time"]=new TimeOnly(15,20).AddMinutes(-i).ToString("HHmmss"),
                ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="40"
            }).ToArray());
        }).Task;
        if (!await repair || await service.RepairPreviousStockAsync(item,clock.Now,()=>true,Reserve,token) ||
            sends!=1 || fake.TryTake()) throw new Exception("duplicate previous session page");

        // A complete previous-session tail (220 continuous bars and the closing print)
        // may still carry a broker cursor for earlier data. Allow just one transmission.
        var paged=stock with { Id="Stock/KOSPI/991105",Symbol="991105" };
        var end=open.AddDays(-1).AddHours(6.5);
        var range=new MarketRange(end.AddMinutes(-230),end);
        var query=new BarQuery(paged,1,230,range);
        int attempts=0;
        var live=new MarketReadContext(MarketUse.LiveAnalysis,clock.Now,Reserve:()=>++attempts==1);
        var before=scheduler.Transmissions;
        var read=service.GetBarsAsync(query,live,token);
        var page=await fake.NextAsync(token);
        await dispatcher.InvokeAsync(()=>
        {
            page.Query.IsNext=true;
            page.Query.Output["t8412OutBlock"]=[new(){["shcode"]=paged.Symbol,
                ["cts_date"]="20261222",["cts_time"]="114000"}];
            page.Query.RespondRows("t8412OutBlock1",Enumerable.Range(0,221).Select(i=>new Dictionary<string,string>
            {
                ["date"]="20261222",["time"]=i==0 ? "153000" : new TimeOnly(15,20).AddMinutes(1-i).ToString("HHmmss"),
                ["open"]="100",["high"]="103",["low"]="99",["close"]="101",["jdiff_vol"]="40"
            }).ToArray());
        }).Task;
        var complete=await read.WaitAsync(token);
        if (complete is not {Status:MarketStatus.Complete,Items.Length:221,Reason:null,RetryAfterUtc:null,Persisted:true} ||
            attempts!=2 || scheduler.Transmissions!=before+1 || fake.TryTake())
            throw new Exception($"covered previous page misclassified: {complete.Status} {complete.Reason} {complete.Items.Length} rows, {attempts} reservations");
        var saved=new BackfillCoordinator.Batch(complete.Items,true,"budget_exhausted");
        var gap=CoveragePlanner.Assess(query,live,complete.Items[70..],sessions,"Mixed");
        if (gap.Reason!="MissingRange" || MarketDataService.CoveredPreviousStockRepair(query,live,sessions,gap,saved) ||
            MarketDataService.CoveredPreviousStockRepair(query,live,[],complete,saved) ||
            MarketDataService.CoveredPreviousStockRepair(query,live,sessions,complete,saved with {Persisted=false}) ||
            MarketDataService.CoveredPreviousStockRepair(query,live,sessions,complete,saved with {Failure="PartialPage"}) ||
            MarketDataService.CoveredPreviousStockRepair(query,live,sessions,complete,saved with {Failure="contract_mismatch"}))
            throw new Exception("coverage gaps, unknown sessions, failed saves and provider errors must not be waived");
        var key=MarketDataService.BarsKey(service.EnvironmentId,new(item,1));
        clock.Now=open.AddMinutes(11);
        await service.Store.SaveAsync(Enumerable.Range(0,11).Select(i=>MarketDataStore.Bar(key,
            new(open.AddMinutes(i),open.AddMinutes(i+1),100,103,99,101,4,"t8412",clock.Now))),clock.Now,token);
        using var news=new SupervisorNews(clock);
        var root=Directory.CreateTempSubdirectory("minute-recovery-");
        var options=new StrategyCandidateRepository(root.FullName);
        var analyst=new CodexSupervisorAnalyst(new(options),options,new(catalog,service),
            new(Path.Combine(AppContext.BaseDirectory,"strategy","supervisor")),news,clock,
            new(Path.Combine(root.FullName,"minute.db")));
        var prepared=await analyst.PrepareBarsAsync([item],epoch,()=>true,Reserve,token);
        if (prepared[item.Id].Single(b=>b.Minutes==1) is not
            { Count:21,TodayCount:11,Consecutive:11,Complete:true,ShortReady:true } || sends!=1)
            throw new Exception("prior history must restore long windows without inflating intraday counts");
        Console.WriteLine("Explicit prior KRX session repair, retry suppression and current 11m tail passed.");
    }

    private static async Task CaptureAndReconnectAsync(Factory factory,Clock clock,SupervisorInstrument stock,
        BrokerQueryCatalog catalog,IXASessionService session,BackfillCoordinator coordinator,
        Dispatcher dispatcher,XingQueryChecks.FakeBroker fake,long epoch,CancellationToken token)
    {
        var master=new OFutureContract { Symbol="TESTH27",ExchangeCode="CME",MaturityYear="2027",
            MaturityMonth="03",CurrencyCode="USD",TickSize=0.25,BaseProductCode="TEST" };
        var future=XingSupervisorBroker.FutureInstrument(master) ?? throw new Exception("invalid fixture master");
        var friday=clock.Now.AddDays(-2);
        var seen=friday.AddMinutes(1);
        using (var db=factory.CreateDbContext())
        {
            db.OFutureContracts.Add(master);
            db.OFutureMinuteBars.Add(new() { Symbol=master.Symbol,TradeDate="20261211",TradeTime="001900",
                IntervalMinutes=1,Open=998,High=999,Low=997,Close=998,Volume=5,ReceivedAtUtc=seen.UtcDateTime });
            await db.SaveChangesAsync(token);
        }
        var rows=Enumerable.Range(20,10).Select(i=>(master.Symbol,"20261211",$"00{i}00",100d,105d,99d,104d,7L)).ToArray();
        var later=future with { Id=future.Id.Replace("2027-03","2027-06"), ContractMonth="2027-06" };
        ChartOrigin origin;
        using (var ingestion=new MarketDataService(new(factory),new(factory),clock,catalog,session))
        {
            origin=ingestion.CaptureChart("OFuture",future)!;
            ingestion.RecordFuturePage(origin,future,1,seen.UtcDateTime,rows);
            ingestion.RecordFuturePage(origin,future,1440,seen.UtcDateTime,
                [(master.Symbol,"20261211","003000",100,105,99,104,70)]);
            ingestion.RecordFuturePage(origin,later,5,seen.UtcDateTime,rows);
            ingestion.RecordFuturePage(origin,future with { Currency="EUR" },5,seen.UtcDateTime,rows);
            ingestion.RecordFuturePage(origin,future with { MasterTick=2 },5,seen.UtcDateTime,rows);
            ingestion.RecordStockDays(ingestion.CaptureChart("Stock")!,new() { shcode=stock.Symbol,gubun="1" },
                [new() { shcode=stock.Symbol,date="20261211",open=100,high=105,low=99,close=104,jdiff_vol=70 }],seen.UtcDateTime);
        }
        var ctx=new MarketReadContext(MarketUse.LocalOnly,clock.Now);
        using var reader=new MarketDataService(new(factory),new(factory),clock,catalog,session);
        foreach (var width in new[]{1,5,10,1440})
        {
            var q=new BarQuery(future,width,20);
            var got=await reader.GetBarsAsync(q,ctx,token);
            if (got.Items.Length!=Math.Max(1,10/width) || got.Items.Any(b=>b.Close!=104 || b.DateOnly ||
                b.Volume!=7*Math.Min(10,width) || b.ReceivedUtc!=seen) || got.Items[^1].ClosedUtc!=friday ||
                (await reader.GetBarsAsync(new(later,width),ctx,token)).Items.Length!=0 ||
                (await reader.GetBarsAsync(q,new(MarketUse.Replay,clock.Now,friday),token)).Items.Length!=0)
                throw new Exception($"expiry, aggregation or receipt boundary {width}m {future.Id} {got.Items.Length}");
        }
        if ((await reader.GetBarsAsync(new(stock,1440,1),ctx,token)).Items is not [{Close:104,Volume:70}])
            throw new Exception("stock day capture");
        foreach (var changed in new[] {future with { MasterTick=1 },future with { TickValue=2 },
            future with { Currency="EUR" },future with { BaseProductCode="OTHER" }})
            if ((await reader.GetBarsAsync(new(changed,1),ctx,token)).Items.Length!=0)
                throw new Exception("changed contract terms reused archived bars");
        var days=Enumerable.Range(0,5).Select(i=>new MarketBar(friday.AddDays(-i).AddMinutes(-30),
            friday.AddDays(-i),100,105,99,104,70,"o3108",seen));
        await reader.Store.SaveAsync(days.Select(b=>MarketDataStore.Bar(MarketDataService.BarsKey("local",
            new(future,1440)),b)),clock.Now,token);
        var regime=await reader.RegimeAsync("OFuture",[future],clock.Now,token);
        if (regime.GetValueOrDefault(future.Symbol).Bars?.Length!=5 ||
            (await reader.RegimeAsync("OFuture",[future,future with { TickValue=2 }],clock.Now,token)).Count!=0 ||
            (await reader.RegimeAsync("OFuture",[future with { Currency="EUR" }],clock.Now,token)).Count!=0)
            throw new Exception("contract terms in regime history");
        var breakStart=friday.AddMinutes(-10);
        var segments=new TradingSession[] {
            new("local/"+future.Id,"20261211",breakStart,breakStart.AddMinutes(3),"test",seen),
            new("local/"+future.Id,"20261211",breakStart.AddMinutes(4),friday,"test",seen)
        };
        var five=new BarQuery(future,5,10);
        var split=await new LocalMarketReader(factory).LoadAsync(reader.Store,MarketDataService.BarsKey("local",five),
            five,ctx,segments,token);
        if (split is not [{Volume:35}] || split[0].OpenUtc!=breakStart.AddMinutes(4))
            throw new Exception("5m aggregation crossed a break or ignored a non-round session start");
        var day=new DateOnly(2026,12,11);
        int writes=0;
        Task<BackfillCoordinator.Batch> Start(CancellationToken t) => coordinator.FillAsync(stock,1,day,day,epoch,
            "local",()=>true,()=>true,(_,_,_)=>{ Interlocked.Increment(ref writes); return Task.FromResult(true); },t);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled=Task.WhenAll(Start(stop.Token),Start(stop.Token));
        var pending=await fake.NextAsync(token);
        var late=pending.Query.Callback("Data");
        stop.Cancel();
        try { await cancelled; throw new Exception("all cancelled"); } catch (OperationCanceledException) { }
        var active=Start(token);
        var old=await fake.NextAsync(token);
        var callback=old.Query.Callback("Data");
        var proxy=(XingQueryChecks.SessionProxy)session;
        await dispatcher.InvokeAsync(()=>{ proxy.Disconnect(); proxy.Login(); }).Task;
        try { await active; throw new Exception("stale backfill result"); }
        catch (XingQueryException e) when (e.Code=="broker_offline") { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        await dispatcher.InvokeAsync(()=>{ late?.DynamicInvoke(pending.Code); callback?.DynamicInvoke(old.Code); }).Task;
        using (var stale=new MarketDataService(new(factory),new(factory),clock,catalog,session))
            stale.RecordFuturePage(origin,future,1,clock.Now.UtcDateTime,
                [(master.Symbol,"20261211","002900",100,105,99,101,8)]);
        if (writes!=0 || fake.TryTake() || catalog.SessionEpoch==epoch ||
            (await reader.GetBarsAsync(new(future,1,1),ctx,token)).Items is not [{Close:104}])
            throw new Exception("late callback survived reconnect");
        Console.WriteLine("Both markets 1/5/10/day, expiry, stale receipt, cancellation and reconnect passed.");
    }
}
