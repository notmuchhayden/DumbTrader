using System.Globalization;

namespace DumbTrader.Services;

internal static class MarketTime
{
    public static readonly TimeZoneInfo Seoul = TimeZoneInfo.FindSystemTimeZoneById("Asia/Seoul");

    public static string DateKey(DateTime value) => value.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static bool TryTime(string date, string time, out DateTime local) =>
        DateTime.TryParseExact(date + time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out local);

    public static bool TryUtc(DateTime local, TimeZoneInfo zone, out DateTimeOffset utc)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        utc = default;
        if (zone.IsAmbiguousTime(local) || zone.IsInvalidTime(local)) return false;
        utc = new(TimeZoneInfo.ConvertTimeToUtc(local, zone));
        return true;
    }

    public static TimeZoneInfo? FutureZone(string exchange)
    {
        // The stored chart clock is checked against the paired local/KST OVC timestamp when available.
        var id = exchange.ToUpperInvariant() switch
        {
            "CME" or "CBOT" or "COMEX" or "NYMEX" or "CMEG" or "CME GROUP" => "America/Chicago",
            "EUREX" or "EUX" => "Europe/Berlin",
            "HKEX" or "HKFE" => "Asia/Hong_Kong",
            "SGX" or "SGX-DT" => "Asia/Singapore",
            "OSE" or "JPX" or "TOCOM" => "Asia/Tokyo",
            "ICEUS" or "ICE-US" or "NYBOT" => "America/New_York",
            "ICEEU" or "ICE-EU" or "IPE" or "LIFFE" or "LME" => "Europe/London",
            _ => null
        };
        return id is null ? null : TimeZoneInfo.FindSystemTimeZoneById(id);
    }
}
