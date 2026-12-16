using System.Globalization;
using System.Text.RegularExpressions;
using DumbTrader.Models;

namespace DumbTrader.Services
{
    /// <summary>해외선물 신규/정정/취소 주문 (CIDBT00100/00900/01000).</summary>
    public sealed class OFutureOrderService
    {
        private const string NewOrderTrCode = "CIDBT00100";
        private const string ModifyOrderTrCode = "CIDBT00900";
        private const string CancelOrderTrCode = "CIDBT01000";

        private readonly IXASessionService _sessionService;
        private readonly LoggingService _loggingService;
        private readonly XingTrQuerySchedulerService _queryScheduler;
        private IXAQueryService _newOrderQuery;
        private IXAQueryService _modifyOrderQuery;
        private IXAQueryService _cancelOrderQuery;
        private readonly SemaphoreSlim _orderGate = new(1, 1);
        private readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(10);
        private readonly Func<IXAQueryService> _createQuery;
        private sealed class Pending(IXAQueryService query, OFutureOrderRequest request)
        {
            internal IXAQueryService Query { get; } = query;
            internal TaskCompletionSource<OFutureOrderResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal string? BrokerMessage;
            internal string Clean(string message) => SafeMessage(message, request.AccountNumber, request.Password);
        }
        private volatile Pending? _pending;

        internal static string SafeMessage(string message, string account, string? password = null)
        {
            if (!string.IsNullOrEmpty(account)) message = message.Replace(account, "***", StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(password)) message = message.Replace(password, "***", StringComparison.Ordinal);
            message = Regex.Replace(message, @"(?:[0-9][ -]?){7,}", "***");
            message = Regex.Replace(message, @"\s+", " ").Trim();
            return message.Length > 180 ? message[..180] + "…" : message;
        }

        public OFutureOrderService(IXASessionService sessionService, LoggingService loggingService, XingTrQuerySchedulerService queryScheduler)
            : this(sessionService, loggingService, queryScheduler, XingBridge.Query) { }

        internal OFutureOrderService(IXASessionService sessionService, LoggingService loggingService,
            XingTrQuerySchedulerService queryScheduler, Func<IXAQueryService> createQuery)
        {
            _createQuery = createQuery;
            _sessionService = sessionService;
            _loggingService = loggingService;
            _queryScheduler = queryScheduler;
            _newOrderQuery = CreateQuery(NewOrderTrCode, ReceiveNewOrderData);
            _modifyOrderQuery = CreateQuery(ModifyOrderTrCode, ReceiveModifyOrderData);
            _cancelOrderQuery = CreateQuery(CancelOrderTrCode, ReceiveCancelOrderData);
        }

        public Task<OFutureOrderResult> PlaceOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            ExecuteAsync(NewOrderTrCode, request, cancellationToken);

        internal Task<OFutureOrderResult> PlaceGuardedOrderAsync(OFutureOrderRequest request,
            Func<bool> stillValid, Action beforeSubmit, CancellationToken token) =>
            ExecuteAsync(NewOrderTrCode, request, token, stillValid, beforeSubmit);

        public Task<OFutureOrderResult> ModifyOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            ExecuteAsync(ModifyOrderTrCode, request, cancellationToken);

        internal Task<OFutureOrderResult> ModifyCoreAsync(OFutureOrderRequest request, Func<bool>? stillValid,
            Action? beforeSubmit, CancellationToken cancellationToken) =>
            ExecuteAsync(ModifyOrderTrCode, request, cancellationToken, stillValid, beforeSubmit);

        public Task<OFutureOrderResult> CancelOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            ExecuteAsync(CancelOrderTrCode, request, cancellationToken);

        internal Task<OFutureOrderResult> CancelCoreAsync(OFutureOrderRequest request,
            Func<bool>? stillValid, Action? beforeSubmit, CancellationToken cancellationToken) =>
            ExecuteAsync(CancelOrderTrCode, request, cancellationToken, stillValid, beforeSubmit);

