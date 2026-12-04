using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using DumbTrader.Mcp;
using DumbTrader.Models;
using DumbTrader.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

if (args.FirstOrDefault() == "--xing-demo-smoke")
{
    Environment.ExitCode = await XingDemoSmoke.RunAsync(args[1..]);
    return;
}

if (args is ["--xing-queries"] or ["--xing-resource-load"])
{
    try { await XingQueryChecks.RunAsync(args is ["--xing-resource-load"]); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
    return;
}

if (args is ["--stock-chart", _] or ["--strategy-worker"] or ["--performance-ui", _])
{
    try
    {
        if (args is ["--performance-ui", var output])
            await PerformanceWindowChecks.RenderAsync(Path.GetFullPath(output));
        else if (args is ["--stock-chart", var historyPath])
            await StockDashboardChartChecks.RunAsync(Path.GetFullPath(historyPath));
        else
            await StrategyResearchChecks.VerifyWorkerAsync();
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error);
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["--stdio", var clientId, var grantsPath, var pipeName])
{
    await new StdioServer(Guid.Parse(clientId), grantsPath, pipeName).RunAsync(Console.In, Console.Out);
    return;
}

if (args.FirstOrDefault() == "exec")
{
    Console.InputEncoding = System.Text.Encoding.UTF8;
    var prompt = await Console.In.ReadToEndAsync();
    var mode = args[Array.IndexOf(args, "--model") + 1];
    var answerPath = args[Array.IndexOf(args, "--output-last-message") + 1];
    if (mode == "broker-research-fixture")
    {
        await File.WriteAllTextAsync(answerPath, JsonSerializer.Serialize(XingQueryChecks.ModelResponse(prompt)));
        return;
    }
    if (mode == "lab-fixture")
    {
        object result = prompt.StartsWith("동결된 시장 판단", StringComparison.Ordinal)
            ? new ResearchDraftPlan(new("조건 충족", "반대 조건", 0, "1주", "조건 무효"),
                StrategyResearchChecks.StrategyFixtureSource, "가상 초안")
            : new StrategyCodeFindings([]);
        await File.WriteAllTextAsync(answerPath, JsonSerializer.Serialize(result));
        return;
    }
    var input = prompt[(prompt.LastIndexOf("\n\n", StringComparison.Ordinal) + 2)..];
    using var json = JsonDocument.Parse(input);
    var data = json.RootElement;
    if (mode == "research-fixture")
    {
        var result = new ResearchAnalysisResult("Fixture briefing", "Known data only", [], []);
        await File.WriteAllTextAsync(answerPath, JsonSerializer.Serialize(result));
        return;
    }
    var evidenceId = mode == "wrong-evidence" ? Guid.NewGuid() : data.GetProperty("snapshotId").GetGuid();
    var response = new SnapshotAnalysisResponse(data.GetProperty("instrumentId").GetString()!,
        evidenceId.ToString(), "observe", "가격 변화를 관찰합니다.", "종가가 이전 저점 미만", "정규장 일정", "다음 완성봉",
        data.GetProperty("expiresAtUtc").GetDateTimeOffset());
    await File.WriteAllTextAsync(answerPath, JsonSerializer.Serialize(response));
    return;
}

if (args is ["--inspect-cache", var dbPath])
{
    var cache = new MarketReadContextFactory(Path.GetFullPath(dbPath));
    await using var db = cache.CreateDbContext();
    Console.WriteLine($"Stock daily rows: {await db.StockChartDatas.CountAsync()}");
    var futures = await db.OFutureContracts.AsNoTracking().ToArrayAsync();
    foreach (var group in futures.GroupBy(row => new { row.ExchangeCode, row.ExchangeName }))
        Console.WriteLine($"Futures exchange: {group.Key.ExchangeCode} / {group.Key.ExchangeName} ({group.Count()})");
    foreach (var group in await db.OFutureMinuteBars.GroupBy(row => row.IntervalMinutes)
                 .Select(group => new { Minutes = group.Key, Count = group.Count(), LatestDate = group.Max(row => row.TradeDate) }).ToListAsync())
        Console.WriteLine($"Futures {group.Minutes}m rows: {group.Count}, latest local date {group.LatestDate}");
    var service = new MarketReadService(cache, new MarketReadState(TimeProvider.System), new ReadSnapshots(TimeProvider.System), TimeProvider.System);
    var list = await service.ExecuteAsync(Guid.Empty, MarketTools.All.Single(tool => tool.Name == "list_instruments"),
        JsonSerializer.SerializeToElement(new { market = "OFuture" }), CancellationToken.None);
    foreach (var instrument in JsonSerializer.SerializeToElement(list, BridgeProtocol.Json).GetProperty("instruments").EnumerateArray())
    {
        var instrumentId = instrument.GetProperty("instrumentId").GetString()!;
        var symbol = instrument.GetProperty("symbol").GetString()!;
        var rawLatest = await db.OFutureMinuteBars.AsNoTracking().Where(row => row.Symbol == symbol && row.IntervalMinutes == 10)
            .OrderByDescending(row => row.TradeDate).ThenByDescending(row => row.TradeTime).FirstOrDefaultAsync();
        if (rawLatest is null) continue;
        var latest = await service.ExecuteAsync(Guid.Empty, MarketTools.All.Single(tool => tool.Name == "get_market_snapshot"),
            JsonSerializer.SerializeToElement(new { instrumentId, interval = "10m" }), CancellationToken.None);
        var bar = JsonSerializer.SerializeToElement(latest, BridgeProtocol.Json).GetProperty("latestCompletedBar");
        if (bar.ValueKind == JsonValueKind.Null)
        {
            Console.WriteLine($"No completed 10m for {instrumentId}, latest stored {rawLatest.TradeDate} {rawLatest.TradeTime}, received {rawLatest.ReceivedAtUtc:O}.");
            continue;
        }
        var date = bar.GetProperty("tradingDate").GetString()!.Replace("-", "");
        var time = bar.GetProperty("localOpenTime").GetString()!.Replace(":", "");
        var original = await db.OFutureMinuteBars.AsNoTracking().SingleOrDefaultAsync(row => row.Symbol == symbol &&
            row.IntervalMinutes == 10 && row.TradeDate == date && row.TradeTime == time);
        if (original is null)
        {
            var minutes = await db.OFutureMinuteBars.AsNoTracking().Where(row => row.Symbol == symbol &&
                row.IntervalMinutes == 1 && row.TradeDate == date).ToListAsync();
            original = OFutureMinuteBarAggregator.AggregateTenMinuteBars(minutes).Single(row => row.TradeTime == time);
        }
        Check(original.Open == bar.GetProperty("open").GetDouble() && original.High == bar.GetProperty("high").GetDouble() &&
              original.Low == bar.GetProperty("low").GetDouble() && original.Close == bar.GetProperty("close").GetDouble() &&
              original.Volume == bar.GetProperty("volume").GetInt64(), "stored chart OHLCV differs from read service");
        Console.WriteLine($"Stored chart matches MCP 10m for {instrumentId} at {date} {time}.");
    }
    return;
}

var folder = Path.Combine(Path.GetTempPath(), "DumbTrader.Mcp.Tests." + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
try
{
    if (args is ["--execution-ledger"])
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await StrategyResearchChecks.VerifyExecutionLedgerAsync(folder, timeout.Token);
        return;
    }
    if (args is ["--performance-filters"])
    {
        PerformanceFilterChecks.Run(folder);
        return;
    }
    PerformanceFilterChecks.Run(folder);
    using var researchTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    await RunAsync(folder);
    await ResearchChecks.RunAsync(folder, researchTimeout.Token);
    await StrategyResearchChecks.VerifyLabAsync(folder, researchTimeout.Token);
    await StrategyResearchChecks.VerifyAutomationAsync(folder, researchTimeout.Token);
    await StrategyResearchChecks.VerifyReviewedStockOrdersAsync(folder, researchTimeout.Token);
    using (var ledgerTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(2)))
        await StrategyResearchChecks.VerifyExecutionLedgerAsync(folder, ledgerTimeout.Token);
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    Environment.ExitCode = 1;
}
finally
{
    SqliteConnection.ClearAllPools();
    try { Directory.Delete(folder, recursive: true); }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(error);
        Environment.ExitCode = 1;
    }
}

