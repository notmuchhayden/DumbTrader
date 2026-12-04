using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;

namespace DumbTrader.Views;

public partial class ResearchView
{
    private readonly LiveOrderReviewService _liveReview;
    private readonly LiveOrderPlanner _liveOrderPlanner;
    private readonly XingStockReviewBroker _stockReviewBroker;
    private readonly XingFutureReviewBroker _futureReviewBroker;
    private bool _workingOnLive;
    private string? _reviewArmedSession;
    private sealed record LiveReviewRow(ReviewedOrder Record)
    {
        public string Target => Record.Proposal.Target.InstrumentId;
        public string State => Record.State switch
        {
            "review" => "검토 대기", "submitting" => "전송 중", "unknown" => "대사 필요", "accepted" => "접수",
            "partially_filled" => "부분체결", "filled" => "체결", "cancelled" => "취소", "cancel_requested" => "취소 대사",
            "amend_requested" => "정정 대사",
            "rejected" => "거절", "withheld" => "전송 보류", "expired" => "기한 만료 또는 세션 변경", _ => Record.State
        };
        public string Side => Record.Proposal.Side == "BUY" ? "매수" : "매도";
        public long Quantity => Record.Proposal.Quantity;
        public long Filled => Record.Filled;
        public long Remaining => Record.Remaining;
        public long? BrokerNumber => Record.BrokerNumber;
    }

    private ReviewedAccount? CurrentReviewAccount => ReviewAccount.SelectedItem as ReviewedAccount;
    private LiveReviewRow? SelectedReview => LiveReviews.SelectedItem as LiveReviewRow;
    private IReviewedOrderBroker ReviewBroker => ReviewMarket.SelectedIndex == 1 ? _futureReviewBroker : _stockReviewBroker;

    private void ReleaseReviewQuotes()
    {
        _stockReviewBroker.ReleaseQuote();
        _futureReviewBroker.ReleaseQuote();
    }

    private async void RefreshLiveReview_Click(object sender, RoutedEventArgs e) => await RefreshLiveReviewAsync(includeAccounts: true);

