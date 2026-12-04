// This file/class was renamed from AccountStoreService to AccountService
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Windows.Threading;
using DumbTrader.Models;
using Microsoft.EntityFrameworkCore;

namespace DumbTrader.Services
{
    public class AccountService
    {
        private readonly DumbTraderDbContext _dbContext;
        private readonly LoggingService _loggingService;
        private readonly XingQueryExecutor _queries;
        private readonly IXASessionService _session;
        private readonly StockLiveOrderLedger _stockLiveOrders;
        private readonly List<IXARealService> _stockOrderFeeds = new();
        private readonly DispatcherTimer _stockRefreshTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private AccountInfo? _pendingStockRefresh;
        private const string ReturnTr = "FOCCQ33600";
        private sealed record ReturnSettings(AccountInfo Account, DateTime Start, DateTime End, string Password);
        private ReturnSettings? _returnSettings;
        public event EventHandler<StockPeriodReturn>? StockPeriodReturnUpdated;
        public event EventHandler<string>? StockPeriodReturnStatus;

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
                    _returnSettings = null;
                    if (_currentAccount != null)
                    {
                        CurrentAccountUpdated?.Invoke(this, _currentAccount); // 계좌 정보가 업데이트되었음을 알리는 이벤트 발생
                    }
                }
            }
        }

        public event EventHandler<AccountInfo>? CurrentAccountUpdated;
        public event EventHandler<AccountCSPAQ12300OutBlock2>? AccountDetailInfoUpdated; // (CSPAQ12300)
        public event EventHandler<StockAccountSummary>? StockSummaryUpdated;
        public event EventHandler<string>? StockSummaryStatus;

        public AccountService(DumbTraderDbContext dbContext, LoggingService loggingService,
            XingQueryExecutor queries, IXASessionService session, StockLiveOrderLedger stockLiveOrders)
        {
            _dbContext = dbContext;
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
                if (_session.IsConnected && account is not null && ReferenceEquals(CurrentAccount, account))
                {
                    RequestStockAccountInfo(account.AccountNumber, account);
                    if (_returnSettings is { } settings && ReferenceEquals(settings.Account, account))
                        RequestPeriodReturn(settings);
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

        public bool ConfigureStockPeriodReturn(DateTime start, DateTime end, string password)
        {
            if (!_session.IsConnected || CurrentAccount is not { } account
                || start.Date > end.Date || password.Length is < 1 or > 8)
                return false;
            var settings = new ReturnSettings(account, start.Date, end.Date, password);
            _returnSettings = settings;
            RequestStockAccountInfo(account.AccountNumber, account);
            RequestPeriodReturn(settings);
            return true;
        }

        private void RequestPeriodReturn(ReturnSettings settings)
        {
            string? sentAccount = null;
            if (!_queries.TryReadResource(ReturnTr, query =>
            {
                if (!ReferenceEquals(_returnSettings, settings) || !ReferenceEquals(CurrentAccount, settings.Account))
                    throw new XingQueryException("expired", "선택한 계좌가 변경되었습니다.");
                var accountNumber = XingAccountAccess.RequireMember(_session, settings.Account.AccountNumber);
                XingTrInput.Set(query, ReturnTr + "InBlock1", ("RecCnt", "1"), ("AcntNo", accountNumber),
                    ("Pwd", settings.Password), ("QrySrtDt", settings.Start.ToString("yyyyMMdd", CultureInfo.InvariantCulture)),
                    ("QryEndDt", settings.End.ToString("yyyyMMdd", CultureInfo.InvariantCulture)), ("TermTp", "1"));
                sentAccount = accountNumber;
                StockPeriodReturnStatus?.Invoke(this, "기간 수익률 조회 중");
            }, result => ReceivePeriodReturn(result, settings, sentAccount), onError: reason =>
            {
                if (!ReferenceEquals(_returnSettings, settings) || !ReferenceEquals(CurrentAccount, settings.Account)) return;
                _loggingService.Log($"{ReturnTr} 요청 실패: {reason}");
                StockPeriodReturnStatus?.Invoke(this, "기간 수익률 조회 실패 · 계좌 정보와 접속 상태를 확인하세요.");
            })) StockPeriodReturnStatus?.Invoke(this, "기간 수익률 조회를 예약하지 못했습니다.");
        }

        private void ReceivePeriodReturn(XingTrResponse result, ReturnSettings settings, string? sentAccount)
        {
            if (!ReferenceEquals(_returnSettings, settings) || !ReferenceEquals(CurrentAccount, settings.Account)
                || sentAccount is null || !XingAccountAccess.Matches(sentAccount, settings.Account.AccountNumber)) return;
            var period = ReadPeriodReturn(result, sentAccount, settings.Start, settings.End);
            if (period is not null) StockPeriodReturnUpdated?.Invoke(this, period);
            else StockPeriodReturnStatus?.Invoke(this, "조회된 기간 수익률이 없습니다.");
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
                    var feed = new XARealService();
                    if (!feed.LoadFromResFile($"Res\\{code}.res"))
                    {
                        _loggingService.Log($"주식 주문 실시간 리소스 로드 실패 ({code})");
                        continue;
                    }
                    feed.AddReceiveRealDataEventHandler(_ =>
                    {
                        var number = feed.GetFieldData("OutBlock", "accno").Trim();
                        if (CurrentAccount is not { } account || number.Length == 0
                            || !string.Equals(number.Replace("-", ""), account.AccountNumber.Trim().Replace("-", ""), StringComparison.Ordinal))
                            return;
                        RecordStockBrokerEvent(feed, code, number.Replace("-", ""));
                        _pendingStockRefresh = account;
                        _stockRefreshTimer.Start();
                    });
                    feed.AdviseRealData();
                    _stockOrderFeeds.Add(feed);
                }
                catch (Exception ex) { _loggingService.Log($"주식 주문 실시간 구독 실패 ({code}): {ex.Message}"); }
            }
        }

        private void RecordStockBrokerEvent(IXARealService feed, string code, string account)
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
                _ = PersistStockBrokerEventAsync(update);
            }
            catch (Exception) { _loggingService.Log($"주식 주문 이벤트를 읽지 못했습니다 ({code})."); }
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
            _returnSettings = null;
            StockSummaryStatus?.Invoke(this, "잔고 조회 · 연결 종료");
            StockPeriodReturnStatus?.Invoke(this, "연결 종료 · 기간 수익률 조회를 다시 설정하세요.");
            foreach (var feed in _stockOrderFeeds)
            {
                try { feed.UnadviseRealData(); }
                catch (Exception ex) { _loggingService.Log($"주식 주문 실시간 해제 실패: {ex.Message}"); }
            }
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

        public void AddAccount(AccountInfo account)
        {
            _dbContext.Accounts.Add(account);
            _dbContext.SaveChanges();
        }

        public List<AccountInfo> GetAccounts()
        {
            return _dbContext.Accounts.AsNoTracking().ToList();
        }

        public void RemoveAllAccount()
        {
            _dbContext.Accounts.RemoveRange(_dbContext.Accounts);
            _dbContext.SaveChanges();
        }

        // 계좌 상세 정보 요청
        public bool RequestStockAccountInfo(string accountNumber) => RequestStockAccountInfo(accountNumber,
            CurrentAccount is { } account && account.AccountNumber == accountNumber ? account : null);

        private bool RequestStockAccountInfo(string accountNumber, AccountInfo? summaryAccount)
        {
            var enqueued = _queries.TryReadResource("CSPAQ12300", query =>
            {
                if (summaryAccount is not null && !ReferenceEquals(CurrentAccount, summaryAccount))
                    throw new XingQueryException("expired", "선택한 계좌가 변경되었습니다.");
                var password = _returnSettings is { } settings && ReferenceEquals(settings.Account, summaryAccount)
                    ? settings.Password : string.Empty;
                var sessionAccount = XingAccountAccess.RequireMember(_session, accountNumber);
                XingTrInput.Set(query, "CSPAQ12300InBlock1", ("RecCnt", "1"), ("AcntNo", sessionAccount), ("Pwd", password));
            }, result => CSPAQ12300ReceiveData(result, accountNumber, summaryAccount),
                onError: reason =>
                {
                    _loggingService.Log($"CSPAQ12300 요청 실패: {reason}");
                    if (summaryAccount is not null && ReferenceEquals(CurrentAccount, summaryAccount) && _session.IsConnected)
                        StockSummaryStatus?.Invoke(this, "잔고 조회 실패 · 접속 및 계좌 확인");
                });
            if (!enqueued && summaryAccount is not null)
                StockSummaryStatus?.Invoke(this, "잔고 조회 예약 실패");
            return enqueued;
        }

        private static bool MatchesAccount(XingTrResponse result, string code, string requested) =>
            XingAccountAccess.Matches(result.GetFieldData(code + "OutBlock1", "AcntNo", 0), requested);

        private void CSPAQ12300ReceiveData(XingTrResponse CSPAQ12300, string accountNumber, AccountInfo? summaryAccount)
        {
            if (summaryAccount is not null && !ReferenceEquals(CurrentAccount, summaryAccount)) return;
            if (!MatchesAccount(CSPAQ12300, "CSPAQ12300", accountNumber))
                throw new XingQueryException("response_error", "잔고 응답의 계좌가 조회 요청과 일치하지 않습니다.");
            if (summaryAccount is not null && ReferenceEquals(CurrentAccount, summaryAccount) && _session.IsConnected)
            {
                var summary = ReadStockSummary(field => CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", field, 0));
                if (summary is not null)
                {
                    StockSummaryUpdated?.Invoke(this, summary);
                }
                else
                {
                    _loggingService.Log("CSPAQ12300 응답에 유효한 잔고 요약 필드가 없습니다.");
                    StockSummaryStatus?.Invoke(this, "잔고 응답에 표시할 값 없음");
                }
            }
            var publishDetail = AccountDetailInfoUpdated;
            if (publishDetail is null) return;
            AccountCSPAQ12300OutBlock2 accountDetailInfo = new AccountCSPAQ12300OutBlock2
            {
                RecCnt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "RecCnt", 0)),
                BrnNm = CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "BrnNm", 0),
                AcntNm = CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "AcntNm", 0),
                MnyOrdAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "MnyOrdAbleAmt", 0)),
                MnyoutAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "MnyoutAbleAmt", 0)),
                SeOrdAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "SeOrdAbleAmt", 0)),
                KdqOrdAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "KdqOrdAbleAmt", 0)),
                HtsOrdAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "HtsOrdAbleAmt", 0)),
                MgnRat100pctOrdAbleAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "MgnRat100pctOrdAbleAmt", 0)),
                BalEvalAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "BalEvalAmt", 0)),
                PchsAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PchsAmt", 0)),
                RcvblAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "RcvblAmt", 0)),
                PnlRat = double.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PnlRat", 0)),
                InvstOrgAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "InvstOrgAmt", 0)),
                InvstPlAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "InvstPlAmt", 0)),
                CrdtPldgOrdAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdtPldgOrdAmt", 0)),
                Dps = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "Dps", 0)),
                D1Dps = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D1Dps", 0)),
                D2Dps = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D2Dps", 0)),
                OrdDt = CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "OrdDt", 0),
                MnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "MnyMgn", 0)),
                SubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "SubstMgn", 0)),
                SubstAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "SubstAmt", 0)),
                PrdayBuyExecAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayBuyExecAmt", 0)),
                PrdaySellExecAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdaySellExecAmt", 0)),
                CrdayBuyExecAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayBuyExecAmt", 0)),
                CrdaySellExecAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdaySellExecAmt", 0)),
                EvalPnlSum = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "EvalPnlSum", 0)),
                DpsastTotamt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "DpsastTotamt", 0)),
                Evrprc = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "Evrprc", 0)),
                RuseAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "RuseAmt", 0)),
                EtclndAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "EtclndAmt", 0)),
                PrcAdjstAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrcAdjstAmt", 0)),
                D1CmsnAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D1CmsnAmt", 0)),
                D2CmsnAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D2CmsnAmt", 0)),
                D1EvrTax = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D1EvrTax", 0)),
                D2EvrTax = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D2EvrTax", 0)),
                D1SettPrergAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D1SettPrergAmt", 0)),
                D2SettPrergAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "D2SettPrergAmt", 0)),
                PrdayKseMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKseMnyMgn", 0)),
                PrdayKseSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKseSubstMgn", 0)),
                PrdayKseCrdtMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKseCrdtMnyMgn", 0)),
                PrdayKseCrdtSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKseCrdtSubstMgn", 0)),
                CrdayKseMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKseMnyMgn", 0)),
                CrdayKseSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKseSubstMgn", 0)),
                CrdayKseCrdtMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKseCrdtMnyMgn", 0)),
                CrdayKseCrdtSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKseCrdtSubstMgn", 0)),
                PrdayKdqMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKdqMnyMgn", 0)),
                PrdayKdqSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKdqSubstMgn", 0)),
                PrdayKdqCrdtMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKdqCrdtMnyMgn", 0)),
                PrdayKdqCrdtSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayKdqCrdtSubstMgn", 0)),
                CrdayKdqMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKdqMnyMgn", 0)),
                CrdayKdqSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKdqSubstMgn", 0)),
                CrdayKdqCrdtMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKdqCrdtMnyMgn", 0)),
                CrdayKdqCrdtSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayKdqCrdtSubstMgn", 0)),
                PrdayFrbrdMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayFrbrdMnyMgn", 0)),
                PrdayFrbrdSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayFrbrdSubstMgn", 0)),
                CrdayFrbrdMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayFrbrdMnyMgn", 0)),
                CrdayFrbrdSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayFrbrdSubstMgn", 0)),
                PrdayCrbmkMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayCrbmkMnyMgn", 0)),
                PrdayCrbmkSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "PrdayCrbmkSubstMgn", 0)),
                CrdayCrbmkMnyMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayCrbmkMnyMgn", 0)),
                CrdayCrbmkSubstMgn = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "CrdayCrbmkSubstMgn", 0)),
                DpspdgQty = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "DpspdgQty", 0)),
                BuyAdjstAmtD2 = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "BuyAdjstAmtD2", 0)),
                SellAdjstAmtD2 = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "SellAdjstAmtD2", 0)),
                RepayRqrdAmtD1 = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "RepayRqrdAmtD1", 0)),
                RepayRqrdAmtD2 = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "RepayRqrdAmtD2", 0)),
                LoanAmt = long.Parse(CSPAQ12300.GetFieldData("CSPAQ12300OutBlock2", "LoanAmt", 0))
            };

            publishDetail(this, accountDetailInfo);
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

        // 한국 선물/옵션 계좌 상세 정보 요청 (예시, 실제 TR과 필드명은 다를 수 있음)
        public bool RequestKoreaFutureAccountInfo(string accountNumber)
        {
            return true;
        }

        // 해외 선물/옵션 계좌 상세 정보 요청 (예시, 실제 TR과 필드명은 다를 수 있음)
        public bool RequestOverseasFutureAccountInfo(string accountNumber)
        {
            return true;
        }
    }

    public sealed record StockPeriodReturn(DateTime Start, DateTime End, decimal Rate, long Profit);
    public sealed record StockAccountSummary(long? Deposit, long? BalanceValue, decimal? ProfitRate, long? Investment, long? Profit);
}