        private static void PrepareOrderInput(IXAQueryService query, string trCode, OFutureOrderRequest request)
        {
            // DevCenter / LS OpenAPI: SPACE is a literal blank, even when contract
            // metadata is available. XAQuery still requires the account and password.
            const string space = " ";
            var (branch, operation) = trCode switch
            {
                NewOrderTrCode => ("BrnCode", "1"),
                ModifyOrderTrCode => ("RegBrnNo", "2"),
                CancelOrderTrCode => ("BrnNo", "3"),
                _ => throw new ArgumentOutOfRangeException(nameof(trCode))
            };
            var block = trCode + "InBlock1";
            void Set(string field, string value) => query.SetFieldData(block, field, 0, value);

            query.ClearBlockdata(block);
            Set("RecCnt", "1");
            Set("OrdDt", request.OrderDate);
            Set(branch, space);
            Set("AcntNo", request.AccountNumber);
            Set("Pwd", request.Password);
            Set("IsuCodeVal", request.Symbol);
            if (trCode != NewOrderTrCode)
                Set("OvrsFutsOrgOrdNo", request.OriginalOrderNumber.PadLeft(10, '0'));
            Set("FutsOrdTpCode", operation);
            Set("ExchCode", space);
            if (trCode == CancelOrderTrCode)
            {
                Set("PrdtTpCode", space);
                return;
            }

            var modify = trCode == ModifyOrderTrCode;
            Set("BnsTpCode", request.BuySellCode);
            Set(modify ? "FutsOrdPtnCode" : "AbrdFutsOrdPtnCode", request.OrderPatternCode);
            Set(modify ? "CrcyCodeVal" : "CrcyCode", space);
            Set("OvrsDrvtOrdPrc", Format(request.Price));
            Set("CndiOrdPrc", Format(request.ConditionPrice));
            Set("OrdQty", Format(request.Quantity));
            Set(modify ? "OvrsDrvtPrdtCode" : "PrdtCode", space);
            Set("DueYymm", space);
        }

        private async Task<OFutureOrderResult> ExecuteAsync(string trCode, OFutureOrderRequest request,
            CancellationToken cancellationToken, Func<bool>? stillValid = null, Action? beforeSubmit = null)
        {
            var validation = ValidateOrderRequest(request, trCode);
            if (validation is not null) return validation;

            await _orderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var query = GetQuery(trCode);
                if (!_sessionService.IsConnected) return new(false, "Xing 세션에 연결되어 있지 않습니다.");

                var pending = new Pending(query, request);
                var requestSent = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.ThrowIfCancellationRequested();
                if (!_queryScheduler.Enqueue(trCode, query, send: null, prepareAndSend: markSent =>
                {
                    try
                    {
                        _pending = pending;
                        PrepareOrderInput(query, trCode, request);
                        if (stillValid?.Invoke() == false)
                        {
                            requestSent.TrySetCanceled();
                            return -1;
                        }
                        beforeSubmit?.Invoke();
                        markSent();
                        var requestResult = query.Request(false);
                        requestSent.TrySetResult(requestResult);
                        return requestResult;
                    }
                    catch (Exception ex)
                    {
                        var failure = new InvalidOperationException($"해외선물 주문 준비 또는 전송 실패 ({ex.GetType().Name})");
                        requestSent.TrySetException(failure);
                        throw failure;
                    }
                }, resetQuery: () => ReplaceQuery(trCode, query),
                    onRejected: reason =>
                    {
                        var detail = pending.Clean(reason);
                        requestSent.TrySetException(new InvalidOperationException(detail));
                        pending.Result.TrySetResult(new(false, detail));
                        _loggingService.Log($"{trCode} · {detail}");
                    },
                    cancellationToken: cancellationToken, responseTimeout: _requestTimeout, priority: XingRequestPriority.Order))
                    return new OFutureOrderResult(false, "주문 요청을 공통 큐에 넣지 못했습니다.");

                int result;
                try { result = await requestSent.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return new(false, cancellationToken.IsCancellationRequested ? "주문 처리 취소" : "전송 직전 주문 조건 변경");
                }
                catch (Exception ex)
                {
                    return new(false, pending.Clean(ex.Message));
                }
                if (result < 0)
                {
                    var detail = $"Xing Request 거절 ({result})";
                    try { detail += " " + pending.Clean(query.GetErrorMessage(result)); }
                    catch { /* Preserve the numeric rejection even if the session closed. */ }
                    return new(false, detail.Trim());
                }

                try
                {
                    return await pending.Result.Task.WaitAsync(_requestTimeout, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    _loggingService.Log($"{trCode} response timeout.");
                    return new OFutureOrderResult(false, "해외선물 주문 응답 시간이 초과되었습니다.");
                }
            }
            finally
            {
                _pending = null;
                _orderGate.Release();
            }
        }

