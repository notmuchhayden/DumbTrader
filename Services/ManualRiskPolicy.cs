using System.IO;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

internal sealed record ManualRiskPolicy(double Allocation = 5, double Risk = 0.25, double Stop = 2,
    int Contracts = 1, double PaperCapital = 100_000)
{
    // Earlier stock settings also serialized the unused futures PaperCapital field.
    internal const int DefaultStockCapital = 50_000_000;
    public int StockPaperCapital { get; init; } = DefaultStockCapital;

    internal string Version => FormattableString.Invariant(
        $"{BarExecution.Version} manual allocation={Allocation}% risk={Risk}% stop={Stop}% contracts={Contracts}");

    internal bool Valid => Allocation is > 0 and <= 100 && Risk is > 0 and <= 100
        && Stop is > 0 and < 100 && Contracts is >= 1 and <= 1000
        && double.IsFinite(PaperCapital) && PaperCapital > 0 && StockPaperCapital > 0;

    internal static ScriptResult ObserveOnly(ScriptResult raw) =>
        raw.Message is "BUY" or "SELL" ? raw with { Message = "HOLD", Count = 0 } : raw;

    internal int Limit(StrategyInstrument instrument, StrategyCosts costs, double capital,
        double price, int direction, int requested)
    {
        bool stock = instrument.Market == "Stock";
        if (!Valid || requested <= 0 || !double.IsFinite(capital) || capital <= 0 ||
            !double.IsFinite(price) || price <= 0 || string.IsNullOrWhiteSpace(instrument.Currency) ||
            string.IsNullOrWhiteSpace(instrument.Symbol) || instrument.TickSize <= 0 || instrument.TickValue <= 0 ||
            !double.IsFinite(instrument.TickSize) || !double.IsFinite(instrument.TickValue) ||
            (stock ? direction != 1 : instrument.Market != "OFuture" || instrument.Margin <= 0)) return 0;

        var entry = StrategyLedger.CostPerUnit(instrument, costs, price, direction);
        var distance = price * Stop / 100;
        var exit = StrategyLedger.CostPerUnit(instrument, costs, price - direction * distance, -direction);
        var loss = Math.Ceiling(distance / instrument.TickSize) * instrument.TickValue + entry + exit;
        var unit = (stock ? price : instrument.Margin) + entry;
        var allowed = Math.Min(capital * (Allocation / 100) / unit, capital * (Risk / 100) / loss);
        if (!double.IsFinite(allowed) || allowed < 1 || loss <= 0 || unit <= 0) return 0;
        return (int)Math.Min(Math.Floor(allowed), stock ? requested : Math.Min(Contracts, requested));
    }

    internal ScriptResult Decide(ScriptResult raw, StrategyLedger ledger, StrategyInstrument instrument,
        StrategyCosts costs, double capital, double close, bool exited)
    {
        var position = ledger.Position;
        var hold = raw with { Message = "HOLD", Count = 0 };
        if (position != 0)
        {
            var side = position > 0 ? "SELL" : "BUY";
            var stopPrice = ledger.EntryPrice * (1 - Math.Sign(position) * Stop / 100);
            var stopped = position > 0 ? close <= stopPrice : close >= stopPrice;
            return stopped || raw.Success && raw.Message == side && raw.Count > 0
                ? raw with { Success = true, Message = side, Count = (int)Math.Abs(position) } : hold;
        }
        if (exited || !raw.Success || raw.Message is not ("BUY" or "SELL")) return hold;
        var count = Limit(instrument, costs, capital, close, raw.Message == "BUY" ? 1 : -1, raw.Count);
        return count > 0 ? raw with { Count = count } : hold;
    }
}

// A simulation keeps one immutable snapshot. Paper trading reads the latest saved policy per bar.
internal sealed class ManualRiskStore(string path)
{
    internal PaperJournal Journal { get; } = new(Path.ChangeExtension(path, ".paper.db"));
    private static ManualRiskStore Create(string market) => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DumbTrader", $"manual-{market}.json"));
    internal static readonly ManualRiskStore Stock = Create("stock");
    internal static readonly ManualRiskStore Future = Create("ofuture");
    private readonly object _gate = new();
    private ManualRiskPolicy? _current;

    internal ManualRiskPolicy Current
    {
        get
        {
            lock (_gate)
            {
                if (_current is not null) return _current;
                try
                {
                    var saved = JsonSerializer.Deserialize<ManualRiskPolicy>(File.ReadAllText(path));
                    if (saved is not { Valid: true }) throw new InvalidDataException("위험 설정 범위 오류");
                    return _current = saved;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return _current = new();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    // Keep protective exits active, block entries until the user saves valid settings.
                    return _current = new(Allocation: 0);
                }
            }
        }
    }

    internal void Save(ManualRiskPolicy policy)
    {
        if (!policy.Valid) throw new ArgumentOutOfRangeException(nameof(policy));
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid() + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(policy));
                File.Move(temp, path, true);
                _current = policy;
            }
            finally { File.Delete(temp); }
        }
    }
}
