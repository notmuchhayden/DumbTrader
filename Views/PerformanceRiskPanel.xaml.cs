using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DumbTrader.Services;

namespace DumbTrader.Views;

public partial class PerformanceRiskPanel : UserControl
{
    private ResearchStore? _store;
    private PortfolioView? _view;
    private int _loadVersion;
    private bool _binding;

    public PerformanceRiskPanel()
    {
        InitializeComponent();
        Dimension.ItemsSource = new[] { "종목", "업종", "기초자산", "통화" };
        Dimension.SelectedIndex = 0;
    }

    internal PerformanceRiskPanel(ResearchStore store) : this() => _store = store;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _store ??= App.ServiceProvider?.GetService(typeof(ResearchStore)) as ResearchStore;
        await LoadAccounts();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await LoadAccounts();
    private async Task LoadAccounts()
    {
        if (_store is null) { Status.Text = "연구 저장소를 열 수 없습니다."; return; }
        var version = ++_loadVersion;
        var selected = Accounts.SelectedItem as RiskAccount;
        try
        {
            var accounts = await Task.Run(_store.RiskAccounts);
            if (version != _loadVersion) return;
            _binding = true;
            Accounts.ItemsSource = accounts;
            Accounts.SelectedItem = accounts.FirstOrDefault(a => a == selected) ?? accounts.FirstOrDefault();
            _binding = false;
            if (Accounts.SelectedItem is RiskAccount account) await LoadAccount(account);
            else Status.Text = "아직 모의 계정이 없습니다. 연구실에서 로컬 모의 운용을 시작하면 이곳에서 위험 한도를 설정할 수 있습니다.";
        }
        catch (Exception ex) { if (version == _loadVersion) Status.Text = ex.Message; }
        finally { _binding = false; }
    }

