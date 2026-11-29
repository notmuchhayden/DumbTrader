using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services;

internal sealed class MarketReadContextFactory(string databasePath) : IDbContextFactory<DumbTraderDbContext>
{
    private readonly DbContextOptions<DumbTraderDbContext> _options = new DbContextOptionsBuilder<DumbTraderDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 3
        }.ToString())
        .Options;

    public DumbTraderDbContext CreateDbContext() => new(_options);
}
