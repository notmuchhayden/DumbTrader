// This file/class was renamed from AccountStoreService to AccountService
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows.Threading;
using DumbTrader.Models;

namespace DumbTrader.Services
{
    public class AccountService
    {
        private readonly LoggingService _loggingService;
        private readonly XingQueryExecutor _queries;
        private readonly IXASessionService _session;
        private readonly StockLiveOrderLedger _stockLiveOrders;
        private readonly List<IXARealService> _stockOrderFeeds = new();
        private readonly DispatcherTimer _stockRefreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private AccountInfo? _pendingStockRefresh;
        private const string ReturnTr = "FOCCQ33600";
        public event EventHandler<AccountInfo>? StockBalanceRefreshRequested;
        public event EventHandler<AccountInfo>? StockBrokerEventMissed;
        public event EventHandler<StockBrokerOrderEvent>? StockBrokerEventObserved;

        // 설정 파일 경로
        private readonly string _accountPath = "account.json";

        private AccountInfo? _currentAccount; // 현재 선택된 계좌 정보를 저장하는 필드
        public AccountInfo? CurrentAccount
        {
            get => _currentAccount;
            set
            {
                if (_currentAccount != value)
                {
                    _currentAccount = value;
                    if (_currentAccount != null)
                    {
                        CurrentAccountUpdated?.Invoke(this, _currentAccount); // 계좌 정보가 업데이트되었음을 알리는 이벤트 발생
                    }
                }
            }
        }

        public event EventHandler<AccountInfo>? CurrentAccountUpdated;
        public event EventHandler<IReadOnlyList<AccountInfo>>? AccountListRefreshed;
        public AccountService(LoggingService loggingService, XingQueryExecutor queries, IXASessionService session,
            StockLiveOrderLedger stockLiveOrders)
        {
            _loggingService = loggingService;
            _queries = queries;
            _session = session;
            _stockLiveOrders = stockLiveOrders;

            // 애플리케이션 시작 시 설정 파일에서 계좌 정보 로드
            LoadConfig();
            _stockRefreshTimer.Tick += (_, _) =>
            {
                _stockRefreshTimer.Stop();
                var account = _pendingStockRefresh;
                _pendingStockRefresh = null;
                if (_session.IsConnected && account is not null)
                {
                    StockBalanceRefreshRequested?.Invoke(this, account);
                }
            };
            _session.AddLoginEventHandler((code, _) =>
            {
                if (code == "0000") SubscribeStockOrderEvents();
            });
            _session.AddLogoutEventHandler(ResetStockOrderEvents);
            _session.AddDisconnectEventHandler(ResetStockOrderEvents);
            if (_session.IsConnected) SubscribeStockOrderEvents();
        }

