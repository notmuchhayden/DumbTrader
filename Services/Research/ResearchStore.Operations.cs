using Microsoft.Data.Sqlite;

namespace DumbTrader.Services;

internal sealed partial class ResearchStore
{
    private const string RunColumns = "Definition,Revision,Checkpoint";

    private static StrategyRun ReadRun(SqliteDataReader row) =>
        new(ResearchJson.Read<StrategyRunDefinition>(row.GetString(0)), row.GetInt32(1), ResearchJson.Read<StrategyRunCheckpoint>(row.GetString(2)));
}
