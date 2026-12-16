using System.Globalization;
using System.IO;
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
            _newOrderQuery = CreateQuery("Res\\CIDBT00100.res", ReceiveNewOrderData);
            _modifyOrderQuery = CreateQuery("Res\\CIDBT00900.res", ReceiveModifyOrderData);
            _cancelOrderQuery = CreateQuery("Res\\CIDBT01000.res", ReceiveCancelOrderData);
        }

        public Task<OFutureOrderResult> PlaceOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            PlaceCoreAsync(request, null, null, cancellationToken);

        internal Task<OFutureOrderResult> PlaceGuardedOrderAsync(OFutureOrderRequest request,
            Func<bool> stillValid, Action beforeSubmit, CancellationToken token) =>
            PlaceCoreAsync(request, stillValid, beforeSubmit, token);

        private Task<OFutureOrderResult> PlaceCoreAsync(OFutureOrderRequest request,
            Func<bool>? stillValid, Action? beforeSubmit, CancellationToken cancellationToken)
        {
            var validation = ValidateOrderRequest(request, requireSide: true, requireOrderPattern: true, requireOriginalOrder: false, requireProductType: false, requireQuantity: true);
            if (validation is not null) return Task.FromResult(validation);
            return ExecuteAsync(NewOrderTrCode, _newOrderQuery, request, () =>
            {
                Set(_newOrderQuery, "CIDBT00100InBlock1", "RecCnt", "1");
                Set(_newOrderQuery, "CIDBT00100InBlock1", "OrdDt", request.OrderDate);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "BrnCode", request.BranchCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "AcntNo", request.AccountNumber);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "Pwd", request.Password);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "IsuCodeVal", request.Symbol);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "FutsOrdTpCode", request.OrderTypeCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "BnsTpCode", request.BuySellCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "AbrdFutsOrdPtnCode", request.OrderPatternCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "CrcyCode", request.CurrencyCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "OvrsDrvtOrdPrc", Format(request.Price));
                Set(_newOrderQuery, "CIDBT00100InBlock1", "CndiOrdPrc", Format(request.ConditionPrice));
                Set(_newOrderQuery, "CIDBT00100InBlock1", "OrdQty", Format(request.Quantity));
                Set(_newOrderQuery, "CIDBT00100InBlock1", "PrdtCode", request.ProductCode);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "DueYymm", request.MaturityYearMonth);
                Set(_newOrderQuery, "CIDBT00100InBlock1", "ExchCode", request.ExchangeCode);
            }, cancellationToken, stillValid, beforeSubmit);
        }

        public Task<OFutureOrderResult> ModifyOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            ModifyCoreAsync(request, null, null, cancellationToken);

        internal Task<OFutureOrderResult> ModifyCoreAsync(OFutureOrderRequest request, Func<bool>? stillValid,
            Action? beforeSubmit, CancellationToken cancellationToken)
        {
            var validation = ValidateOrderRequest(request, requireSide: true, requireOrderPattern: true, requireOriginalOrder: true, requireProductType: false, requireQuantity: true);
            if (validation is not null) return Task.FromResult(validation);
            return ExecuteAsync(ModifyOrderTrCode, _modifyOrderQuery, request, () =>
            {
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "RecCnt", "1");
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "OrdDt", request.OrderDate);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "RegBrnNo", request.BranchCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "AcntNo", request.AccountNumber);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "Pwd", request.Password);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "OvrsFutsOrgOrdNo", request.OriginalOrderNumber);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "IsuCodeVal", request.Symbol);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "FutsOrdTpCode", request.OrderTypeCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "BnsTpCode", request.BuySellCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "FutsOrdPtnCode", request.OrderPatternCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "CrcyCodeVal", request.CurrencyCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "OvrsDrvtOrdPrc", Format(request.Price));
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "CndiOrdPrc", Format(request.ConditionPrice));
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "OrdQty", Format(request.Quantity));
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "OvrsDrvtPrdtCode", request.ProductCode);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "DueYymm", request.MaturityYearMonth);
                Set(_modifyOrderQuery, "CIDBT00900InBlock1", "ExchCode", request.ExchangeCode);
            }, cancellationToken, stillValid, beforeSubmit);
        }

        public Task<OFutureOrderResult> CancelOrderAsync(OFutureOrderRequest request, CancellationToken cancellationToken = default) =>
            CancelCoreAsync(request, null, null, cancellationToken);

        internal Task<OFutureOrderResult> CancelCoreAsync(OFutureOrderRequest request,
            Func<bool>? stillValid, Action? beforeSubmit, CancellationToken cancellationToken)
        {
            var validation = ValidateOrderRequest(request, requireSide: false, requireOrderPattern: false, requireOriginalOrder: true, requireProductType: true, requireQuantity: false);
            if (validation is not null) return Task.FromResult(validation);
            return ExecuteAsync(CancelOrderTrCode, _cancelOrderQuery, request, () =>
            {
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "RecCnt", "1");
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "OrdDt", request.OrderDate);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "BrnNo", request.BranchCode);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "AcntNo", request.AccountNumber);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "Pwd", request.Password);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "IsuCodeVal", request.Symbol);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "OvrsFutsOrgOrdNo", request.OriginalOrderNumber);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "FutsOrdTpCode", request.OrderTypeCode);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "PrdtTpCode", request.ProductTypeCode);
                Set(_cancelOrderQuery, "CIDBT01000InBlock1", "ExchCode", request.ExchangeCode);
            }, cancellationToken, stillValid, beforeSubmit);
        }

        private async Task<OFutureOrderResult> ExecuteAsync(string trCode, IXAQueryService query, OFutureOrderRequest request, Action populate,
            CancellationToken cancellationToken, Func<bool>? stillValid = null, Action? beforeSubmit = null)
        {
            var validation = Validate(trCode, query);
            if (validation is not null) return validation;

            await _orderGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                query = GetQuery(trCode);
                validation = Validate(trCode, query);
                if (validation is not null) return validation;
                var blockName = trCode + "InBlock1";

                var pending = new Pending(query, request);
                var requestSent = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationToken.ThrowIfCancellationRequested();
                if (!_queryScheduler.Enqueue(trCode, query, send: null, prepareAndSend: markSent =>
                {
                    try
                    {
                        _pending = pending;
                        query.ClearBlockdata(blockName);
                        populate();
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

        private OFutureOrderResult? Validate(string trCode, IXAQueryService query)
        {
            if (!_sessionService.IsConnected) return new OFutureOrderResult(false, "Xing 세션에 연결되어 있지 않습니다.");
            if (string.IsNullOrWhiteSpace(query.ResFileName)) return new OFutureOrderResult(false, $"{trCode} TR 리소스가 로드되지 않았습니다.");
            return null;
        }

        private static OFutureOrderResult? ValidateOrderRequest(
            OFutureOrderRequest request,
            bool requireSide,
            bool requireOrderPattern,
            bool requireOriginalOrder,
            bool requireProductType,
            bool requireQuantity)
        {
            if (request is null) return new OFutureOrderResult(false, "주문 정보가 없습니다.");
            if (string.IsNullOrWhiteSpace(request.BranchCode))
                return new(false, "지점코드 미확인 · Xing 로그인 처리점 번호를 확인할 수 없습니다.");
            if (request.BranchCode.Length > (requireOriginalOrder ? 3 : 7) || !request.BranchCode.All(char.IsAsciiLetterOrDigit))
                return new(false, "지점코드 형식 또는 길이 오류");
            if (string.IsNullOrWhiteSpace(request.AccountNumber)) return new(false, "계좌번호 누락");
            if (string.IsNullOrWhiteSpace(request.Password)) return new(false, "계좌 비밀번호 누락");
            if (string.IsNullOrWhiteSpace(request.Symbol) || string.IsNullOrWhiteSpace(request.OrderTypeCode) || string.IsNullOrWhiteSpace(request.ExchangeCode))
                return new OFutureOrderResult(false, "계약코드, 주문구분코드, 거래소코드는 필수입니다.");
            if (requireSide && (string.IsNullOrWhiteSpace(request.BuySellCode) || string.IsNullOrWhiteSpace(request.CurrencyCode)))
                return new OFutureOrderResult(false, "매수/매도 코드와 통화코드는 필수입니다.");
            if (requireOrderPattern && string.IsNullOrWhiteSpace(request.OrderPatternCode))
                return new OFutureOrderResult(false, "주문유형 코드는 필수입니다.");
            if (requireOriginalOrder && string.IsNullOrWhiteSpace(request.OriginalOrderNumber))
                return new OFutureOrderResult(false, "원주문번호는 필수입니다.");
            if (requireProductType && string.IsNullOrWhiteSpace(request.ProductTypeCode))
                return new OFutureOrderResult(false, "상품유형 코드는 필수입니다.");
            if (requireSide && (string.IsNullOrWhiteSpace(request.ProductCode) || string.IsNullOrWhiteSpace(request.MaturityYearMonth)))
                return new OFutureOrderResult(false, "상품코드와 만기월은 필수입니다.");
            if (requireQuantity && request.Quantity <= 0)
                return new OFutureOrderResult(false, "주문 수량은 0보다 커야 합니다.");
            if (!double.IsFinite(request.Price) || !double.IsFinite(request.ConditionPrice))
                return new OFutureOrderResult(false, "주문 가격이 올바르지 않습니다.");
            return null;
        }

        private IXAQueryService CreateQuery(string path, XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler callback)
        {
            var trCode = Path.GetFileNameWithoutExtension(path);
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
            var path = trCode switch
            {
                NewOrderTrCode => "Res\\CIDBT00100.res",
                ModifyOrderTrCode => "Res\\CIDBT00900.res",
                _ => "Res\\CIDBT01000.res"
            };
            var callback = trCode switch
            {
                NewOrderTrCode => (XA_DATASETLib._IXAQueryEvents_ReceiveDataEventHandler)ReceiveNewOrderData,
                ModifyOrderTrCode => ReceiveModifyOrderData,
                _ => ReceiveCancelOrderData
            };
            var replacement = CreateQuery(path, callback);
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

        private static void Set(IXAQueryService query, string block, string field, string value)
            => query.SetFieldData(block, field, 0, value ?? string.Empty);
        private static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
        private static string Format(double value) => value.ToString("0.################", CultureInfo.InvariantCulture);
    }
}
