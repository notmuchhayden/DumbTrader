using System;
using System.Threading;
using System.Threading.Tasks;
using DumbTrader.Core;
using DumbTrader.Services;

namespace DumbTrader.ViewModels
{
    public class SplashViewModel : ViewModelBase
    {
        private readonly IXASessionService? _sessionService;
        private readonly StockDataService? _stockDataService;
        private readonly OFutureDataService? _oFutureDataService;
        private readonly AccountService? _accountService;
        private readonly LoggingService? _loggingService;

        private string _statusMessage = "데이터를 불러오는 중입니다...";
        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public event Action? InitializationComplete;

        public SplashViewModel()
        {
        }

        public SplashViewModel(
            IXASessionService sessionService,
            StockDataService stockDataService,
            OFutureDataService oFutureDataService,
            AccountService accountService,
            LoggingService loggingService)
        {
            _sessionService = sessionService;
            _stockDataService = stockDataService;
            _oFutureDataService = oFutureDataService;
            _accountService = accountService;
            _loggingService = loggingService;
        }

        public async Task InitializeAsync()
        {
            var minDisplayTask = Task.Delay(700);

            if (_sessionService?.IsConnected == true)
            {
                try
                {
                    StatusMessage = "계좌 목록을 확인하는 중입니다...";
                    if (_accountService is not null && _accountService.GetAccounts().Count == 0)
                        _accountService.RefreshAccounts();
                }
                catch (Exception ex)
                {
                    _loggingService?.Log($"스플래시 계좌 목록 조회 건너뜀: {ex.Message}");
                }

                if (_stockDataService is not null)
                {
                    StatusMessage = "국내주식 전체 종목 마스터 동기화 중...";
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        var count = await _stockDataService.SyncStockMasterAsync(force: false, cts.Token);
                        _loggingService?.Log($"국내주식 종목 마스터 준비 완료 ({count}종목)");
                    }
                    catch (Exception ex)
                    {
                        _loggingService?.Log($"국내주식 종목 마스터 초기 동기화 지연 (장중 탐색 시 재시도): {ex.Message}");
                    }
                }

                if (_oFutureDataService is not null)
                {
                    StatusMessage = "해외선물 전체 계약 마스터 동기화 중...";
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        var count = await _oFutureDataService.SyncContractMasterAsync(force: false, cts.Token);
                        _loggingService?.Log($"해외선물 계약 마스터 준비 완료 ({count}계약)");
                    }
                    catch (Exception ex)
                    {
                        _loggingService?.Log($"해외선물 계약 마스터 초기 동기화 지연 (장중 탐색 시 재시도): {ex.Message}");
                    }
                }

                StatusMessage = "초기화 완료";
            }

            await minDisplayTask;
            InitializationComplete?.Invoke();
        }
    }
}
