// Use the sell quantity requested by the main futures strategy.
return new ScriptResult(true, "SELL", MainSignal?.Count ?? 0);
