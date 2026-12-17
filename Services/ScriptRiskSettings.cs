using DumbTrader.Models;

namespace DumbTrader.Services;

/// <summary>Read-only sizing inputs for one user-script evaluation. Percentages are in percentage points.</summary>
public sealed class ScriptRiskSettings
{
    private const string Key = "DumbTrader.ScriptRiskSettings";
    private readonly ManualRiskPolicy _policy;
    private readonly StrategyInstrument _instrument;
    private readonly StrategyCosts _costs;

    internal ScriptRiskSettings(ManualRiskPolicy policy, StrategyInstrument instrument, StrategyCosts costs,
        double capital, double entryPrice = 0)
    {
        _policy = policy;
        _instrument = instrument;
        _costs = costs;
        AvailableCapital = double.IsFinite(capital) && capital > 0 ? capital : 0;
        EntryPrice = entryPrice;
    }

    public double AllocationPercent => _policy.Allocation;
    public double RiskPercent => _policy.Risk;
    public double StopPercent => _policy.Stop;
    public int MaxContracts => _policy.Contracts;
    public double PaperCapital => _instrument.Market == "Stock" ? _policy.StockPaperCapital : _policy.PaperCapital;
    public double AvailableCapital { get; }
    public double EntryPrice { get; }

    public int EntryQuantity(double price, string action = "BUY") => action switch
    {
        "BUY" => _policy.Limit(_instrument, _costs, AvailableCapital, price, 1, int.MaxValue),
        "SELL" => _policy.Limit(_instrument, _costs, AvailableCapital, price, -1, int.MaxValue),
        _ => 0
    };

    internal void Attach(Dictionary<string, object> context) => context[Key] = this;
    internal static ScriptRiskSettings? Find(Dictionary<string, object> context) =>
        context.GetValueOrDefault(Key) as ScriptRiskSettings;
    internal static readonly ScriptRiskSettings Unavailable = new(new(), new("", "", 0, 0, 0), new(), 0);
}
