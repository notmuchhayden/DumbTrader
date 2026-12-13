using DumbTrader.Services;
using DumbTrader.Core;
using DumbTrader.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace DumbTrader.ViewModels
{
    public sealed record XingServerOption(string Id, string DisplayName, string Host, int Port, bool RequiresCertificate);

    public class LoginViewModel : ViewModelBase
    {
        internal static readonly XingServerOption DemoServer = new("demo", "모의투자 (demo.ebestsec.co.kr)", "demo.ebestsec.co.kr", 20001, false);
        internal static readonly XingServerOption LiveServer = new("live", "실서버 (hts.ebestsec.co.kr)", "hts.ebestsec.co.kr", 20001, true);

        private readonly IXASessionService _sessionService;
        private readonly LoginService _loginService;
        private readonly AccountQuerySession _accountQueries;

        public IReadOnlyList<XingServerOption> Servers { get; } = [DemoServer, LiveServer];

        private XingServerOption _selectedServer = DemoServer;
        public XingServerOption SelectedServer
        {
            get => _selectedServer;
            set
            {
                if (value is null || Equals(_selectedServer, value)) return;
                SetProperty(ref _selectedServer, value);
                OnPropertyChanged(nameof(RequiresCertificate));
                (LoginCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        public bool RequiresCertificate => SelectedServer.RequiresCertificate;

        private string _username = string.Empty;
        public string Username
        {
            get => _username;
            set
            {
                SetProperty(ref _username, value);
                (LoginCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        private string _password = string.Empty;
        public string Password
        {
            get => _password;
            set
            {
                SetProperty(ref _password, value);
                (LoginCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        private string _certPassword = string.Empty;
        public string CertPassword
        {
            get => _certPassword;
            set
            {
                SetProperty(ref _certPassword, value);
                (LoginCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }

        private bool _savePassword;
        public bool SavePassword
        {
            get => _savePassword;
            set => SetProperty(ref _savePassword, value);
        }

        public ICommand LoginCommand { get; }

        private Window? _loginWindow = null;
        private bool _isLoggingIn;

        internal LoginViewModel(IXASessionService sessionService, LoginService loginService, AccountQuerySession accountQueries)
        {
            _sessionService = sessionService;
            _sessionService.AddLoginEventHandler(LoginResultHandler);
            _sessionService.AddDisconnectEventHandler(LoginDisconnected);
            _loginService = loginService ?? throw new ArgumentNullException(nameof(loginService));
            _accountQueries = accountQueries;

            // try to load saved login
            var saved = _loginService.LoadLogin();
            if (saved != null)
            {
                Username = saved.Id;
                Password = saved.Password ?? string.Empty;
                CertPassword = saved.CertPassword ?? string.Empty;
                SelectedServer = Servers.FirstOrDefault(s => string.Equals(s.Id, saved.Server, StringComparison.OrdinalIgnoreCase))
                    ?? DemoServer;
                SavePassword = !string.IsNullOrEmpty(saved.EncryptedPasswordBase64);
            }

            LoginCommand = new RelayCommand(ExecuteLogin, CanExecuteLogin);
        }

        private bool CanExecuteLogin(object? parameter)
        {
            return !_isLoggingIn
                && !string.IsNullOrWhiteSpace(Username)
                && !string.IsNullOrWhiteSpace(Password)
                && (!RequiresCertificate || !string.IsNullOrWhiteSpace(CertPassword));
        }

        private void ExecuteLogin(object? parameter)
        {
            _accountQueries.Clear();
            var server = SelectedServer;
            if (!_sessionService.Connect(server.Host, server.Port))
            {
                int err = _session_service_GetLastErrorFallback();
                MessageBox.Show($"서버 연결 실패: {_sessionService.GetErrorMessage(err)}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var username = Username;
            var password = Password;
            var certPassword = server.RequiresCertificate ? CertPassword : string.Empty;
            _loginWindow = parameter as Window;
            SetLoggingIn(true);
            if (_accountQueries.Login(server.Id, username, password, certPassword))
            {
                if (SavePassword)
                {
                    var login = new LoginModel
                    {
                        Id = username,
                        Password = password,
                        CertPassword = server.RequiresCertificate ? certPassword : null,
                        Server = server.Id
                    };
                    _loginService.SaveLogin(login);
                }
                else
                {
                    _loginService.DeleteLogin();
                }
            }
            else
            {
                _loginWindow = null;
                SetLoggingIn(false);
                int err = _sessionService.GetLastError();
                MessageBox.Show($"로그인 실패: {_sessionService.GetErrorMessage(err)}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // 로그인 결과 핸들러
        private void LoginResultHandler(string code, string msg)
        {
            var window = _loginWindow;
            _loginWindow = null;
            SetLoggingIn(false);
            if (code == "0000") // code 0000은 성공을 의미
            {
                _sessionService.RemoveLoginEventHandler(LoginResultHandler);
                _sessionService.RemoveDisconnectEventHandler(LoginDisconnected);
                Password = string.Empty;
                CertPassword = string.Empty;
                if (window is not null) window.DialogResult = true;
            }
            else
            {
                MessageBox.Show($"로그인 실패: {msg}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void LoginDisconnected()
        {
            _loginWindow = null;
            SetLoggingIn(false);
        }

        private void SetLoggingIn(bool value)
        {
            _isLoggingIn = value;
            (LoginCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }

        private int _session_service_GetLastErrorFallback()
        {
            try
            {
                return _sessionService.GetLastError();
            }
            catch
            {
                return -1;
            }
        }
    }
}