        private static OFutureOrderResult? ValidateOrderRequest(OFutureOrderRequest request, string trCode)
        {
            if (request is null) return new(false, "주문 정보가 없습니다.");
            if (string.IsNullOrWhiteSpace(request.AccountNumber)) return new(false, "계좌번호 누락");
            if (string.IsNullOrWhiteSpace(request.Password)) return new(false, "계좌 비밀번호 누락");
            if (string.IsNullOrWhiteSpace(request.Symbol)) return new(false, "계약코드 누락");
            if (!DateOnly.TryParseExact(request.OrderDate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return new(false, "주문일자 형식 오류");
            if (trCode != NewOrderTrCode &&
                (request.OriginalOrderNumber is not { Length: > 0 and <= 10 } ||
                 !long.TryParse(request.OriginalOrderNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0))
                return new(false, "원주문번호 누락 또는 형식 오류");
            if (trCode == CancelOrderTrCode) return null;
            if (request.BuySellCode is not ("1" or "2")) return new(false, "매수/매도 코드 오류");
            if (request.OrderPatternCode != "2" && !(trCode == NewOrderTrCode && request.OrderPatternCode == "1"))
                return new(false, "지원하지 않는 주문유형 코드입니다.");
            if (request.Quantity <= 0) return new(false, "주문 수량은 0보다 커야 합니다.");
            if (!double.IsFinite(request.Price) || !double.IsFinite(request.ConditionPrice))
                return new(false, "주문 가격이 올바르지 않습니다.");
            return null;
        }

        private IXAQueryService CreateQuery(string trCode, XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler callback)
        {
            // XAQuery can leave ResFileName empty after a successful LoadFromResFile.
            var path = XingTrResource.ResourcePath(trCode);
            var query = _createQuery();
            if (!query.LoadFromResFile(path))
                throw new InvalidOperationException($"해외선물 주문 TR 리소스 로드 실패: {path}");
            query.AddReceiveDataEventHandler(trCode =>
            {
                if (!ReferenceEquals(GetQuery(trCode), query)) return;
                try { callback(trCode); }
                finally { _queryScheduler.Complete(trCode, query); }
            });
            query.AddReceiveMessageEventHandler((bool isSystemError, string messageCode, string message) =>
            {
                if (!ReferenceEquals(GetQuery(trCode), query) || _pending is not { } pending ||
                    !ReferenceEquals(pending.Query, query)) return;
                var detail = $"Xing 응답 {pending.Clean(messageCode)} · {pending.Clean(message)}";
                pending.BrokerMessage = detail;
                if (isSystemError || messageCode.StartsWith("-", StringComparison.Ordinal))
                    _queryScheduler.Fail(trCode, query, detail);
            });
            return query;
        }

        private IXAQueryService GetQuery(string trCode) => trCode switch
        {
            NewOrderTrCode => _newOrderQuery,
            ModifyOrderTrCode => _modifyOrderQuery,
            _ => _cancelOrderQuery
        };

        private void ReplaceQuery(string trCode, IXAQueryService expectedQuery)
        {
            if (!ReferenceEquals(GetQuery(trCode), expectedQuery)) return;
            var callback = trCode switch
            {
                NewOrderTrCode => (XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler)ReceiveNewOrderData,
                ModifyOrderTrCode => ReceiveModifyOrderData,
                _ => ReceiveCancelOrderData
            };
            var replacement = CreateQuery(trCode, callback);
            switch (trCode)
            {
                case NewOrderTrCode: _newOrderQuery = replacement; break;
                case ModifyOrderTrCode: _modifyOrderQuery = replacement; break;
                default: _cancelOrderQuery = replacement; break;
            }
            if (expectedQuery is IDisposable disposable) disposable.Dispose();
        }

        private void ReceiveNewOrderData(string trCode) => CompleteIfMatching(trCode, NewOrderTrCode);
        private void ReceiveModifyOrderData(string trCode) => CompleteIfMatching(trCode, ModifyOrderTrCode);
        private void ReceiveCancelOrderData(string trCode) => CompleteIfMatching(trCode, CancelOrderTrCode);

        private void CompleteIfMatching(string receivedTrCode, string expectedTrCode)
        {
            if (!string.Equals(receivedTrCode, expectedTrCode, StringComparison.OrdinalIgnoreCase)) return;
            var query = expectedTrCode switch
            {
                NewOrderTrCode => _newOrderQuery,
                ModifyOrderTrCode => _modifyOrderQuery,
                _ => _cancelOrderQuery
            };
            if (_pending is not { } pending || !ReferenceEquals(pending.Query, query)) return;
            var orderNumber = query.GetFieldData(expectedTrCode + "OutBlock2", "OvrsFutsOrdNo", 0).Trim();
            var result = long.TryParse(orderNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;
            var innerMessage = expectedTrCode == NewOrderTrCode
                ? string.Empty
                : query.GetFieldData(expectedTrCode + "OutBlock2", "InnerMsgCnts", 0).Trim();
            var message = result
                ? $"해외선물 주문 접수: {orderNumber}"
                : "유효한 주문번호 미수신" +
                  (pending.BrokerMessage is { } reason ? $" · {reason}" : "") +
                  (innerMessage.Length == 0 ? "" : $" · {pending.Clean(innerMessage)}");
            _loggingService.Log($"{expectedTrCode} · {message}");
            pending.Result.TrySetResult(new(result, message, result ? orderNumber : ""));
        }

        private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
        private static string Format(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);
    }
}
