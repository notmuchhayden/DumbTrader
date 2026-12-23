using System.Globalization;
using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

// Non-trading dates must be explicit. Days absent from this file remain unknown.
// A configured file replaces the entire bundled schedule.
internal sealed record MarketCalendarDay(string Target,string Day,string Source,MarketSessionSegment[] Segments);
internal sealed record MarketSessionSegment(DateTime StartUtc,DateTime EndUtc);

internal static class MarketCalendar
{
    // HKEX USD/CNH futures (CUS), Hong Kong local time. Only intersect a
    // broker-supplied span; this schedule never establishes an open date.
    internal static bool IsCus(SupervisorInstrument item) =>
        item.Market=="OFuture" && item.Exchange is "HKEX" or "HKFE" &&
        (item.BaseProductCode=="CUS" || item.Symbol is { Length:6 } symbol &&
            symbol.StartsWith("CUS",StringComparison.Ordinal) && "FGHJKMNQUVXZ".Contains(symbol[3]) &&
            char.IsAsciiDigit(symbol[4]) && char.IsAsciiDigit(symbol[5]));

    internal static IEnumerable<TradingSession> CusSegments(TradingSession outer)
    {
        var hk=TimeSpan.FromHours(8);
        var date=new DateTimeOffset(outer.EndUtc.ToOffset(hk).Date,hk);
        for (; date.AddHours(27)>outer.StartUtc; date=date.AddDays(-1))
        {
            foreach (var (from,to) in new[]{(19d,27d),(8.5,18.5)})
            {
                var start=date.AddHours(from);
                var end=date.AddHours(to);
                if (start<outer.StartUtc) start=outer.StartUtc;
                if (end>outer.EndUtc) end=outer.EndUtc;
                if (start<end) yield return outer with { StartUtc=start.ToUniversalTime(),EndUtc=end.ToUniversalTime() };
            }
        }
    }

    internal static bool CusBreak(SupervisorInstrument item,DateTimeOffset now)
    {
        if (!IsCus(item)) return false;
        var minute=now.ToOffset(TimeSpan.FromHours(8)).TimeOfDay.TotalMinutes;
        return minute is >=180 and <510 or >=1110 and <1140;
    }

    // KRX cash market, 2026 year-end notice (KIF ControlNo 371144).
    // Never extrapolate a session beyond the reviewed dates.
    internal static TradingSession[] Bundled(DateTimeOffset received)
    {
        List<MarketCalendarDay> days = [];
        foreach (var date in new[] { 20261218,20261219,20261220,20261221,20261222,20261223,20261224,
            20261225,20261226,20261227,20261228,20261229,20261230,20261231,20270101,20270102,20270103,20270104 })
        {
            var key = date.ToString(CultureInfo.InvariantCulture);
            var start = MarketTime.KoreaStart(DateOnly.ParseExact(key,"yyyyMMdd",CultureInfo.InvariantCulture));
            var closed = date is 20261219 or 20261220 or 20261225 or 20261226 or 20261227 or
                20261231 or 20270101 or 20270102 or 20270103;
            days.Add(new("KRX",key,"KRX-2026-year-end",closed ? [] :
                [new(start.AddHours(date == 20270104 ? 10 : 9).UtcDateTime,start.AddMinutes(930).UtcDateTime)]));
        }
        return Parse(JsonSerializer.Serialize(days),received);
    }

    internal static TradingSession[] Contiguous(TradingSession[] rows, DateTimeOffset now)
    {
        var byDate = rows.Where(s => s.Target == "calendar/KRX" && s.ReceivedUtc <= now)
            .ToLookup(s => s.TradingDay);
        var date = MarketTime.KoreaDay(now);
        List<TradingSession> result = [];
        while (byDate.Contains(date.ToString("yyyyMMdd",CultureInfo.InvariantCulture)))
        {
            result.AddRange(byDate[date.ToString("yyyyMMdd",CultureInfo.InvariantCulture)]);
            date = date.AddDays(1);
        }
        return result.ToArray();
    }

