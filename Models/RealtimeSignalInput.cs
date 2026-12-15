namespace DumbTrader.Models;

/// <summary>Only validated, immutable market measurements are exposed to the real-time rule.</summary>
public readonly record struct RealtimeSignalInput(decimal Price, decimal High, decimal Low,
    decimal Rate1, decimal Rate10, decimal Rate30, decimal Rate60, decimal PreviousRate20,
    decimal Return10, decimal Pressure, decimal Imbalance, decimal UnknownRatio,
    decimal SpreadTicks, long Volume10, decimal? Return1, decimal? Return60,
    int Side, decimal Entry, decimal Level, double HeldSeconds);