static async Task RunAsync(string folder)
{
    using var timeLimit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
    var token = timeLimit.Token;
    var dbPath = Path.Combine(folder, "fixture.db");
    var writer = new FixtureFactory(dbPath);

    await using (var db = writer.CreateDbContext())
    {
        // Model a pre-MCP cache, then apply the app's real extension path twice.
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("ALTER TABLE StockChartDatas DROP COLUMN ReceivedAtUtc");
        db.Database.ExecuteSqlRaw("ALTER TABLE StockChartDatas DROP COLUMN SessionOpen");
        db.Database.ExecuteSqlRaw("ALTER TABLE StockChartDatas DROP COLUMN SessionClose");
        db.Database.ExecuteSqlRaw("""
            INSERT INTO StockChartDatas (shcode, date, open, high, low, close, jdiff_vol, value, jongchk,
                rate, pricechk, ratevalue, sign)
            VALUES ('000001', '20261123', 100, 105, 99, 104, 12, 0, 0, 0, 0, 0, '')
            """);
        db.EnsureCreatedAndExtended();
        db.EnsureCreatedAndExtended();
        db.Stocks.Add(new() { shcode = "000001", hname = "Fixture Stock", gubun = "1" });
        db.OFutureContracts.Add(new() { Symbol = "DEMOZ26", Name = "Fixture Future", ExchangeCode = "CME",
            CurrencyCode = "USD", MaturityYear = "2026", MaturityMonth = "12" });
        db.OFutureContracts.Add(new() { Symbol = "DERIVEDZ26", Name = "Fixture Derived", ExchangeCode = "CME",
            CurrencyCode = "USD" });
        db.StockChartDatas.Add(new() { shcode = "000001", date = "20261124", open = 105, high = 107, low = 100,
            close = 106, jdiff_vol = 22, ReceivedAtUtc = Utc("2026-11-24T06:40:00Z").UtcDateTime });
        db.OFutureMinuteBars.AddRange(
            Future("180000", 101, "2026-11-24T00:11:00Z"),
            Future("182000", 103, "2026-11-24T00:29:59Z"),
            Future("183000", 105, "2026-11-24T00:33:00Z"),
            Future("184000", 107, "2026-11-24T00:41:00Z"));
        foreach (var row in new[] { Future("180000", 101, "2026-11-24T00:00:15Z"),
            Future("180900", 103, "2026-11-24T00:09:59Z"), Future("181000", 105, "2026-11-24T00:10:05Z") })
        {
            row.Symbol = "DERIVEDZ26";
            row.IntervalMinutes = 1;
            db.OFutureMinuteBars.Add(row);
        }
        await db.SaveChangesAsync(token);
    }

    var clock = new FixtureClock(Utc("2026-11-24T08:00:00Z"));
    var state = new MarketReadState(clock);
    state.SetStockWatchlist(["000001"]);
    state.ObserveTrade("OFuture", "DEMOZ26", Utc("2026-11-24T00:33:00Z"));
    state.RecordSignal("OFuture", "DEMOZ26", "paper", "BUY", 1, "fixture-code-hash", clock.GetUtcNow());
    clock.Now = clock.Now.AddSeconds(1);
    var snapshots = new ReadSnapshots(clock);
    var path = Path.Combine(folder, "fixture-grants.dpapi");
    var grants = new ClientGrants(path);
    var full = grants.Issue("Fixture market", ReadScope.Status | ReadScope.Market | ReadScope.Signals);
    var statusOnly = grants.Issue("Fixture status", ReadScope.Status);
    grants.SetEnabled(true);
    Check(File.ReadAllBytes(path).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(full.Credential)) < 0,
        "credential encrypted on disk");

    var readOnly = new MarketReadContextFactory(dbPath);
    using var bridge = new MarketPipeBridge(grants, new MarketReadService(readOnly, state, snapshots, clock), new LoggingService());
    var pipe = $"DumbTrader.Tests.{Guid.NewGuid():N}";
    bridge.Start(pipe);
    using var first = StartStdio(full);
    using var second = StartStdio(statusOnly);
    try
    {
        await Task.WhenAll(Initialize(first), Initialize(second));
        var lists = await Task.WhenAll(Rpc(first, 2, "tools/list"), Rpc(second, 2, "tools/list"));
        Check(lists[0].GetProperty("tools").GetArrayLength() == 5, "exact v1 tool set");
        Check(lists[1].GetProperty("tools").EnumerateArray().Single().GetProperty("name").GetString() == "get_status",
            "discovery is scoped by the app");
        if (Environment.GetEnvironmentVariable("DUMBTRADER_TEST_CODEX_EXE") is { Length: > 0 } codexPath)
            await VerifyCodexAppServerAsync(codexPath, folder, full, path, pipe, token);
        var denied = await Call(second, 3, "get_bars", new { instrumentId = "OFuture/CME/DEMOZ26@2026-12", interval = "10m" });
        Check(denied.GetProperty("code").GetString() == "FORBIDDEN", "tool calls are scoped by the app");
        var unsupported = await Call(first, 3, "send_order", new { });
        Check(unsupported.GetProperty("code").GetString() == "FORBIDDEN", "write methods are rejected");

        var watched = await Call(first, 4, "list_instruments", new { market = "OFuture", watchlistOnly = true });
        Check(watched.GetProperty("instruments")[0].GetProperty("instrumentId").GetString() == "OFuture/CME/DEMOZ26@2026-12",
            "canonical watchlist instrument");
        var derived = await Call(first, 11, "get_market_snapshot", new
        {
            instrumentId = "OFuture/CME/DERIVEDZ26", interval = "10m", asOfUtc = "2026-11-24T00:11:00Z"
        });
        var derivedBar = derived.GetProperty("latestCompletedBar");
        Check(derivedBar.GetProperty("close").GetDouble() == 103 && derivedBar.GetProperty("volume").GetInt64() == 84 &&
            derivedBar.GetProperty("source").GetString()!.EndsWith("read_time_aggregate10m", StringComparison.Ordinal),
            "missing persisted 10m bar is read-time aggregated from completed 1m history");
        var stock = await Call(first, 5, "get_bars", new
        {
            instrumentId = "Stock/KOSPI/000001", interval = "1d", asOfUtc = "2026-11-24T06:35:00Z"
        });
        Check(stock.GetProperty("bars").GetArrayLength() == 1 &&
              stock.GetProperty("bars")[0].GetProperty("close").GetDouble() == 104 &&
              stock.GetProperty("bars")[0].GetProperty("openUtc").GetDateTimeOffset() == Utc("2026-11-23T00:00:00Z"),
            "legacy stock daily bar and receipt cutoff");

        var bars = await Call(first, 6, "get_bars", new
        {
            instrumentId = "OFuture/CME/DEMOZ26@2026-12", interval = "10m",
            fromUtc = "2026-11-24T00:00:00Z", toUtc = "2026-11-24T00:50:00Z", asOfUtc = "2026-11-24T00:33:00Z", limit = 1
        });
        var candle = bars.GetProperty("bars")[0];
        Check(candle.GetProperty("tradingDate").GetString() == "2026-11-23" &&
              candle.GetProperty("localOpenTime").GetString() == "18:00:00" &&
              candle.GetProperty("closeUtc").GetDateTimeOffset() == Utc("2026-11-24T00:10:00Z"),
            "overnight futures bar uses the chart date and UTC interval");
        var quality = bars.GetProperty("quality");
        Check(quality.GetProperty("missingIntervalCount").GetInt32() == 1 &&
              quality.GetProperty("excludedUnconfirmed").GetInt32() == 2, "gap and pending bars");
        var snapshotId = bars.GetProperty("snapshotId").GetGuid();
        var cursor = bars.GetProperty("nextCursor").GetString();
        Check(cursor is not null && snapshots.Describe(snapshotId) is { } summary && summary.Contains("18:20:00"),
            "the WPF diagnostic can find a query snapshot");

        await using (var db = writer.CreateDbContext())
        {
            var row = await db.OFutureMinuteBars.SingleAsync(item => item.TradeTime == "182000", token);
            row.Close = 102;
            row.ReceivedAtUtc = Utc("2026-11-24T00:34:00Z").UtcDateTime;
            await db.SaveChangesAsync(token);
        }
        var page = await Call(first, 7, "get_bars", new { cursor });
        Check(page.GetProperty("snapshotId").GetGuid() == snapshotId &&
              page.GetProperty("bars")[0].GetProperty("close").GetDouble() == 103 &&
              page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null, "paged snapshot survives a stored correction");

        var repository = new StrategyCandidateRepository(Path.Combine(folder, "research"));
        var options = new StrategyEvolutionOptions { CliPath = Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"),
            Model = "observation-fixture", TimeoutSeconds = 10 };
        repository.SaveOptions(options);
        var analysis = new SnapshotAnalysisService(snapshots, new CodexStrategyGenerator(repository), repository, clock);
        var decision = await analysis.AnalyzeAsync(snapshotId, token);
        Check(decision.SnapshotId == snapshotId && decision.Response.Conclusion == "observe" &&
              repository.ReadArtifact(decision.DecisionId, "market-analysis-prompt.txt").Contains("\"close\":103") &&
              repository.ReadArtifact(decision.DecisionId, "market-analysis-decision.json").Contains(decision.PromptHash),
            "reverse Codex call uses the frozen snapshot and persists the decision");
        repository.SaveOptions(options with { Model = "wrong-evidence" });
        try
        {
            await analysis.AnalyzeAsync(snapshotId, token);
            throw new Exception("Expected rejection for a different evidence ID.");
        }
        catch (InvalidOperationException exception)
        {
            Check(exception.Message.Contains("응답이 요청한 형식"), "analysis rejects a mismatched evidence ID");
        }

        var signal = await Call(first, 8, "get_signals", new { instrumentId = "OFuture/CME/DEMOZ26@2026-12", mode = "paper" });
        Check(signal.GetProperty("signals").EnumerateArray().Single().GetProperty("strategyVersion").GetString() ==
              "fixture-code-hash" && signal.GetProperty("partial").GetBoolean(), "observed signals include coverage and hash");
        var status = await Call(second, 4, "get_status", new { });
        Check(!status.GetProperty("brokerConnected").GetBoolean() &&
              status.GetProperty("overseasFutures").GetProperty("lastFeedReceivedAtUtc").GetDateTimeOffset()
                  == Utc("2026-11-24T00:33:00Z"), "disconnected broker with cached market data");

        var badId = Guid.NewGuid().ToString("N");
        var bad = await BridgeProtocol.SendAsync(new(badId, full.Id, new string('0', 64), "get_status", BridgeProtocol.Empty), token, pipe);
        Check(bad.Error?.Code == "FORBIDDEN", "app validates the credential");
        using (var malformed = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await malformed.ConnectAsync(1500, token);
            await malformed.WriteAsync(new byte[] { 255, 255, 255, 127 }, token);
        }
        Check((await Call(second, 5, "get_status", new { })).GetProperty("appOnline").GetBoolean(),
            "invalid IPC frame leaves the bridge usable");

        bridge.Dispose();
        var offline = await Call(first, 9, "get_status", new { });
        Check(offline.GetProperty("code").GetString() == "APP_OFFLINE", "offline app error");
        bridge.Start(pipe);
        Check((await Call(second, 6, "get_status", new { })).GetProperty("appOnline").GetBoolean(), "reconnect after bridge restart");

        new ClientGrants(path).Revoke(full.Id);
        var revoked = await Call(first, 10, "get_status", new { });
        Check(revoked.GetProperty("code").GetString() == "FORBIDDEN", "open stdio host notices revocation");
        var replay = await BridgeProtocol.SendAsync(new(badId, full.Id, full.Credential, "get_status", BridgeProtocol.Empty), token, pipe);
        Check(replay.Error?.Code == "FORBIDDEN", "revocation is enforced by the app for cached credentials");
        first.StandardInput.Close();
        second.StandardInput.Close();
        await Task.WhenAll(first.WaitForExitAsync(token), second.WaitForExitAsync(token));
        Check(first.ExitCode == 0 && second.ExitCode == 0, "stdio host exits cleanly");
        Console.WriteLine("MCP integration checks passed.");
    }
    finally
    {
        foreach (var process in new[] { first, second })
            if (!process.HasExited) process.Kill();
    }

    Process StartStdio(ClientGrant grant)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true,
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
            start.ArgumentList.Add(typeof(FixtureFactory).Assembly.Location);
        foreach (var value in new[] { "--stdio", grant.Id.ToString(), path, pipe })
            start.ArgumentList.Add(value);
        return Process.Start(start) ?? throw new InvalidOperationException("Cannot start stdio test process.");
    }

    async Task Initialize(Process child)
    {
        var info = await Rpc(child, 1, "initialize", new { protocolVersion = "2025-11-25",
            capabilities = new { }, clientInfo = new { name = "fixture", version = "1" } });
        Check(info.GetProperty("protocolVersion").GetString() == "2025-11-25", "MCP protocol negotiation");
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
    }

    async Task<JsonElement> Call(Process child, int id, string name, object arguments) =>
        (await Rpc(child, id, "tools/call", new { name, arguments })).GetProperty("structuredContent");

    async Task<JsonElement> Rpc(Process child, int id, string method, object? parameters = null)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        await child.StandardInput.WriteLineAsync(request);
        var line = await child.StandardOutput.ReadLineAsync(token) ?? throw new InvalidOperationException("Missing MCP reply.");
        using var response = JsonDocument.Parse(line);
        Check(response.RootElement.GetProperty("id").GetInt32() == id, "JSON-RPC reply ID");
        if (response.RootElement.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.GetRawText());
        return response.RootElement.GetProperty("result").Clone();
    }
}