    // t8412 headers have no date. Require a fresh, traded, closed KRX minute in the same response.
    internal static TradingSession? ConfirmToday((string Start,string End) hours, DateTimeOffset received,
        MarketBar[] bars, TradingSession[] existing)
    {
        var date = MarketTime.KoreaDay(received);
        var key = date.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
            !MarketTime.TryTime(key,hours.Start,out var start) || !MarketTime.TryTime(key,hours.End,out var end) ||
            start.Second != 0 || end.Second != 0 || start.Hour < 9 || end.TimeOfDay > TimeSpan.FromHours(15.5) ||
            !MarketTime.TryUtc(start,MarketTime.Seoul,out var open) || !MarketTime.TryUtc(end,MarketTime.Seoul,out var close) ||
            received < open || received >= close ||
            !bars.Any(b => b.Volume > 0 && b.Close > 0 && b.OpenUtc >= open && b.ClosedUtc <= received &&
                b.ClosedUtc - b.OpenUtc == TimeSpan.FromMinutes(1) && received - b.ClosedUtc < TimeSpan.FromMinutes(2)))
            return null;
        var current = existing.Where(s => s.Target=="calendar/KRX" && s.TradingDay == key).ToArray();
        if (current.Length > 1) return null;
        if (current.Length == 1)
        {
            var known = current[0];
            if (known.StartUtc > open) open = known.StartUtc;
            if (known.EndUtc < close) close = known.EndUtc;
            if (open >= close || open == known.StartUtc && close == known.EndUtc) return null;
        }
        return new("calendar/KRX",key,open,close,"calendar/open/Xing-t8412",received);
    }

    internal static TradingSession[] Parse(string json,DateTimeOffset received)
    {
        var days = JsonSerializer.Deserialize<MarketCalendarDay[]>(json,JsonSerializerOptions.Web);
        if (days is not { Length: >0 and <=4096 }) throw new InvalidDataException("거래 달력 크기 오류");
        List<TradingSession> result=[];
        HashSet<(string,string)> seen=[];
        foreach (var d in days)
        {
            if (d==null || string.IsNullOrWhiteSpace(d.Source) || d.Source.Length>96 ||
                !DateOnly.TryParseExact(d.Day,"yyyyMMdd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day) ||
                day.Year is < 1970 or > 2200 || d.Segments is not {Length: <=8} ||
                !seen.Add((d.Target,d.Day))) throw new InvalidDataException("거래 달력 일자 오류");
            var stock=d.Target=="KRX";
            var parts=d.Target?.Split('/');
            if (!stock && (parts is not ["OFuture",_,_] || !parts[2].Contains('@') ||
                MarketTime.FutureZone(parts[1])==null)) throw new InvalidDataException("달력 대상 오류");
            var zone=stock ? MarketTime.Seoul : MarketTime.FutureZone(parts![1])!;
            if (!MarketTime.TryUtc(day.ToDateTime(TimeOnly.MinValue),zone,out var midnight))
                throw new InvalidDataException("달력 시각 오류");
            var target="calendar/"+d.Target;
            if (d.Segments.Length==0)
                result.Add(new(target,d.Day,midnight,midnight,"calendar/closed/"+d.Source,received));
            foreach (var window in d.Segments)
            {
                if (window==null || window.StartUtc.Kind!=DateTimeKind.Utc || window.EndUtc.Kind!=DateTimeKind.Utc ||
                    window.StartUtc>=window.EndUtc || window.StartUtc.Ticks%TimeSpan.TicksPerMinute!=0 ||
                    window.EndUtc.Ticks%TimeSpan.TicksPerMinute!=0 ||
                    window.StartUtc<midnight.AddDays(stock ? 0 : -1) || window.EndUtc>midnight.AddHours(26) ||
                    window.EndUtc-window.StartUtc>TimeSpan.FromDays(1) ||
                    stock && MarketTime.KoreaDay(window.EndUtc)!=day)
                    throw new InvalidDataException("달력 구간 오류");
                result.Add(new(target,d.Day,window.StartUtc,window.EndUtc,"calendar/open/"+d.Source,received));
            }
        }
        foreach (var group in result.Where(r=>r.StartUtc!=r.EndUtc).GroupBy(r=>r.Target))
        {
            DateTimeOffset end=DateTimeOffset.MinValue;
            foreach (var row in group.OrderBy(r=>r.StartUtc))
            {
                if (row.StartUtc<end) throw new InvalidDataException("중첩 거래 구간");
                end=row.EndUtc;
            }
        }
        return result.ToArray();
    }
}

