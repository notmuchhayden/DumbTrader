using System.Globalization;
using System.IO;
using System.Text.Json;

namespace DumbTrader.Services;

// Non-trading dates must be explicit. Days absent from this file remain unknown.
// The file is operator supplied and has no effect on order authorization.
internal sealed record MarketCalendarDay(string Target,string Day,string Source,MarketSessionSegment[] Segments);
internal sealed record MarketSessionSegment(DateTime StartUtc,DateTime EndUtc);

internal static class MarketCalendar
{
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
    internal async Task ImportCalendarAsync(string path,CancellationToken token)
    {
        try
        {
            var file = new FileInfo(path);
            if (file.Length>2*1024*1024) throw new InvalidDataException("달력 파일 크기 초과");
            var json=await File.ReadAllTextAsync(path,token).ConfigureAwait(false);
            var now=clock.GetUtcNow();
            var sessions=MarketCalendar.Parse(json,now);
            await store.SaveAsync([],now,token,calendar:sessions).ConfigureAwait(false);
            _calendarStatus=$"\n달력 {sessions.Length}구간 반영";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _calendarStatus="\n달력 반영 실패 · "+ex.GetType().Name;
            System.Diagnostics.Trace.TraceWarning(_calendarStatus);
        }
    }

    internal Task<TradingSession[]> SessionsAsync(SupervisorInstrument item,DateTimeOffset known,CancellationToken token) =>
        store.SessionsAsync(EnvironmentId+"/"+item.Id,known,token,
            item.Market=="Stock" ? "calendar/KRX" : "calendar/"+item.Id);

    internal async Task<DateTimeOffset?> LastCloseAsync(BarQuery q,DateTimeOffset now,CancellationToken token) =>
        MarketSessionResolver.LastClose(q,now,await SessionsAsync(q.Item,now,token).ConfigureAwait(false));
}
