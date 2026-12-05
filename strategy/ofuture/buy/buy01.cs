// Use the buy quantity requested by the main futures strategy.
return new ScriptResult(true, "BUY", MainSignal?.Count ?? 0);
