using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;

namespace DumbTrader.Services;

internal sealed record FeedContext(string Code, string Key, DateTimeOffset Received,
    Dictionary<string,decimal> Raw, bool ReferenceOnly = true);

internal sealed record ExecutionNotice(string Market, string Account, string Symbol, string Date,
    string Code, string Number, string Original, string Execution, long Quantity, decimal Price,
    string Side, bool Rejected, DateTimeOffset At, string? RejectionReason = null);

/// <summary>Only explicitly mapped controls are eligible for registration. No account keys in diagnostics.</summary>
internal sealed class RealtimeControls(TimeProvider clock, Func<IXARealService> create)
{
    private sealed record Registration(IXARealService Feed, XA_DATASETLib._IXARealEvents_ReceiveRealDataEventHandler Handler);
    private readonly Dictionary<(string Code, string Key), Registration> _active = new();
    private readonly Dictionary<(string Code, string Key), (int Attempts, DateTimeOffset Until)> _retry = new();
    private readonly ConcurrentDictionary<string, string> _vi = new(), _market = new();
    private readonly ConcurrentDictionary<string, long> _counts = new();
    private readonly ConcurrentDictionary<(string Code,string Key),FeedContext> _context = new();
    private long _epoch = -1, _refused, _generation;
    private DateTimeOffset _burstUntil;
    private int _changes;
    private static readonly Dictionary<string,(string Key,string[] Fields)> Optional = new(StringComparer.Ordinal)
    {
        ["IJ_"] = ("upcode",["jisu","drate"]),
        ["PH_"] = ("shcode",["tvol","tval"]), ["KH_"] = ("shcode",["tvol","tval"]),
        ["K1_"] = ("shcode",["tradmdvol1","tradmsvol1"]), ["OK_"] = ("shcode",["tradmdvol1","tradmsvol1"]),
        ["I5_"] = ("shcode",["nav","navdiff"]), ["B7_"] = ("shcode",["lp_offerho1","lp_bidho1"])
    };

    internal FeedContext[] Context(SupervisorInstrument item, DateTimeOffset at)
    {
        if (item.Market != "Stock") return [];
        var index = item.Exchange == "KOSDAQ" ? "301" : "001";
        return _context.Values.Where(c => (c.Key == item.Symbol || c.Code == "IJ_" && c.Key == index)
            && c.Received <= at && at - c.Received < TimeSpan.FromSeconds(10)).OrderBy(c=>c.Code).ToArray();
    }
    private volatile string _summary = "";
    internal string Diagnostics => _summary + " · 거부 " + Interlocked.Read(ref _refused) +
        " · 수신 " + string.Join(" ", _counts.Select(k => $"{k.Key} {k.Value}"));
    internal event Action<ExecutionNotice>? Notice;
    internal event Action<string, string>? Reset;
    internal event Action<string>? Fault;
    internal event Action<string, bool>? LimitChanged;

    internal string? Block(SupervisorInstrument item)
    {
        if (item.Market != "Stock") return null;
        var venue = item.Exchange == "KOSDAQ" ? "2" : "1";
        if (_market.GetValueOrDefault(venue) is { } status && status != "21") return $"장 상태 {status}";
        return _vi.GetValueOrDefault(item.Symbol) is { } vi && vi != "0" ? "VI 발동·상태 확인" : null;
    }

    internal bool Confirmed(SupervisorInstrument item) => item.Market != "Stock" ||
        _market.GetValueOrDefault(item.Exchange == "KOSDAQ" ? "2" : "1") == "21" &&
        _vi.GetValueOrDefault(item.Symbol) == "0";