internal sealed partial class MarketDataService
{
    private string _calendarStatus="";
    private volatile TradingSession[]? _activeCalendar;
    private bool _automatic;
    private readonly SemaphoreSlim _calendarGate = new(1,1);

    private async Task ConfirmHoursAsync((string Start,string End) hours, DateTimeOffset received,
        MarketBar[] bars, CancellationToken token)
    {
        await _calendarGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var active = _activeCalendar;
            if (active == null || !_automatic ||
                MarketCalendar.ConfirmToday(hours,received,bars,active) is not { } confirmed) return;
            var others = active.Where(s => s.Target != confirmed.Target || s.TradingDay != confirmed.TradingDay).ToArray();
            // Suspend entries while committing a shorter session, including on a failed write.
            _activeCalendar = others;
            await store.SaveAsync([],received,token,calendar:[confirmed]).ConfigureAwait(false);
            _activeCalendar = [..others,confirmed];
        }
        finally { _calendarGate.Release(); }
    }
    internal TradingSession[] StockCalendar(DateTimeOffset now) =>
        MarketCalendar.Contiguous(_activeCalendar ?? [],now);

    internal string CalendarNotice
    {
        get
        {
            var now = clock.GetUtcNow();
            var rows = StockCalendar(now);
            if (rows.Length == 0)
                return $"⚠ KRX {MarketTime.KoreaDay(now):yyyy-MM-dd} 달력 미확인 · 신규 진입 차단" + _calendarStatus;
            var first = rows[0];
            var status = first.EndUtc == first.StartUtc ? "휴장" :
                $"{TimeZoneInfo.ConvertTime(first.StartUtc,MarketTime.Seoul):HH:mm}~{TimeZoneInfo.ConvertTime(first.EndUtc,MarketTime.Seoul):HH:mm} KST";
            var warning = rows.Any(s => s.TradingDay != first.TradingDay && s.StartUtc < s.EndUtc)
                ? "" : " · ⚠ 다음 거래일 미확인 (스윙 진입 차단)";
            return $"KRX {first.TradingDay} {status} · 연속 확인 {rows[^1].TradingDay}까지" + warning;
        }
    }

    internal async Task ImportCalendarAsync(string? path,CancellationToken token)
    {
        await _calendarGate.WaitAsync(token).ConfigureAwait(false);
        _activeCalendar = null;
        _automatic = string.IsNullOrWhiteSpace(path);
        try
        {
            var now=clock.GetUtcNow();
            TradingSession[] sessions;
            if (string.IsNullOrWhiteSpace(path))
            {
                var saved = await store.SessionsAsync("calendar/KRX",now,token).ConfigureAwait(false);
                var custom = saved.Where(s => !s.Source.EndsWith("/KRX-2026-year-end",StringComparison.Ordinal)).ToArray();
                sessions = MarketCalendar.Bundled(now).Where(s => !custom.Any(c => c.TradingDay == s.TradingDay))
                    .Concat(custom).ToArray();
            }
            else
            {
                var file = new FileInfo(path);
                if (file.Length>2*1024*1024) throw new InvalidDataException("달력 파일 크기 초과");
                var json=await File.ReadAllTextAsync(path,token).ConfigureAwait(false);
                sessions=MarketCalendar.Parse(json,now);
            }
            await store.SaveAsync([],now,token,calendar:sessions).ConfigureAwait(false);
            _activeCalendar = sessions;
            _calendarStatus=$"\n달력 {sessions.Length}구간 반영";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _calendarStatus="\n달력 반영 실패 · "+ex.GetType().Name;
            System.Diagnostics.Trace.TraceWarning(_calendarStatus);
        }
        finally { _calendarGate.Release(); }
    }

    internal async Task<TradingSession[]> SessionsAsync(SupervisorInstrument item,DateTimeOffset known,CancellationToken token)
    {
        var rows = await store.SessionsAsync(EnvironmentId+"/"+item.Id,known,token,
            item.Market=="Stock" ? "calendar/KRX" : "calendar/"+item.Id).ConfigureAwait(false);
        if (item.Exchange is not ("HKEX" or "HKFE") || item.Market!="OFuture") return rows;
        // o3105 reports an outer span. Explicit calendars stay intact.
        List<TradingSession> segments = [];
        foreach (var row in rows)
        {
            if (row.Source=="o3105" && MarketCalendar.IsCus(item))
            {
                segments.AddRange(MarketCalendar.CusSegments(row));
                continue;
            }
            var noon = new DateTimeOffset(row.EndUtc.ToOffset(TimeSpan.FromHours(8)).Date.AddHours(12),TimeSpan.FromHours(8));
            if (row.Source!="o3105" || !CodexSupervisorAnalyst.IndexBreak(item,noon))
            {
                segments.Add(row);
                continue;
            }
            // Intersect the reported span with HK index sessions. Never extend a
            // short day or manufacture a session outside the contract header.
            for (var day=noon; day.AddHours(15)>row.StartUtc; day=day.AddDays(-1))
            {
                Add(day.AddHours(5),day.AddHours(15));
                Add(day.AddHours(1),day.AddHours(4.5));
                var halfDay = row.EndUtc==day.AddMinutes(30);
                Add(day.AddMinutes(-165),halfDay ? row.EndUtc : day);
            }
            void Add(DateTimeOffset from,DateTimeOffset until)
            {
                var start = row.StartUtc>from ? row.StartUtc : from;
                var end = row.EndUtc<until ? row.EndUtc : until;
                if (start<end) segments.Add(row with { StartUtc=start.ToUniversalTime(),EndUtc=end.ToUniversalTime() });
            }
        }
        return segments.ToArray();
    }

    private readonly Dictionary<(string Environment,long Epoch,string Contract),DateTimeOffset> _sessionRetry = [];

    private async Task RefreshFutureSessionAsync(SupervisorInstrument item,string env,long epoch,
        MarketReadContext ctx,Func<bool> current,CancellationToken token)
    {
        var key = (env,epoch,item.Id);
        var now = clock.GetUtcNow();
        lock (_sessionRetry)
        {
            if (_sessionRetry.GetValueOrDefault(key)>now) return;
            if (_sessionRetry.Count>=512) _sessionRetry.Remove(_sessionRetry.MinBy(p=>p.Value).Key);
            _sessionRetry[key] = now.AddSeconds(30);
        }
        try
        {
            // The catalog checks the symbol, exchange and contract month against the response.
            var result = await catalog!.RunAsync("future.contract_info",BrokerQueryCatalog.Version,
                new(item.Id,null,null,null),()=>current() && (ctx.Reserve?.Invoke() ?? true),token,current)
                .ConfigureAwait(false);
            var zone = MarketTime.FutureZone(item.Exchange);
            if (!current() || result.Status!="ok" || result.ReceivedAtUtc is not { } seen ||
                zone==null || result.Rows.FirstOrDefault() is not { } row ||
                item.MasterTick>0 && !Equals(row.GetValueOrDefault("tickSize"),item.MasterTick) ||
                !string.IsNullOrEmpty(item.Currency) && !Equals(row.GetValueOrDefault("currency"),item.Currency) ||
                !string.IsNullOrEmpty(item.BaseProductCode) && !Equals(row.GetValueOrDefault("baseProduct"),item.BaseProductCode) ||
                !MonitoringResearch.TrySession(row,zone,out var start,out var end) ||
                start is not { } open || end is not { } close || close<=now) return;
            var day = MarketTime.DateKey(TimeZoneInfo.ConvertTime(close,zone).Date);
            var session = new TradingSession(env+"/"+item.Id,day,open,close,"o3105",seen);
            if (await SaveAsync([],current,token,session).ConfigureAwait(false))
                lock (_sessionRetry) _sessionRetry[key] = now.AddMinutes(5);
        }
        catch (XingQueryException ex)
        {
            System.Diagnostics.Trace.TraceWarning("해외선물 세션 확인 보류 {0}",ex.GetType().Name);
        }
    }

    internal async Task<DateTimeOffset?> LastCloseAsync(BarQuery q,DateTimeOffset now,CancellationToken token) =>
        MarketSessionResolver.LastClose(q,now,await SessionsAsync(q.Item,now,token).ConfigureAwait(false));
}