    private async void AccountChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_binding && Accounts.SelectedItem is RiskAccount account) await LoadAccount(account);
    }

    private async Task LoadAccount(RiskAccount account, string? notice = null)
    {
        var version = ++_loadVersion;
        _view = null;
        try
        {
            var view = await Task.Run(() => _store!.Portfolio(account, DateTimeOffset.UtcNow));
            if (version != _loadVersion) return;
            _view = view;
            _binding = true;
            var policy = view.Policy;
            var total = view.Exposures.FirstOrDefault(row => row.Dimension == "전체");
            string Amount(double? n) => n?.ToString(policy?.BaseCurrency is "KRW" or "JPY" ? "N0" : "N2") ?? "—";
            var empty = policy is not null && view.Issues.Length == 0 ? 0d : (double?)null;
            Equity.Text = Amount(view.Equity);
            Gross.Text = Amount(view.ExposureComplete ? total?.Gross ?? empty : null);
            Pending.Text = Amount(view.ExposureComplete ? total?.Pending ?? empty : null);
            Stress.Text = Amount(view.ExposureComplete ? total is null ? empty : total.KnownStress : null);
            Basis.Text = policy is null ? "계정 그룹을 설정하면 종목·업종·기초자산·통화별 노출이 표시됩니다."
                : $"{policy.Group}  ·  {policy.BaseCurrency} 기준  ·  누적 손익 {Amount(view.Profit)}  ·  총노출 한도 {Amount(policy.Cap.Gross)}" +
                  (view.ExposureComplete ? "" : "   |   표에는 환산 가능한 노출만 표시됩니다.");
            var state = policy is null ? "‘한도 정책’에서 계정 그룹과 금액을 저장하면 주문별 포트폴리오 검사가 시작됩니다."
                : view.Issues.Length > 0 ? $"일부 평가 불가 · 신규 진입 보류  |  {string.Join(" · ", view.Issues)}"
                : total is null ? "현재 보유 포지션과 진입 예약이 없습니다." : "보유 포지션과 미체결 진입 잔량을 합산했습니다.";
            Status.Text = notice is null ? state : $"{notice}   |   {state}";
            Exposures.ItemsSource = view.Exposures;
            Rates.ItemsSource = view.Rates;
            Decisions.ItemsSource = view.Decisions;
            Decisions.SelectedIndex = view.Decisions.Length > 0 ? 0 : -1;
            DecisionChanged(this, null!);
            GroupName.Text = policy?.Group ?? account.Alias;
            BaseCurrency.Text = policy?.BaseCurrency ?? "KRW";
            GrossCap.Text = Number(policy?.Cap.Gross);
            NetCap.Text = Number(policy?.Cap.Net);
            StressCap.Text = Number(policy?.Cap.Stress);
            Gap.Text = Number(policy?.GapMultiplier ?? 2);
            QuoteAge.Text = (policy?.QuoteAgeMinutes ?? 15).ToString();
            FxAge.Text = (policy?.FxAgeMinutes ?? 1440).ToString();
            var instruments = view.Instruments.Concat(view.Rules.Select(r => r.InstrumentId)).Distinct().Order().ToArray();
            var selectedInstrument = Instrument.Text;
            Instrument.ItemsSource = instruments;
            Instrument.SelectedItem = instruments.Contains(selectedInstrument) ? selectedInstrument : instruments.FirstOrDefault();
            Instrument.Text = Instrument.SelectedItem as string ?? "";
            ShowRule(Instrument.Text);
            FillBuckets();
            if (FxTime.Text.Length == 0) FxTime.Text = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss zzz");
        }
        catch (Exception ex) { if (version == _loadVersion) Status.Text = ex.Message; }
        finally { _binding = false; }
    }

    private static string Number(double? n) => n?.ToString("G15", CultureInfo.InvariantCulture) ?? "";
    private static double Value(TextBox text) =>
        double.TryParse(text.Text.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var n)
            && double.IsFinite(n) ? n : throw new ArgumentException("입력란에 숫자를 입력하세요.");
    private static int Minutes(TextBox text) => int.TryParse(text.Text, out var n) ? n : throw new ArgumentException("유효 시간은 분 단위 정수입니다.");
    private static ExposureCap Cap(TextBox gross, TextBox net, TextBox stress) => new(Value(gross), Value(net), Value(stress));

    private async Task Save(Action<ResearchStore, RiskAccount> write)
    {
        if (_store is null || _view?.Account is not { } account || Accounts.SelectedItem as RiskAccount != account)
        { Status.Text = "설정할 모의 계정을 먼저 선택하세요."; return; }
        try { write(_store, account); await LoadAccount(account, "저장했습니다."); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async void SavePolicy(object sender, RoutedEventArgs e) => await Save((s, a) =>
        s.SavePortfolioPolicy(a, new(GroupName.Text.Trim(), BaseCurrency.Text.Trim().ToUpperInvariant(),
            Cap(GrossCap, NetCap, StressCap), Value(Gap), Minutes(QuoteAge), Minutes(FxAge))));

    private async void SaveRule(object sender, RoutedEventArgs e) => await Save((s, a) =>
        s.SaveRiskInstrument(a, new(Instrument.Text.Trim(), Sector.Text.Trim(), Underlying.Text.Trim(), Value(Stop))));

    private async void SaveCap(object sender, RoutedEventArgs e) => await Save((s, a) =>
        s.SaveRiskCap(a, new(Dimension.Text, Bucket.Text.Trim(), Cap(GroupGross, GroupNet, GroupStress))));

    private async void SaveFx(object sender, RoutedEventArgs e) => await Save((s, _) =>
    {
        if (_view?.Policy is not { } policy) throw new InvalidOperationException("그룹 정책을 먼저 저장하세요.");
        if (!DateTimeOffset.TryParseExact(FxTime.Text.Trim(), ["yyyy-MM-dd HH:mm:ss zzz", "O"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var at)) throw new ArgumentException("관측 시각 예시  2026-12-01 09:30:00 +09:00");
        s.SaveRiskFx(new(ForeignCurrency.Text.Trim().ToUpperInvariant(), policy.BaseCurrency, Value(ExchangeRate), at.ToUniversalTime()));
    });

    private void InstrumentChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_binding) ShowRule(Instrument.SelectedItem as string);
    }
    private void ShowRule(string? id)
    {
        var r = _view?.Rules.FirstOrDefault(x => x.InstrumentId == id);
        Sector.Text = r?.Sector ?? "";
        Underlying.Text = r?.Underlying ?? "";
        Stop.Text = Number(r?.StopDistance);
    }
    private void DimensionChanged(object sender, SelectionChangedEventArgs e) { if (!_binding) FillBuckets(); }
    private void FillBuckets()
    {
        var dimension = Dimension.SelectedItem as string;
        var known = dimension switch
        {
            "종목" => _view?.Instruments ?? [],
            "업종" => _view?.Rules.Select(r => r.Sector) ?? [],
            "기초자산" => _view?.Rules.Select(r => r.Underlying) ?? [],
            _ => _view?.Rates.Select(r => r.Currency).Append(_view.Policy?.BaseCurrency ?? "KRW") ?? []
        };
        var names = known.Concat(_view?.Limits.Where(l => l.Dimension == dimension).Select(l => l.Name) ?? []).Distinct().Order().ToArray();
        var before = Bucket.Text;
        Bucket.ItemsSource = names;
        Bucket.SelectedItem = names.Contains(before) ? before : names.FirstOrDefault();
        Bucket.Text = Bucket.SelectedItem as string ?? "";
        ShowBucket(Bucket.Text);
    }
    private void BucketChanged(object sender, SelectionChangedEventArgs e) { if (!_binding) ShowBucket(Bucket.SelectedItem as string); }
    private void ShowBucket(string? name)
    {
        var cap = _view?.Limits.FirstOrDefault(l => l.Dimension == Dimension.SelectedItem as string && l.Name == name)?.Cap;
        GroupGross.Text = Number(cap?.Gross);
        GroupNet.Text = Number(cap?.Net);
        GroupStress.Text = Number(cap?.Stress);
    }
    private void DecisionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Decisions.SelectedItem is not PortfolioDecision decision) { DecisionDetails.Text = "판정 기록이 없습니다."; return; }
        var cap = decision.Policy.Cap;
        var fx = string.Join(", ", decision.Rates.Select(r => $"{r.Currency} {r.Rate:G} ({r.ObservedAtUtc:u})"));
        var scopes = string.Join("  ·  ", decision.AppliedLimits.Select(l => $"{l.Dimension}/{l.Name} {l.Cap.Gross:N0}/{l.Cap.Net:N0}/{l.Cap.Stress:N0}"));
        DecisionDetails.Text = $"{decision.Group}  ·  {decision.BaseCurrency}  ·  총/순/갭 한도 {cap.Gross:N0} / {cap.Net:N0} / {cap.Stress:N0}  {scopes}\n" +
            $"기준 가격 {decision.ReferencePrice:G} ({decision.QuoteAtUtc:u})  ·  예약 평가가 {decision.ReservationPrice:G}  ·  손절 거리 {Number(decision.Rule?.StopDistance)}  ·  갭 {decision.Policy.GapMultiplier:G}배" +
            (fx.Length == 0 ? "" : $"  ·  환율 {fx}");
    }
}