    internal void Sync(long epoch, SupervisorInstrument[] stocks, bool futures, bool optional = false)
    {
        var revision = Interlocked.Increment(ref _generation);
        void Apply()
        {
            if (revision != Interlocked.Read(ref _generation)) return;
            if (_epoch != epoch)
            {
                _epoch = epoch;
                foreach (var key in _active.Keys.ToArray()) Remove(key);
                _vi.Clear();
                _market.Clear();
                _retry.Clear();
                _changes = 0;
                _context.Clear();
            }
            var desired = new List<(string Code, string Key)>();
            if (futures) foreach (var code in new[] { "TC1","TC2","TC3" }) desired.Add((code,""));
            if (stocks.Length > 0)
            {
                desired.Add(("JIF","1"));
                desired.Add(("JIF","2"));
                foreach (var item in stocks) desired.Add(("VI_",item.Symbol));
                foreach (var code in new[] { "SHC","SHD","SHI","SHO" })
                    foreach (var side in new[] {"1","2"}) desired.Add((code,side));
                if (optional)
                {
                    desired.Add(("IJ_","001"));
                    desired.Add(("IJ_","301"));
                    foreach (var item in stocks.Take(4))
                    {
                        desired.Add((item.Exchange == "KOSDAQ" ? "KH_" : "PH_",item.Symbol));
                        desired.Add((item.Exchange == "KOSDAQ" ? "OK_" : "K1_",item.Symbol));
                        if (!item.IsEtf) continue;
                        desired.Add(("B7_",item.Symbol));
                        if (item.Exchange == "KOSPI") desired.Add(("I5_",item.Symbol));
                    }
                }
            }
            foreach (var key in _active.Keys.Except(desired).ToArray()) Remove(key);
            if (clock.GetUtcNow() >= _burstUntil)
            {
                _changes = 0;
                _burstUntil = clock.GetUtcNow().AddSeconds(1);
            }
            foreach (var key in desired.Distinct())
            {
                if (_active.ContainsKey(key) || _retry.GetValueOrDefault(key).Until > clock.GetUtcNow()) continue;
                if (++_changes > 24) break;
                try { Register(key, epoch); _retry.Remove(key); }
                catch
                {
                    Remove(key);
                    var n = Math.Min(7, _retry.GetValueOrDefault(key).Attempts + 1);
                    _retry[key] = (n, clock.GetUtcNow().AddSeconds((1 << n) + Random.Shared.NextDouble()));
                    Interlocked.Increment(ref _refused);
                    if (key.Code.StartsWith("TC")) Fault?.Invoke("OFuture");
                }
            }
            _summary = $"통제·주문 등록 {_active.Count}/{desired.Count} " +
                string.Join(" ",desired.GroupBy(k => k.Code).Select(g => $"{g.Key} {g.Count(_active.ContainsKey)}/{g.Count()}"));
        }
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) Apply();
        else _ = dispatcher.BeginInvoke(Apply);
    }

    private void Remove((string Code,string Key) key)
    {
        _context.TryRemove(key,out _);
        if (key.Code == "VI_") _vi.TryRemove(key.Key, out _);
        if (key.Code == "JIF") _market.TryRemove(key.Key, out _);
        if (!_active.Remove(key, out var registration)) return;
        try { registration.Feed.RemoveReceiveRealDataEventHandler(registration.Handler); }
        catch { Interlocked.Increment(ref _refused); }
        finally
        {
            try { registration.Feed.UnadviseRealData(); } catch { Interlocked.Increment(ref _refused); }
            (registration.Feed as IDisposable)?.Dispose();
        }
    }

    private void Register((string Code,string Key) key, long epoch)
    {
        var (code, input) = key;
        var field = code switch { "VI_" => "shcode", "JIF" => "jangubun", "TC1" or "TC2" or "TC3" => null,
            _ => Optional.TryGetValue(code,out var spec) ? spec.Key : "updnlmtgubun" };
        string[] fields = code switch
        {
            "VI_" => ["shcode","vi_gubun"], "JIF" => ["jangubun","jstatus"],
            "TC1" => ["ordr_no","ac_no","is_cd"], "TC2" => ["ordr_no","rfsl_cd","ac_no","is_cd"],
            "TC3" => ["ordr_no","ac_no","is_cd","ccls_q","ccls_prc","ccls_no"],
            _ => Optional.TryGetValue(code,out var opt) ? opt.Fields : ["shcode"]
        };
        var feed = create();
        try
        {
            if (!feed.LoadFromResFile(XingTrInventory.FeedPath(code, field, fields))) throw new InvalidOperationException();
            if (field != null) feed.SetFieldData("InBlock", field, input);
        }
        catch
        {
            // Sync can only clean up registrations that have reached _active.
            (feed as IDisposable)?.Dispose();
            throw;
        }
        void Receive(string received)
        {
            if (_epoch != epoch || received != code || _active.GetValueOrDefault(key)?.Feed != feed) return;
            string Read(string name) => feed.GetFieldData("OutBlock",name).Trim();
            try
            {
                _counts.AddOrUpdate(code,1,(_,n) => n+1);
                if (Optional.TryGetValue(code,out var spec))
                {
                    if (Read(spec.Key) != input) return;
                    var values = new Dictionary<string,decimal>();
                    foreach (var name in spec.Fields)
                        if (decimal.TryParse(Read(name), NumberStyles.Number,CultureInfo.InvariantCulture,out var value))
                            values[name] = value;
                    if (values.Count == spec.Fields.Length) _context[key] = new(code,input,clock.GetUtcNow(),values);
                    return;
                }
                switch (code)
                {
                    case "VI_":
                        if (Read("shcode") != input) return;
                        _vi[input] = Read("vi_gubun");
                        Reset?.Invoke(input,"VI 상태 변경");
                        break;
                    case "JIF":
                        if (Read("jangubun") != input) return;
                        _market[input] = Read("jstatus");
                        Reset?.Invoke("","장 상태 변경");
                        break;
                    case "TC1": case "TC2": case "TC3":
                        var fill = code == "TC3";
                        var rejection = code == "TC2" && Read("rfsl_cd").Trim('0').Length > 0
                            ? OFutureOrderService.SafeMessage($"TC2 거부 {Read("rfsl_cd")} · {Read("text")}", Read("ac_no")) : null;
                        var update = new ExecutionNotice("OFuture",Read("ac_no"),Read("is_cd"),Read("ordr_dt"),code,
                            Read("ordr_no"),Read("orgn_ordr_no"),fill ? Read("ccls_no") : "",
                            fill ? long.Parse(Read("ccls_q"), CultureInfo.InvariantCulture) : 0,
                            fill ? decimal.Parse(Read("ccls_prc"), CultureInfo.InvariantCulture) : 0,
                            Read("s_b_ccd"), rejection != null, clock.GetUtcNow(), rejection);
                        if (update.Account.Length == 0 || update.Number.Length == 0 || update.Date.Length != 8 ||
                            fill && (update.Execution.Length == 0 || update.Quantity <= 0 || update.Price <= 0))
                            throw new FormatException();
                        Notice?.Invoke(update);
                        break;
                    default: LimitChanged?.Invoke(Read("shcode"),code is "SHC" or "SHI"); break;
                }
            }
            catch { Fault?.Invoke(field == null ? "OFuture" : "Stock"); }
        }
        _active.Add(key,new(feed,Receive));
        feed.AddReceiveRealDataEventHandler(Receive);
        feed.AdviseRealData();
    }
}