    private async void ReviewMarket_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_stockReviewBroker is null || _futureReviewBroker is null || _closed) return;
        EnableReviewSend.IsChecked = false;
        ReviewPassword.Clear();
        ReviewPrice.Clear();
        ReviewOrderCap.Clear();
        ReviewDayCap.Clear();
        ReviewOrderNumber.Clear();
        try { ReleaseReviewQuotes(); }
        catch (Exception ex) { LiveReviewStatus.Text = ex.Message; }
        await RefreshLiveReviewAsync(includeAccounts: true);
    }

    private async void ReviewAccount_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_stockReviewBroker is null || _closed) return;
        ReviewPassword.Clear();
        EnableReviewSend.IsChecked = false;
        ReviewOrderNumber.Clear();
        await RefreshLiveReviewAsync();
    }

    private void EnableReviewSend_Changed(object sender, RoutedEventArgs e)
    {
        if (_stockReviewBroker is null || _futureReviewBroker is null) return;
        Volatile.Write(ref _reviewArmedSession, EnableReviewSend.IsChecked == true ? ApprovalSession(ReviewBroker) : null);
    }

    private static string? ApprovalSession(IReviewedOrderBroker broker) =>
        broker.Session is { } session ? $"{broker.Market}/{session}" : null;

    private async Task RefreshLiveReviewAsync(bool includeAccounts = false, Guid? highlight = null)
    {
        if (_closed || (_workingOnLive && highlight is null)) return;
        try
        {
            var broker = ReviewBroker;
            if (includeAccounts)
            {
                var account = CurrentReviewAccount;
                var accounts = broker.Accounts();
                if (ReviewAccount.ItemsSource is not ReviewedAccount[] old || !accounts.SequenceEqual(old))
                {
                    ReviewAccount.ItemsSource = accounts;
                    ReviewAccount.SelectedItem = accounts.FirstOrDefault(row => row.Key == account?.Key) ?? accounts.FirstOrDefault();
                }
            }
            var key = CurrentReviewAccount?.Key;
            var last = highlight ?? SelectedReview?.Record.Proposal.Id;
            var picked = (ReviewPaperRun.SelectedItem as OperationChoice)?.Id;
            var (runs, reviews) = await Task.Run(() =>
            {
                var paper = _store.Runs().Where(run => run.Definition.Target.Instrument.Market == broker.Market).ToArray();
                return (paper, key is null ? Array.Empty<ReviewedOrder>() : _store.ReviewedOrders(key));
            }, _draftCancellation.Token);
            if (_closed || CurrentReviewAccount?.Key != key || !ReferenceEquals(ReviewBroker, broker)) return;
            var proofs = runs.Select(run => new OperationChoice(run.Definition.Id,
                $"{run.Definition.Target.Instrument.Symbol} · {(run.Definition.Mode == "paper" ? "모의" : "그림자")} · {Korea(run.Definition.StartedAtUtc)}")).ToArray();
            ReviewPaperRun.ItemsSource = proofs;
            ReviewPaperRun.SelectedItem = proofs.FirstOrDefault(row => row.Id == picked) ?? proofs.FirstOrDefault();
            var rows = reviews.Select(item => new LiveReviewRow(item)).ToArray();
            LiveReviews.ItemsSource = rows;
            LiveReviews.SelectedItem = rows.FirstOrDefault(row => row.Record.Proposal.Id == last);
            if (includeAccounts && broker.Session is null) LiveReviewStatus.Text = "Xing 모의 서버 로그인 대기";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) LiveReviewStatus.Text = error.Message; }
    }

    private async void InspectReviewAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_workingOnLive || CurrentReviewAccount is not { } account || ReviewPaperRun.SelectedItem is not OperationChoice run) return;
        var broker = ReviewBroker;
        var password = ReviewPassword.Password;
        _workingOnLive = true;
        ReviewAccount.IsEnabled = ReviewMarket.IsEnabled = false;
        LiveReviewStatus.Text = "Xing 모의 서버 계좌와 시세를 조회 중입니다.";
        try
        {
            var (target, state) = await Task.Run(async () =>
            {
                var current = _store.Run(run.Id)?.Definition.Target
                    ?? throw new InvalidOperationException("종목 운용 기록을 다시 선택하세요.");
                return (current, await broker.ReadAsync(account, current, password, _draftCancellation.Token));
            }, _draftCancellation.Token);
            if (_closed) return;
            var currency = target.Instrument.Currency;
            LiveReviewStatus.Text = state.TradingAllowed && state.Complete ? "계좌·세션·시세 확인" : "시세, 응답 범위 또는 거래 세션 확인 필요";
            LiveReviewDetails.Text = $"{account.Alias} · {target.InstrumentId} · 거래일 {state.TradeDay:yyyy-MM-dd}\n"
                + $"주문 가능 {state.Cash:N2} {currency} · 보유 {state.Position:N0} · 미체결 {state.Orders.Count(item => item.Remaining > 0)}건\n"
                + $"기준가 {state.Quote:G29} {currency} · 시세 {Korea(state.QuoteAtUtc)} · 계좌 {Korea(state.ObservedAtUtc)} KST";
            if (broker.Market == "OFuture")
                LiveReviewDetails.Text += $"\n계약당 증거금 {state.MarginPerUnit:N2} {currency} · 세션 종료 {Korea(state.VenueClosesAtUtc)} KST";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) LiveReviewStatus.Text = error.Message; }
        finally
        {
            _workingOnLive = false;
            if (!_closed) ReviewAccount.IsEnabled = ReviewMarket.IsEnabled = true;
        }
    }

    private async void PrepareLiveReview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentReviewAccount is not { } account || ReviewPaperRun.SelectedItem is not OperationChoice paper) return;
        if (!long.TryParse(ReviewQuantity.Text, out var quantity) ||
            !decimal.TryParse(ReviewOrderCap.Text, out var orderCap) || !decimal.TryParse(ReviewDayCap.Text, out var dayCap))
        {
            LiveReviewStatus.Text = "수량 상한과 주문·일일 한도를 입력하세요.";
            return;
        }
        decimal? limit = null;
        if (!string.IsNullOrWhiteSpace(ReviewPrice.Text))
        {
            if (!decimal.TryParse(ReviewPrice.Text, out var entered))
            {
                LiveReviewStatus.Text = "유효한 지정가를 입력하세요.";
                return;
            }
            limit = entered;
        }
        var password = ReviewPassword.Password;
        var broker = ReviewBroker;
        var limits = new LiveOrderLimits(quantity, orderCap, dayCap, .005m,
            broker.Market == "Stock" ? "stock-review-v1" : "future-demo-review-v1");
        await LiveActionAsync(token => _liveOrderPlanner.PrepareAsync(paper.Id, broker, account, password, limit, limits, token));
    }

    private async void ApproveLiveReview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentReviewAccount is not { } account || SelectedReview is not { Record.State: "review" } row) return;
        var broker = ReviewBroker;
        bool Armed() => ApprovalSession(broker) is { } session && Volatile.Read(ref _reviewArmedSession) == session;
        if (!Armed())
        {
            LiveReviewStatus.Text = "현재 로그인에서 검토 후 전송을 활성화하세요.";
            return;
        }
        var proposal = row.Record.Proposal;
        var currency = proposal.Target.Instrument.Currency;
        var unit = broker.Market == "Stock" ? "주" : "계약";
        var message = $"{account.Alias} · {proposal.Target.InstrumentId} · {row.Side} {proposal.Quantity:N0}{unit} · 지정가 {proposal.LimitPrice:G29} {currency}\n"
            + $"최대 주문 금액 {proposal.MaximumExposure:N2} {currency} · 검토 유효 {Korea(proposal.ExpiresAtUtc)}\n"
            + $"판단 {proposal.DecisionId:D}\n이 주문을 Xing 모의 서버에 전송하시겠습니까?";
        if (MessageBox.Show(Window.GetWindow(this), message, "검토한 주문 전송", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        var password = ReviewPassword.Password;
        await LiveActionAsync(token => _liveReview.ApproveAsync(broker, account, proposal.Id, row.Record.Hash,
            password, candidate => Armed() && _liveOrderPlanner.IsCurrent(candidate), token));
    }

    private async void RejectLiveReview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentReviewAccount is { } account && SelectedReview is { } row)
        {
            var broker = ReviewBroker;
            await LiveActionAsync(token => Task.FromResult(_liveReview.Reject(account, broker, row.Record.Proposal.Id)));
        }
    }

    private async void ReconcileLiveReview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentReviewAccount is not { } account || SelectedReview is not { } row) return;
        long? confirmed = null;
        if ((row.BrokerNumber is null || row.Record.State == "amend_requested") && !string.IsNullOrWhiteSpace(ReviewOrderNumber.Text))
        {
            if (!long.TryParse(ReviewOrderNumber.Text, out var supplied) || supplied <= 0)
            {
                LiveReviewStatus.Text = "증권사에서 확인한 주문번호를 입력하세요.";
                return;
            }
            confirmed = supplied;
        }
        var password = ReviewPassword.Password;
        var broker = ReviewBroker;
        await LiveActionAsync(token => _liveReview.ReconcileAsync(broker, account, row.Record.Proposal.Id, password, confirmed, token));
    }

    private async void CancelLiveReview_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentReviewAccount is not { } account || SelectedReview is not { BrokerNumber: { } number, Remaining: > 0 } row)
            return;
        var broker = ReviewBroker;
        var unit = broker.Market == "Stock" ? "주" : "계약";
        if (MessageBox.Show(Window.GetWindow(this), $"{account.Alias} · 원주문 {number} · {row.Target} · 잔량 {row.Remaining:N0}{unit} 취소를 요청하시겠습니까?",
            "미체결 잔량 취소", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        var password = ReviewPassword.Password;
        await LiveActionAsync(token => _liveReview.CancelAsync(broker, account, row.Record.Proposal.Id,
            row.Remaining, password, token));
    }

    private async void AmendLiveReview_Click(object sender, RoutedEventArgs e)
    {
        var broker = ReviewBroker;
        if (broker.Market != "OFuture" || CurrentReviewAccount is not { } account || SelectedReview is not { } row) return;
        bool Armed() => ApprovalSession(broker) is { } session && Volatile.Read(ref _reviewArmedSession) == session;
        if (!Armed() || !decimal.TryParse(ReviewPrice.Text, out var price))
        {
            LiveReviewStatus.Text = "전송을 활성화하고 검토할 새 지정가를 입력하세요.";
            return;
        }
        try
        {
            var change = _liveReview.PreparePriceChange(row.Record, broker.Session, price);
            var terms = change.Terms;
            var currency = row.Record.Proposal.Target.Instrument.Currency;
            var text = $"{account.Alias} · {row.Target} · 원주문 {terms.OriginalNumber} · 미체결 {terms.Quantity:N0}계약\n"
                + $"지정가 {terms.BeforePrice:G29} → {terms.LimitPrice:G29} {currency} · 유효 {Korea(terms.ExpiresAtUtc)}\n"
                + $"정정 SHA-256 {change.Hash}\n이 정정을 Xing 모의 서버에 전송하시겠습니까?";
            if (MessageBox.Show(Window.GetWindow(this), text, "해외선물 지정가 정정", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var password = ReviewPassword.Password;
            await LiveActionAsync(token => _liveReview.ApprovePriceChangeAsync(broker, account, change, password,
                proposal => Armed() && _liveOrderPlanner.IsCurrent(proposal), token));
        }
        catch (Exception error) { if (!_closed) LiveReviewStatus.Text = error.Message; }
    }
    private async Task LiveActionAsync(Func<CancellationToken, Task<ReviewedOrder>> work)
    {
        if (_workingOnLive || _closed) return;
        _workingOnLive = true;
        ReviewAccount.IsEnabled = ReviewMarket.IsEnabled = false;
        LiveReviewStatus.Text = "계좌와 주문 상태 확인 중";
        try
        {
            var order = await Task.Run(() => work(_draftCancellation.Token), _draftCancellation.Token);
            if (_closed) return;
            await RefreshLiveReviewAsync(highlight: order.Proposal.Id);
            LiveReviewStatus.Text = order.Detail ?? new LiveReviewRow(order).State;
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) LiveReviewStatus.Text = error.Message; }
        finally
        {
            _workingOnLive = false;
            if (!_closed) ReviewAccount.IsEnabled = ReviewMarket.IsEnabled = true;
        }
    }

    private async void LiveReview_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedReview is not { } row) { LiveReviewDetails?.Clear(); return; }
        var order = row.Record;
        var p = order.Proposal;
        var unit = p.Target.Instrument.Market == "Stock" ? "주" : "계약";
        var currency = p.Target.Instrument.Currency;
        var detail = string.Join(Environment.NewLine,
            $"{p.AccountAlias} · {p.Target.InstrumentId} · {row.Side} {p.Quantity:N0}{unit}",
            $"{row.State} · {order.Detail}",
            FormattableString.Invariant($"현재 지정가 {order.EffectiveLimitPrice:G29} · 검토 기준가 {p.QuotePrice:G29} · 최대 주문 금액 {p.MaximumExposure:N2} {currency}"),
            $"판단 {p.DecisionId:D} · 검증 {p.ValidationId:D}",
            $"완성봉 {Korea(p.BarClosedAtUtc)} · 승인 유효 {Korea(p.ExpiresAtUtc)} · 한도 판본 {p.Limits.Version}",
            $"전략 SHA-256 {p.SourceHash}",
            $"주문 SHA-256 {order.Hash}");
        LiveReviewDetails.Text = detail;
        try
        {
            var timeline = await Task.Run(() => _store.ReviewedOrderEvents(p.Id), _draftCancellation.Token);
            if (_closed || !ReferenceEquals(SelectedReview, row)) return;
            LiveReviewDetails.Text += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, timeline.Select(item =>
                $"{Korea(item.AtUtc)} · {item.State} · 체결 {item.Filled:N0} · 잔량 {item.Remaining:N0} · {item.Detail}"));
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) LiveReviewStatus.Text = ex.Message; }
    }
}