static async Task VerifyCodexAppServerAsync(string codexPath, string folder, ClientGrant grant,
    string grantsPath, string pipeName, CancellationToken token)
{
    var start = new ProcessStartInfo(codexPath)
    {
        WorkingDirectory = folder, RedirectStandardInput = true,
        RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
    };
    var launcher = JsonSerializer.Serialize(Path.Combine(AppContext.BaseDirectory, "MarketRead.Tests.exe"));
    var arguments = JsonSerializer.Serialize(new[] { "--stdio", grant.Id.ToString(), grantsPath, pipeName });
    var sqlite = JsonSerializer.Serialize(folder);
    foreach (var argument in new[] { "app-server", "--stdio", "--disable", "enable_mcp_apps",
                 "-c", $"sqlite_home={sqlite}", "-c", "analytics.enabled=false", "-c",
                 $"mcp_servers={{dumbtrader_fixture={{command={launcher},args={arguments}}}}}" })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start Codex App Server.");
    try
    {
        await Send(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "dumbtrader_fixture", version = "1" } } });
        await Receive(1);
        await Send(new { method = "initialized" });
        await Send(new { id = 2, method = "mcpServerStatus/list",
            @params = new { serverName = "dumbtrader_fixture", detail = "toolsAndAuthOnly" } });
        var status = await Receive(2);
        var tools = status.GetProperty("data").EnumerateArray().Single().GetProperty("tools");
        Check(tools.TryGetProperty("get_bars", out _) && tools.TryGetProperty("get_status", out _),
            "installed Codex App Server discovered DumbTrader tools");
        await Send(new { id = 3, method = "thread/start", @params = new { cwd = folder, ephemeral = true } });
        var threadId = (await Receive(3)).GetProperty("thread").GetProperty("id").GetString();
        await Send(new { id = 4, method = "mcpServer/tool/call", @params = new
        {
            threadId, server = "dumbtrader_fixture", tool = "get_bars",
            arguments = new { instrumentId = "OFuture/CME/DEMOZ26@2026-12", interval = "10m",
                asOfUtc = "2026-11-24T00:33:00Z", limit = 1 }
        } });
        var bars = (await Receive(4)).GetProperty("structuredContent").GetProperty("bars");
        Check(bars.GetArrayLength() == 1 && bars[0].GetProperty("close").GetDouble() == 103,
            "installed Codex App Server can read the fixture's last completed bar");
        Console.WriteLine("Installed Codex App Server discovery and fixture lookup passed.");
    }
    finally
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(CancellationToken.None);
    }

    Task Send(object request) => process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));

    async Task<JsonElement> Receive(int id)
    {
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
        {
            using var document = JsonDocument.Parse(line);
            var response = document.RootElement;
            if (!response.TryGetProperty("id", out var replyId) || !replyId.TryGetInt32(out var value) || value != id)
                continue;
            if (response.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"Codex App Server error {error.GetProperty("code")}: {error.GetProperty("message")}");
            return response.GetProperty("result").Clone();
        }
        throw new InvalidOperationException("Codex App Server closed without a response.");
    }
}

static OFutureMinuteBar Future(string time, double close, string received) =>
    new() { Symbol = "DEMOZ26", IntervalMinutes = 10, TradeDate = "20261123", TradeTime = time,
        Open = 100, High = 110, Low = 90, Close = close, Volume = 42, ReceivedAtUtc = Utc(received).UtcDateTime };

static DateTimeOffset Utc(string text) => DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

static void Check(bool passed, string message)
{
    if (!passed) throw new InvalidOperationException(message);
}

sealed class FixtureClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class FixtureFactory(string path) : IDbContextFactory<DumbTraderDbContext>
{
    public DumbTraderDbContext CreateDbContext() => new(new DbContextOptionsBuilder<DumbTraderDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder { DataSource = path }.ToString()).Options);
}
