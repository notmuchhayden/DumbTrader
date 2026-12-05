using DumbTrader.Services;
using DumbTrader.Core;
using DumbTrader.Models;
using System;
using System.Windows;
using System.Windows.Input;

namespace DumbTrader.ViewModels
{
    public class LoginViewModel : ViewModelBase
    {
        private readonly IXASessionService _sessionService;
        private readonly LoginService _loginService;
        private readonly AccountQuerySession _accountQueries;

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
                SavePassword = !string.IsNullOrEmpty(saved.EncryptedPasswordBase64);
            }

            LoginCommand = new RelayCommand(ExecuteLogin, CanExecuteLogin);
        }

        private bool CanExecuteLogin(object? parameter)
        {
            return !_isLoggingIn && !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
        }

        private void ExecuteLogin(object? parameter)
        {
            _accountQueries.Clear();
            if (!_sessionService.Connect("demo.ebestsec.co.kr", 20001))
            {
                int err = _session_service_GetLastErrorFallback();
                MessageBox.Show($"서버 연결 실패: {_sessionService.GetErrorMessage(err)}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            var username = Username;
            var password = Password;
            _loginWindow = parameter as Window;
            SetLoggingIn(true);
            if (_accountQueries.Login(username, password))
            {
                if (SavePassword)
                {
                    var login = new LoginModel
                    {
                        Id = username,
                        Password = password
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