        internal static StockPeriodReturn? ReadPeriodReturn(XingTrResponse result, string account, DateTime start, DateTime end)
        {
            const string echo = ReturnTr + "OutBlock1";
            var echoedAccount = result.GetFieldData(echo, "AcntNo", 0);
            if (!XingAccountAccess.MatchesOptionalEcho(echoedAccount, account))
                throw new XingQueryException("response_error", "기간 수익률 응답의 계좌가 요청과 일치하지 않습니다. " +
                    $"({XingAccountAccess.DescribeOptionalEcho(echoedAccount, account)})");
            string Read(string block, string field) => result.GetFieldData(block, field, 0).TrimEnd('\0', ' ', '\t', '\r', '\n').TrimStart();
            bool DifferentDay(string field, DateTime expected) =>
                DateTime.TryParseExact(Read(echo, field), "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date) && date != expected.Date;
            if (DifferentDay("QrySrtDt", start) || DifferentDay("QryEndDt", end))
                throw new XingQueryException("response_error", "기간 수익률 응답의 조회 기간이 요청과 일치하지 않습니다.");
            string Field(string name) => Read(ReturnTr + "OutBlock2", name);
            return decimal.TryParse(Field("InvstErnrat"), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate)
                && long.TryParse(Field("InvstPlAmt"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var profit)
                ? new(start, end, rate, profit) : null;
        }

        private void SubscribeStockOrderEvents()
        {
            if (_stockOrderFeeds.Count != 0) return;
            foreach (var code in new[] { "SC0", "SC1", "SC2", "SC3", "SC4" })
            {
                try
                {
                    var feed = XingBridge.Real();
                    if (!feed.LoadFromResFile(feed is XARealService or XingProxy ? XingTrInventory.FeedPath(code, null, "ordno") : XingTrResource.ResourcePath(code)))
                    {
                        _loggingService.Log($"주식 주문 실시간 리소스 로드 실패 ({code})");
                        continue;
                    }
                    feed.AddReceiveRealDataEventHandler(_ =>
                    {
                        var number = feed.GetFieldData("OutBlock", "accno").Trim();
                        var normalized = number.Replace("-", "");
                        if (normalized.Length == 0) return;
                        var matched = GetAccounts().FirstOrDefault(a =>
                            string.Equals(a.AccountNumber.Trim().Replace("-", ""), normalized, StringComparison.Ordinal))
                            ?? (CurrentAccount is { } current &&
                                string.Equals(current.AccountNumber.Trim().Replace("-", ""), normalized, StringComparison.Ordinal)
                                ? current : null);
                        if (matched is null) return;
                        if (!RecordStockBrokerEvent(feed, code, normalized))
                            StockBrokerEventMissed?.Invoke(this, matched);
                        _pendingStockRefresh = matched;
                        _stockRefreshTimer.Start();
                    });
                    feed.AdviseRealData();
                    _stockOrderFeeds.Add(feed);
                }
                catch (Exception ex) { _loggingService.Log($"주식 주문 실시간 구독 실패 ({code}): {ex.Message}"); }
            }
        }

        private bool RecordStockBrokerEvent(IXARealService feed, string code, string account)
        {
            long Number(string name) => long.TryParse(feed.GetFieldData("OutBlock", name).Trim(),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;
            try
            {
                var update = new StockBrokerOrderEvent(account,
                    StockMinuteBarStore.MarketNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                    code, Number("ordno"), Number("orgordno"),
                    code == "SC1" ? Number("execno") : 0,
                    code == "SC1" ? Number("execqty") : code == "SC3" ? Number("orgordcancqty") : 0,
                    code == "SC1" ? Number("execprc") : 0,
                    feed.GetFieldData("OutBlock", code == "SC0" ? "expcode" : "shtnIsuno").Trim(),
                    feed.GetFieldData("OutBlock", "bnstp").Trim());
                StockBrokerEventObserved?.Invoke(this, update);
                _ = PersistStockBrokerEventAsync(update);
                return true;
            }
            catch (Exception)
            {
                _loggingService.Log($"주식 주문 이벤트를 읽지 못했습니다 ({code}).");
                return false;
            }
        }

        private async Task PersistStockBrokerEventAsync(StockBrokerOrderEvent update)
        {
            var stage = update.Code switch
            {
                "SC0" => "접수", "SC1" => "체결", "SC2" => "정정", "SC3" => "취소", _ => "거부"
            };
            var side = update.Side switch { "1" => "매도", "2" => "매수", _ => "방향 미상" };
            var execution = update.Code == "SC1"
                ? $" · 체결번호 {update.ExecutionNumber} · {update.Quantity}주 @ {update.Price:N0}"
                : update.OriginalOrderNumber > 0 ? $" · 원주문 {update.OriginalOrderNumber}" : "";
            var details = $"{update.Code} {stage} · {update.Symbol} · {side} · 주문번호 {update.OrderNumber}{execution}";
            try
            {
                if (await _stockLiveOrders.RecordBrokerEventAsync(update).ConfigureAwait(false))
                    _loggingService.Log($"[주식 증권사 주문] {details}");
                else if (update.OrderNumber <= 0 || (update.Code == "SC1"
                    && (update.ExecutionNumber <= 0 || update.Quantity <= 0 || update.Price <= 0)))
                    _loggingService.Log($"[주식 증권사 주문 오류] 필수 필드 누락 · {details}");
            }
            catch (Exception ex)
            {
                _loggingService.Log($"[주식 증권사 주문 오류] 저장 실패 · {details} · {ex.GetType().Name}");
            }
        }

        private void ResetStockOrderEvents()
        {
            _stockRefreshTimer.Stop();
            _pendingStockRefresh = null;
            foreach (var feed in _stockOrderFeeds)
            {
                try { feed.UnadviseRealData(); }
                catch (Exception ex) { _loggingService.Log($"주식 주문 실시간 해제 실패: {ex.Message}"); }
            }
            foreach (var feed in _stockOrderFeeds) (feed as IDisposable)?.Dispose();
            _stockOrderFeeds.Clear();
        }

        public void SaveConfig()
        {
            try
            {
                if (CurrentAccount != null)
                {
                    var options = new JsonSerializerOptions { WriteIndented = true };
                    string jsonString = JsonSerializer.Serialize(CurrentAccount, options);
                    File.WriteAllText(_accountPath, jsonString);
                }
            }
            catch
            {
                // 저장 중 오류 발생 시 예외 처리 (필요시 로깅)
                _loggingService.Log("계정 정보 저장중 오류 발생.");
            }
        }

        public void LoadConfig()
        {
            try
            {
                if (File.Exists(_accountPath))
                {
                    string jsonString = File.ReadAllText(_accountPath);
                    CurrentAccount = JsonSerializer.Deserialize<AccountInfo>(jsonString);
                }
            }
            catch
            {
                // 로드 중 오류 발생 시 예외 처리 (필요시 로깅)
                _loggingService.Log("계정 정보 로드중 오류 발생.");
            }
        }

        public IReadOnlyList<AccountInfo> GetAccounts()
        {
            if (!_queries.HasSession) return [];
            var accounts = new List<AccountInfo>();
            var count = _session.GetAccountListCount();
            for (var index = 0; index < count; index++)
            {
                var number = _session.GetAccountList(index)?.Trim();
                if (string.IsNullOrEmpty(number)) continue;
                accounts.Add(new AccountInfo
                {
                    AccountNumber = number,
                    AccountName = _session.GetAccountName(number)?.Trim() ?? "",
                    AccountDetailName = _session.GetAcctDetailName(number)?.Trim() ?? "",
                    AccountNickname = _session.GetAcctNickname(number)?.Trim() ?? ""
                });
            }
            return accounts;
        }

        public IReadOnlyList<AccountInfo> RefreshAccounts()
        {
            var accounts = GetAccounts();
            AccountListRefreshed?.Invoke(this, accounts);
            return accounts;
        }

        public void NotifyAccountTraded(string accountNumber)
        {
            if (string.IsNullOrWhiteSpace(accountNumber)) return;
            var normalized = accountNumber.Trim().Replace("-", "");
            var matched = GetAccounts().FirstOrDefault(a =>
                string.Equals(a.AccountNumber.Trim().Replace("-", ""), normalized, StringComparison.Ordinal));
            if (matched is null) return;
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.CheckAccess())
                StockBalanceRefreshRequested?.Invoke(this, matched);
            else
                _ = dispatcher.BeginInvoke(() => StockBalanceRefreshRequested?.Invoke(this, matched));
        }

        internal static StockAccountSummary? ReadStockSummary(Func<string, string> read)
        {
            long? Amount(string name) => long.TryParse(read(name), NumberStyles.Integer | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out var value) ? value : null;
            var rate = decimal.TryParse(read("PnlRat"), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                ? (decimal?)parsed : null;
            var summary = new StockAccountSummary(Amount("Dps"), Amount("BalEvalAmt"), rate,
                Amount("InvstOrgAmt"), Amount("InvstPlAmt"));
            return summary is { Deposit: null, BalanceValue: null, ProfitRate: null, Investment: null, Profit: null }
                ? null : summary;
        }

    }

    public sealed record StockPeriodReturn(DateTime Start, DateTime End, decimal Rate, long Profit);
    public sealed record StockAccountSummary(long? Deposit, long? BalanceValue, decimal? ProfitRate, long? Investment, long? Profit);
}
