using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using DumbTrader.Services;

internal static class XingDemoSmoke
{
    private const string DemoServer = "demo.ebestsec.co.kr";
    private const string Usage = """
        MarketRead.Tests.exe --xing-demo-smoke Stock/KOSPI/005930 Stock/KOSPI/069500 FUTURE_CONTRACT [--accounts] [--report FILE]
        MarketRead.Tests.exe --xing-demo-smoke --accounts-only [--report FILE]
        """;

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["--help"]) { Console.WriteLine(Usage); return 0; }
        string? reportPath = null;
        if (Array.IndexOf(args, "--report") is var reportIndex && reportIndex >= 0)
        {
            if (reportIndex != args.Length - 2 || string.IsNullOrWhiteSpace(args[reportIndex + 1]))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            reportPath = args[reportIndex + 1];
            args = args[..reportIndex];
        }
        var accountOnly = args is ["--accounts-only"];
        var checkAccounts = accountOnly || args.LastOrDefault() == "--accounts";
        if (checkAccounts && !accountOnly) args = args[..^1];
        (string StockId, string Stock, string EtfId, string Etf, string Future)? market = null;
        if (!accountOnly)
        {
            if (args is not [var stockId, var etfId, var future] || !TryStockSymbol(stockId, out var stock)
                || !TryStockSymbol(etfId, out var etf) || stock == etf || future.Length is < 1 or > 8
                || !future.All(char.IsAsciiLetterOrDigit))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            market = (stockId, stock, etfId, etf, future.ToUpperInvariant());
        }
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("Enter demo credentials directly in an interactive console.");
            return 2;
        }

        using var report = reportPath is null ? null : new StreamWriter(new FileStream(reportPath, FileMode.CreateNew,
            FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        void Record(string line)
        {
            Console.WriteLine(line);
            report?.WriteLine(line);
        }
        Record("Read-only Xing demo verification. Waiting for manual login.");
        Console.Write("Demo ID: ");
        var id = Console.ReadLine()?.Trim();
        Console.Write("Demo password: ");
        var password = ReadPassword();
        if (string.IsNullOrEmpty(id) || password.Length == 0) return 2;

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => { ready.SetResult(Dispatcher.CurrentDispatcher); Dispatcher.Run(); }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task;
        XASessionService? session = null;
        XingQueryExecutor? executor = null;
        try
        {
            var loggedIn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            await dispatcher.InvokeAsync(() =>
            {
                session = new XASessionService();
                executor = new XingQueryExecutor(new XingTrQuerySchedulerService(), session, new LoggingService(),
                    dispatcher, () => new XAQueryService());
                session.AddLoginEventHandler((code, _) => loggedIn.TrySetResult(code == "0000"));
                if (!session.Connect(DemoServer, 20001) || !session.Login(id, password, "", 0, false))
                    loggedIn.TrySetResult(false);
            }).Task;
            password = string.Empty;
            if (!await loggedIn.Task.WaitAsync(TimeSpan.FromSeconds(30), token))
            {
                Record("Xing demo login did not succeed.");
                return 1;
            }
            if (!XingReviewSession.IsDemoServer(session!.ConnectedServer) || !executor!.HasSession)
                throw new InvalidOperationException("Xing demo session was not established.");

            Record("Xing demo login succeeded.");
            var smoke = new XingDemoSmokeRun(executor, token, Record);
            var marketStatus = market is { } request
                ? await smoke.RunAsync(request.StockId, request.Stock, request.EtfId, request.Etf, request.Future) : 0;
            if (!checkAccounts) return marketStatus;
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var accounts = await dispatcher.InvokeAsync(() => Enumerable.Range(0, session.GetAccountListCount())
                .Select(index => session.GetAccountList(index).Trim()).Where(number => number.Length > 0).ToArray()).Task;
            var accountStatus = await smoke.RunAccountsAsync(session, accounts, () => deadline.CancelAfter(TimeSpan.FromMinutes(2)));
            return marketStatus == 0 && accountStatus == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Record($"Xing demo verification stopped ({error.GetType().Name}).");
            return 1;
        }
        finally
        {
            password = string.Empty;
            await dispatcher.InvokeAsync(() =>
            {
                executor?.Dispose();
                session?.Logout();
                session?.Disconnect();
            }).Task;
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            thread.Join(TimeSpan.FromSeconds(3));
        }
    }

    private static string ReadPassword()
    {
        var characters = new List<char>();
        try
        {
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) return new string(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(characters));
                if (key.Key == ConsoleKey.Escape) return string.Empty;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (characters.Count > 0)
                    {
                        characters[^1] = '\0';
                        characters.RemoveAt(characters.Count - 1);
                    }
                }
                else if (!char.IsControl(key.KeyChar) && characters.Count < 128) characters.Add(key.KeyChar);
            }
        }
        finally
        {
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(characters).Clear();
            Console.WriteLine();
        }
    }

    private static bool TryStockSymbol(string id, out string symbol)
    {
        var parts = id.Split('/');
        symbol = parts[^1];
        return parts.Length == 3 && parts[0] == "Stock" && parts[1] is "KOSPI" or "KOSDAQ" or "KRX"
            && symbol.Length == 6 && symbol.All(char.IsAsciiLetterOrDigit);
    }

    private sealed record AccountSelection(string Number, string Password);

    private static AccountSelection? SelectAccount(string[] accounts, string market, bool optional = false)
    {
        Console.Write($"{market} demo account list index{(optional ? " (Enter to skip)" : "")}: ");
        var input = Console.ReadLine();
        if (optional && string.IsNullOrWhiteSpace(input)) return null;
        var number = int.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 1 && index <= accounts.Length
            ? accounts[index - 1] : accounts.FirstOrDefault(account => input is not null && XingAccountAccess.Matches(account, input));
        if (number is null) throw new InvalidOperationException("Select a demo account from the displayed list.");
        Console.Write("Account password: ");
        var secret = ReadPassword();
        if (secret.Length is < 1 or > 8) throw new InvalidOperationException("An account password with 1–8 characters is required.");
        return new(number, secret);
    }

    private sealed class XingDemoSmokeRun(XingQueryExecutor executor, CancellationToken token, Action<string> record)
    {
        private int _failures;

        internal async Task<int> RunAsync(string stockId, string stock, string etfId, string etf, string future)
        {
            await CheckAsync("t1101", async () =>
            {
                async Task<string> Quote(string symbol)
                {
                    var row = await ReadAsync("t1101", "t1101InBlock", [("shcode", symbol)]);
                    Match(row, "t1101OutBlock", "shcode", symbol);
                    return $"{symbol} price={Number(row, "t1101OutBlock", "price")}";
                }
                return string.Join(", ", await Task.WhenAll(Quote(stock), Quote(etf)));
            });
            await CheckAsync("t8407", async () =>
            {
                var rows = await ReadAsync("t8407", "t8407InBlock", [("nrec", "2"), ("shcode", stock + etf)]);
                const string block = "t8407OutBlock1";
                var symbols = Enumerable.Range(0, rows.GetBlockCount(block)).Select(i => Field(rows, block, "shcode", i))
                    .ToHashSet(StringComparer.Ordinal);
                if (!symbols.SetEquals([stock, etf])) throw new InvalidOperationException("The repeated responses do not match both inputs.");
                return $"{symbols.Count} requested symbols returned";
            });
            await CheckAsync("t8410", async () =>
            {
                var today = DailyResearchMemory.KoreaDay(DateTimeOffset.UtcNow);
                string Key(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var rows = await ReadAsync("t8410", "t8410InBlock", [("shcode", stock), ("gubun", "2"), ("qrycnt", "30"),
                    ("sdate", Key(today.AddDays(-21))), ("edate", Key(today)), ("cts_date", ""), ("comp_yn", "Y"), ("sujung", "Y")],
                    decompress: "t8410OutBlock1");
                Match(rows, "t8410OutBlock", "shcode", stock);
                const string block = "t8410OutBlock1";
                return $"{rows.GetBlockCount(block)} decompressed rows, date={Field(rows, block, "date")}, close={Number(rows, block, "close")}";
            });
            await CheckAsync("o3105", async () =>
            {
                var row = await ReadAsync("o3105", "o3105InBlock", [("symbol", future)]);
                Match(row, "o3105OutBlock", "Symbol", future);
                return $"{future} contract metadata received";
            });
            await CheckAsync("o3103", () => FuturesPagesAsync(future));
            var catalog = new BrokerQueryCatalog(executor, TimeProvider.System);
            var koreaDate = DailyResearchMemory.KoreaDay(DateTimeOffset.UtcNow);
            string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await CheckAsync("t1702", () => CatalogAsync(catalog, "stock.investor_flow",
                new(stockId, Iso(koreaDate.AddDays(-14)), Iso(koreaDate), null), ["foreignNet", "institutionNet"]));
            await CheckAsync("t1901", () => CatalogAsync(catalog, "stock.etf_nav", new(etfId, null, null, null), ["price", "nav"]));
            await CheckAsync("t1405", () => CatalogAsync(catalog, "stock.market_alert", new(stockId, null, null, "halt"), []));
            record($"Demo market checks finished with {_failures} failure(s). Compare the observed values with the broker screen at the same time.");
            return _failures == 0 ? 0 : 1;
        }

        internal async Task<int> RunAccountsAsync(IXASessionService session, string[] accounts, Action startDeadline)
        {
            if (accounts.Length == 0)
            {
                record("No accounts were returned for the demo login.");
                return 1;
            }
            Console.WriteLine("The account checks print masked labels and validation results only.");
            for (var i = 0; i < accounts.Length; i++)
                Console.WriteLine($"{i + 1}. ••••{accounts[i][^Math.Min(4, accounts[i].Length)..]}");

            var stock = SelectAccount(accounts, "Domestic stock")!;
            var anotherStock = SelectAccount(accounts, "Second domestic stock", optional: true);
            if (anotherStock is not null && XingAccountAccess.Matches(stock.Number, anotherStock.Number))
                throw new InvalidOperationException("Select a distinct second account.");
            var future = SelectAccount(accounts, "Overseas futures")!;
            startDeadline();
            await CheckAsync("CSPAQ12300", async () =>
            {
                await CheckStockAccountAsync(session, stock);
                if (anotherStock is not null)
                {
                    await CheckStockAccountAsync(session, anotherStock);
                    await CheckStockAccountAsync(session, stock);
                }
                return anotherStock is null ? "account identity and balance fields match" : "account identity matches after switching A → B → A";
            });
            await CheckAsync("FOCCQ33600", async () =>
            {
                var today = DailyResearchMemory.KoreaDay(DateTimeOffset.UtcNow);
                string Key(DateOnly date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var result = await ReadAsync("FOCCQ33600", "FOCCQ33600InBlock1", [("RecCnt", "1"), ("AcntNo", stock.Number),
                    ("Pwd", stock.Password), ("QrySrtDt", Key(today.AddDays(-21))), ("QryEndDt", Key(today)), ("TermTp", "1")],
                    accountScope: () => XingAccountAccess.RequireMember(session, stock.Number));
                var parsed = AccountService.ReadPeriodReturn(result, stock.Number, today.AddDays(-21).ToDateTime(TimeOnly.MinValue),
                    today.ToDateTime(TimeOnly.MinValue));
                var echo = Field(result, "FOCCQ33600OutBlock1", "AcntNo");
                var echoSummary = echo.Length == 0 ? "omitted" : XingAccountAccess.Matches(echo, stock.Number) ? "matched" : "accepted optional format";
                return $"account echo {echoSummary}, period-return fields {(parsed is null ? "empty" : "decoded")}";
            });
            await CheckAsync("CIDBQ03000", async () =>
            {
                var balance = new OFutureBalanceService(executor, new LoggingService(), session);
                // Use the same account-type code as the account-summary screen.
                var result = await balance.QueryAsync(new("1", future.Number, future.Password), token);
                if (!result.Success || result.Rows.Count == 0 || result.Rows.Any(row =>
                        !XingAccountAccess.Matches(row.AccountNumber, future.Number) || string.IsNullOrWhiteSpace(row.CurrencyCode)))
                    throw new InvalidOperationException("Futures balance with matching account and currency rows was not observed.");
                return $"account identity matches across {result.Rows.Count} currency row(s)";
            });
            record($"Demo verification finished with {_failures} total failure(s).");
            return _failures == 0 ? 0 : 1;
        }

        private async Task CheckStockAccountAsync(IXASessionService session, AccountSelection account)
        {
            var result = await ReadAsync("CSPAQ12300", "CSPAQ12300InBlock1",
                [("RecCnt", "1"), ("AcntNo", account.Number), ("Pwd", account.Password)],
                accountScope: () => XingAccountAccess.RequireMember(session, account.Number));
            CheckAccountEcho(result, "CSPAQ12300OutBlock1", account);
            Number(result, "CSPAQ12300OutBlock2", "Dps");
            Number(result, "CSPAQ12300OutBlock2", "BalEvalAmt");
        }

        private static void CheckAccountEcho(XingTrResponse result, string block, AccountSelection account)
        {
            if (!XingAccountAccess.Matches(Field(result, block, "AcntNo"), account.Number))
                throw new InvalidOperationException("The returned account does not match the selected account.");
        }

        private async Task CheckAsync(string code, Func<Task<string>> check)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var summary = await check();
                record($"{DateTimeOffset.UtcNow:O} {code} OK: {summary}");
            }
            catch (XingQueryException error) { _failures++; record($"{code} FAILED: {error.Code}"); }
            catch (InvalidOperationException error) { _failures++; record($"{code} FAILED: {error.Message}"); }
        }

        private async Task<XingTrResponse> ReadAsync(string code, string input, (string Field, string Value)[] fields,
            string? decompress = null, Action? accountScope = null)
        {
            XingTrResponse? response = null;
            await executor.ReadAsync(code, (query, _) =>
                {
                    accountScope?.Invoke();
                    XingTrInput.Set(query, input, fields);
                },
                query => new XingTrResponse(code, query, decompress), row => { response = row; return false; }, token,
                XingRequestPriority.Interactive, paged: false, lifetime: TimeSpan.FromSeconds(25));
            return response!;
        }

        private async Task<string> FuturesPagesAsync(string symbol)
        {
            var date = "";
            var time = "";
            var pages = new List<HashSet<string>>();
            await executor.ReadAsync("o3103", (query, _) => XingTrInput.Set(query, "o3103InBlock", ("shcode", symbol),
                    ("ncnt", "1"), ("readcnt", "5"), ("cts_date", date), ("cts_time", time)),
                query => new XingTrResponse("o3103", query), response =>
                {
                    Match(response, "o3103OutBlock", "shcode", symbol);
                    const string block = "o3103OutBlock1";
                    var rows = Enumerable.Range(0, response.GetBlockCount(block))
                        .Select(i => Field(response, block, "date", i) + Field(response, block, "time", i)).ToHashSet(StringComparer.Ordinal);
                    if (rows.Count == 0) throw new InvalidOperationException("No futures minute bars returned.");
                    pages.Add(rows);
                    date = Field(response, "o3103OutBlock", "cts_date");
                    time = Field(response, "o3103OutBlock", "cts_time");
                    return pages.Count == 1 && response.IsNext && DateTime.TryParseExact(date + time, "yyyyMMddHHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
                }, token, XingRequestPriority.Interactive, paged: true, lifetime: TimeSpan.FromSeconds(35));
            if (pages.Count != 2 || !pages[1].Except(pages[0]).Any())
                throw new InvalidOperationException("A second distinct page was not observed. Retry with an active contract that has minute history.");
            return $"{symbol} returned two distinct pages";
        }

        private async Task<string> CatalogAsync(BrokerQueryCatalog catalog, string id, BrokerQueryInput input, string[] numericFields)
        {
            var description = JsonSerializer.SerializeToElement(catalog.Describe(id));
            var version = description.GetProperty("catalogVersion").GetString()!;
            var remaining = 2;
            var result = await catalog.RunAsync(id, version, input, () => remaining-- > 0, token);
            if (result.ReceivedAtUtc is null || numericFields.Length > 0 &&
                !result.Rows.Any(row => numericFields.All(field => row.GetValueOrDefault(field) is decimal)))
                throw new InvalidOperationException("A response with all required numeric values was not observed.");
            var first = result.Rows.FirstOrDefault();
            return $"{result.Status}, {result.Rows.Count} rows" + (first is null ? "" : $", first={ResearchJson.Write(first)}");
        }

        private static void Match(XingTrResponse response, string block, string field, string expected)
        {
            if (!string.Equals(Field(response, block, field), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The returned instrument does not match the request.");
        }

        private static string Field(XingTrResponse response, string block, string field, int index = 0) =>
            response.GetFieldData(block, field, index).Trim();

        private static decimal Number(XingTrResponse response, string block, string field) =>
            decimal.TryParse(Field(response, block, field), NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                ? number : throw new InvalidOperationException($"Missing or invalid numeric field {field}.");
    }
}
