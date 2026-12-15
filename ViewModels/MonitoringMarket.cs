using DumbTrader.Core;
using DumbTrader.Services;

namespace DumbTrader.ViewModels;

internal sealed record MonitoringTarget(SupervisorInstrument Instrument)
{
    public string Label => $"{Instrument.Name}   {Instrument.Symbol}   {Instrument.Exchange}   {Instrument.ContractMonth}".TrimEnd();
}

internal sealed record MonitoringAccount(string Key, string Alias);
internal sealed class EvidenceRow(int number, MonitoringEvidence source) : ViewModelBase
{
    public int Number => number;
    public MonitoringEvidence Source => source;
    private bool _focused;
    public bool Focused { get => _focused; set => SetProperty(ref _focused, value); }
    public string Caption => $"{Source.Panel}{Number}   {Source.Role}   {Source.Hypothesis}  {Source.Title}";
    public string Detail => string.Join("\n", Source.Observations.TakeLast(12).Select(o =>
        $"{o.TrCode} {o.Block}.{o.SourceField ?? o.Field}  {o.Value:#,##0.#####} {o.Unit} {o.TradingDay}" +
        $"  기준 {MonitoringMarket.Time(o.AsOfUtc)}  수신 {MonitoringMarket.Time(o.ReceivedAtUtc)}  {o.Quality}"));
}

internal sealed class MonitoringMarket : ViewModelBase
{
    private readonly MonitoringDecisionJournal _journal;
    private readonly MonitoringData _data;
    private readonly Action _refresh;
    private MonitoringDecision[] _history = [];
    private MonitoringTarget? _selected, _other;
    private MonitoringAccount? _account;
    private MonitoringFrame _frame = new(1, new(), null);
    private DateTimeOffset _nextQuery;
    private CancellationTokenSource? _query;
    private string _interval = "1분", _queryStatus = "", _status = "", _elapsed = "", _condition = "";
    private string _main, _lower, _aux, _comparison = "";
    private bool _manual, _loading, _dirty = true;
    private readonly List<MonitoringEvent> _changes = [];
    private MonitoringPlot? _plot;
    private EvidenceRow? _focus;
    private MonitoringSector? _sector;
    private string? _queryPeer;
    private CancellationTokenSource? _peerQuery;
    private DateTimeOffset _peerDue;
    private DateTimeOffset _now;
    private string _validation = "";
    private string _auction = "";
    private CancellationTokenSource? _auctionRequest;
    private MonitoringFrame? _publishedFrame;
    private StoredChart? _stored;
    private SupervisorInstrument[] _upcoming = [];
    private long _historyGeneration;
    private decimal? _scanPrice;
    private DateTimeOffset? _scannedAt;
    private bool _evaluating;

    internal MonitoringMarket(string market, MonitoringDecisionJournal journal, MonitoringData data, Action refresh,
        bool preview = false)
    {
        Market = market;
        IsPreview = preview;
        _journal = journal;
        _data = data;
        _refresh = refresh;
        MainOptions = IsFuture ? ["가격 · VWAP", "수익률 비교"] : ["가격 · VWAP", "시장 지수", "업종 확산"];
        LowerOptions = IsFuture ? ["CVD", "세션 변동성", "가격대별 거래량"] :
            ["순체결 비율", "시장 상승 비율", "업종 대비 강도", "순체결 비율 · 조회", "체결강도 · 조회"];
        AuxOptions = IsFuture ? ["5단 잔량", "월물 간 가격차", "이동 상관"] :
            ["프로그램", "10단 잔량", "외국인", "기관", "개인", "차익", "비차익"];
        (_main, _lower, _aux) = (MainOptions[0], LowerOptions[0], AuxOptions[0]);
    }

    public string Market { get; }
    public bool IsPreview { get; }
    public bool ShowSelector => !IsPreview;
    public string RollPosition { get; private set; } = "";
    public bool IsFuture => Market == "OFuture";
    public bool IsStock => !IsFuture;
    public bool MissingEvidence => Evidence.Length == 0;
    public MonitoringSector[] Sectors { get; private set; } = [];
    public MonitoringSector? Sector
    {
        get => _sector;
        set
        {
            if (_loading || Frozen || value == null || !SetProperty(ref _sector, value)) return;
            Stop();
            PanelChanged();
        }
    }
    public string Title => IsFuture ? "해외선물" : "국내주식";
    public string DetailLabel => Title + " 상세 보기   →";
    public bool Frozen { get; private set; }
    public bool Live => !Frozen;
    public MonitoringDecision? Decision { get; private set; }
    public MonitoringTarget[] Instruments { get; private set; } = [];
    public MonitoringAccount[] Accounts { get; private set; } = [];
    public MonitoringTarget[] Comparisons { get; private set; } = [];
    public string[] MainOptions { get; }
    public string[] LowerOptions { get; }
    public string[] AuxOptions { get; }
    public string[] Intervals { get; } = ["1분", "5분", "10분", "일봉"];
    internal int Minutes => Interval switch { "5분" => 5, "10분" => 10, "일봉" => 1440, _ => 1 };
    internal SupervisorInstrument? Item => Selected?.Instrument;
    public bool Comparing => Live && IsFuture && (Main == "수익률 비교" || Aux is "월물 간 가격차" or "이동 상관");
    internal SupervisorInstrument? Peer => Comparing ? Other?.Instrument : null;
    public MonitoringTarget? Selected
    {
        get => _selected;
        set
        {
            if (_loading || Frozen || value == null || value == _selected) return;
            _manual = true;
            Select(value, null);
            _refresh();
        }
    }
    public MonitoringAccount? Account
    {
        get => _account;
        set
        {
            if (_loading || Frozen || value == null || value == _account) return;
            _manual = true;
            Select(Selected, value.Key);
            _refresh();
        }
    }
    public MonitoringTarget? Other
    {
        get => _other;
        set { if (!_loading && value != null && SetProperty(ref _other, value)) PanelChanged(); }
    }
    public string Interval
    {
        get => _interval;
        set
        {
            if (!Frozen && Intervals.Contains(value) && SetProperty(ref _interval, value))
            {
                Stop();
                _stored = null;
                PanelChanged();
            }
        }
    }
    public string Main { get => _main; set { if (MainOptions.Contains(value) && SetProperty(ref _main, value)) PanelChanged(); } }
    public string Lower { get => _lower; set { if (LowerOptions.Contains(value) && SetProperty(ref _lower, value)) PanelChanged(); } }
    public string Aux { get => _aux; set { if (AuxOptions.Contains(value) && SetProperty(ref _aux, value)) PanelChanged(); } }
    public string Target => Selected?.Label ?? "종목·월물 선택";
    public string Published => Time(Decision?.PublishedAtUtc);
    public string Summary => Decision is { } d ? $"[{d.Profile?.Description ?? "기존 방식"}] {d.Summary}" : "아직 발표된 판단 없음";
    public string Direction => Decision?.DirectionLabel ?? "대기";
    public string Elapsed { get => _elapsed; private set => SetProperty(ref _elapsed, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Condition { get => _condition; private set => SetProperty(ref _condition, value); }
    public string Comparison { get => _comparison; private set => SetProperty(ref _comparison, value); }
    public string Validation { get => _validation; private set => SetProperty(ref _validation, value); }
    public string Auction { get => _auction; private set => SetProperty(ref _auction, value); }
    public bool CanReadAuction => IsStock && Live && Item != null;
    internal async Task LoadAuctionAsync()
    {
        if (!CanReadAuction || Item == null || _auctionRequest != null) return;
        using var request = new CancellationTokenSource();
        _auctionRequest = request;
        Auction = "예상 시세 조회 중";
        try
        {
            var text = await _data.AuctionAsync(Item, request.Token);
            if (!request.IsCancellationRequested) Auction = text;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring auction: {0}", ex.GetType().Name);
            if (!request.IsCancellationRequested) Auction = "예상 시세 조회 지연";
        }
        finally { if (_auctionRequest == request) _auctionRequest = null; }
    }
    internal async Task EvaluateAsync()
    {
        if (_evaluating || Frozen) return;
        if (Decision is not { } target)
        {
            Validation = "이력 부족";
            return;
        }
        var decisionId = target.DecisionId;
        _evaluating = true;
        Validation = "저장된 발표 자료 검증 중";
        try
        {
            var results = await Task.Run(() => _journal.Evaluate(target));
            if (decisionId == Decision?.DecisionId)
                Validation = results.Length == 0 ? "이력 부족" : string.Join("\n\n", results.Select(x => x.Summary));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring validation: {0}", ex.GetType().Name);
            if (decisionId == Decision?.DecisionId) Validation = "저장된 자료를 확인하지 못했습니다.";
        }
        finally { _evaluating = false; }
    }
    public string Basis => Decision?.Evidence is { Length: > 0 } facts
        ? string.Join(" · ", facts.Select(f => f.Role + " " + f.Title)) : "판단 근거 부족";
    public string Counter => Decision?.Evidence.FirstOrDefault(e => e.Role == "반대")?.Title ?? "구조화된 반대 근거 없음";
    public string Rule => Decision?.Recheck is { } r
        ? $"{r.IntervalMinutes}분봉" + (r.MinVolume is { } v ? $"  거래량 ≥ {v:N0}" : "") +
            (r.MaxSpreadTicks is { } s ? $"  간격 ≤ {s}틱" : "") + $"  ·  {r.ExpiresMinutes}분 이내"
        : "등록된 재확인 조건 없음";
    public string Timing => Decision is { } d ? $"자료 {Time(d.DataCutoffUtc)}  ·  분석 {(d.PublishedAtUtc - d.StartedAtUtc).TotalSeconds:N1}초\n" +
        $"발표 {Published}  ·  만료 {Time(d.ExpiresAtUtc)}" : "";
    public string Invalidation
    {
        get
        {
            if (Decision is not { } d || d.Invalidation == "미제시") return "무효화 기준 미제시";
            var state = "관찰 대기";
            var candles = _frame.Tape.Candles;
            if (!Frozen && candles.Length > 1 && candles[^1].AtUtc > d.PublishedAtUtc && candles[^1].ReceivedAtUtc > d.PublishedAtUtc)
            {
                var (a, b) = (candles[^2], candles[^1]);
                bool? invalid = d.Invalidation switch
                {
                    "VWAP 하향 이탈" when a.Vwap != null && b.Vwap != null => a.Close >= a.Vwap && b.Close < b.Vwap,
                    "VWAP 상향 이탈" when a.Vwap != null && b.Vwap != null => a.Close <= a.Vwap && b.Close > b.Vwap,
                    "CVD 상승" when a.Cvd != null && b.Cvd != null => a.Cvd < b.Cvd,
                    "CVD 하락" when a.Cvd != null && b.Cvd != null => a.Cvd > b.Cvd,
                    _ => null
                };
                if (invalid.HasValue) state = invalid.Value ? "가설 무효" : "미충족";
            }
            return $"무효화 · {d.Invalidation}  {state} ({Interval} 관찰용)";
        }
    }
    public string TapeStatus => string.Join("  ·  ", new[] { _frame.Tape.Session, _frame.Tape.Status, _frame.Tape.BookStatus }
        .Where(s => !string.IsNullOrEmpty(s)));
    public string TradingStatus => IsStock ? _frame.Research?.TradingStatus ?? "거래 상태 미확인" : "";
    public string ReadStatus => string.Join("  ·  ", new[] { Plot?.Notice, _queryStatus, _frame.Research?.Status }.Where(s => !string.IsNullOrEmpty(s)));
    public string MarketSummary
    {
        get
        {
            if (Live && Plot is { } plot)
            {
                if (_stored?.Reason == "StorageError") return "저장 자료 조회 실패";
                if (plot.Panels.FirstOrDefault(p=>p.Historical) is { } panel)
                    return $"저장 {panel.Name} · {Time(panel.Points[^1].At)} KST";
                if (plot.UsesStored && plot.Notice.Length>0) return plot.Notice;
            }
            if (_frame.Research?.MarketSummary is { Length:>0 } text) return text;
            if (_stored != null && Live && _queryStatus.Length==0) return "수집 이력 없음";
            return IsFuture ? "계약 정보 대기" : "KRX 지수·업종 조회 대기";
        }
    }
    public string Details => string.Join("\n", new[] { _frame.Research?.InstrumentSummary, _frame.Research?.Details,
        _frame.Research is { } r ? string.Join("\n", r.Sources.Select(s =>
            $"{s.TrCode}  {s.Scope}  {s.Quality} {(s.Partial ? "부분집계" : "")}  {Time(s.ReceivedAtUtc)}  {s.Reason}")) : null }
        .Where(x => !string.IsNullOrEmpty(x)));
    private MonitoringCandle? PublishedTrade => _publishedFrame?.Tape.Latest;
    private MonitoringBar? PublishedBar => _publishedFrame?.Research?.Bars.LastOrDefault();
    private MonitoringObservation? PublishedPrice => Decision?.Evidence
        .Where(e => e.InstrumentId == Decision.InstrumentId).SelectMany(e => e.Observations)
        .Where(o => o.Field is "price" or "close").MaxBy(o => o.AsOfUtc ?? o.ReceivedAtUtc);
    private MonitoringSample? StoredPrice => _frame.Tape.Latest == null && Plot is { UsesStored: true } ? Plot.Price.LastOrDefault() : null;
    public string PriceTitle => StoredPrice?.Source ?? (_frame.Tape.Latest != null ? "최근 체결" :
        _frame.Research?.Bars.Length > 0 ? "조회 종가" :
        PublishedTrade != null || PublishedBar != null || PublishedPrice != null ? "판단 자료 가격" :
        _scanPrice.HasValue ? "스캔 가격" : "최근 가격");
    public string Price => Value(StoredPrice?.Value ?? _frame.Tape.Latest?.Close ?? _frame.Research?.Bars.LastOrDefault()?.Close ??
        PublishedTrade?.Close ?? PublishedBar?.Close ?? PublishedPrice?.Value ?? _scanPrice);
    public string PriceTime => Time(StoredPrice?.At ?? _frame.Tape.Latest?.AtUtc ?? _frame.Research?.Bars.LastOrDefault()?.AtUtc ??
        PublishedTrade?.AtUtc ?? PublishedBar?.AtUtc ?? PublishedPrice?.AsOfUtc ?? PublishedPrice?.ReceivedAtUtc ?? _scannedAt);
    public string MetricTitle => IsFuture ? "CVD · 계약" : "시장 / 업종 상승 비율";
    public string Metric => IsFuture ? Value(_frame.Tape.Latest?.Cvd)
        : $"{Value(_frame.Research?.MarketBreadthPercent, "%")} / {Value(_frame.Research?.SectorBreadthPercent, "%")}";
    public string After
    {
        get
        {
            if (Frozen) return "발표 당시 자료 고정";
            if (Decision is not { } d) return "";
            var candle = _frame.Tape.Latest;
            var book = _frame.Tape.Book;
            var changes = new List<string>();
            if (candle?.ReceivedAtUtc > d.PublishedAtUtc && candle.AtUtc > d.PublishedAtUtc)
            {
                changes.Add($"{Time(candle.AtUtc)}  체결 {Value(candle.Close)}");
                if (candle.Vwap is { } v) changes.Add($"수집 VWAP {(candle.Close < v ? "하회" : "이상")}");
            }
            if (book?.ReceivedAtUtc > d.PublishedAtUtc && book.SpreadTicks.HasValue)
                changes.Add($"간격 {Value(book.SpreadTicks, "틱")}  {TapeBookTime(book)}");
            return changes.Count == 0 ? "발표 이후 변화 없음" : "발표 이후  " + string.Join(" · ", changes);
        }
    }
    public EvidenceRow[] Evidence { get; private set; } = [];
    public EvidenceRow? Focus
    {
        get => _focus;
        private set
        {
            if (_focus != null) _focus.Focused = false;
            if (value != null) value.Focused = true;
            SetProperty(ref _focus, value);
        }
    }
    public MonitoringPlot? Plot { get => _plot; private set => SetProperty(ref _plot, value); }

    internal static string Time(DateTimeOffset? at) => at is null ? "—" : $"{TimeZoneInfo.ConvertTime(at.Value, MarketTime.Seoul):MM/dd HH:mm:ss}";
    internal static string Value(decimal? v, string unit = "") => v.HasValue ? $"{v:#,##0.#####}{unit}" : "—";
    private static string TapeBookTime(MonitoringDepth book) => book.AtUtc is { } at ? Time(at) : "수신 " + Time(book.ReceivedAtUtc);

    internal void Load(MonitoringDecision[] history, SupervisorInstrument[] catalog)
    {
        _history = history;
        _loading = true;
        var id = _manual ? Item?.Id : history.FirstOrDefault()?.InstrumentId;
        Instruments = history.Select(d => d.Instrument).Concat(catalog.Where(x => x.Market == Market))
            .DistinctBy(x => x.Id).Select(x => new MonitoringTarget(x)).ToArray();
        OnPropertyChanged(nameof(Instruments));
        Select(Instruments.FirstOrDefault(x => x.Instrument.Id == id), _manual ? _account?.Key : null);
    }

    // The overview card and its live detail share this board, leaving the manual board intact.
    internal string RotateFrom(MonitoringMarket manual, SupervisorUniverse? scan, DateTimeOffset now,
        bool start, bool advance)
    {
        // Before the first scan, use only unexpired publications, never the whole instrument master.
        var candidates = (scan == null
            ? manual._history.Where(d => d.ExpiresAtUtc > now)
                .Select(d => new SupervisorCandidate(d.Instrument, null, null, null))
            : scan.Candidates.Where(c => c.Instrument.Market == Market))
            .DistinctBy(c => c.Instrument.Id).ToArray();
        var current = start ? manual.Item : Item;
        var index = Array.FindIndex(candidates, c => c.Instrument.Id == current?.Id);
        index = index < 0 ? 0 : advance ? (index + 1) % candidates.Length : index;
        var next = candidates.ElementAtOrDefault(index);
        _upcoming = Enumerable.Range(1, Math.Min(3, Math.Max(0, candidates.Length - 1)))
            .Select(offset => candidates[(index + offset) % candidates.Length].Instrument).ToArray();
        if (start)
        {
            if (_interval != manual.Interval) _stored = null;
            _interval = manual.Interval;
            (_main, _lower, _aux) = (manual.Main, manual.Lower, manual.Aux);
        }
        _history = manual._history;
        _scanPrice = next?.LastPrice;
        _scannedAt = _scanPrice.HasValue && scan?.ScannedAt != default(DateTimeOffset) ? scan?.ScannedAt : null;
        RollPosition = next == null ? "후보 대기" : $"{index + 1}/{candidates.Length}";
        if (IsFuture)
        {
            // Include contracts from the scan even while the full catalog is loading.
            Instruments = manual.Instruments.Concat(candidates.Select(c => new MonitoringTarget(c.Instrument)))
                .DistinctBy(t => t.Instrument.Id).ToArray();
        }
        var keepAccount = !start && Item?.Id == next?.Instrument.Id;
        Select(next == null ? null : new MonitoringTarget(next.Instrument), keepAccount ? Account?.Key : manual.Account?.Key);
        return $"{Title} {RollPosition}";
    }

    internal void OpenPreview(MonitoringMarket preview)
    {
        if (preview.Selected is not { } target) return;
        var selected = Instruments.FirstOrDefault(t => t.Instrument.Id == target.Instrument.Id);
        if (selected == null)
        {
            Instruments = [target, .. Instruments];
            OnPropertyChanged(nameof(Instruments));
        }
        _manual = true;
        Select(selected ?? target, preview.Account?.Key);
    }

    private void Select(MonitoringTarget? target, string? key)
    {
        _loading = true;
        var changed = target?.Instrument.Id != Item?.Id;
        if (changed)
        {
            Stop();
            _stored = null;
            _sector = null;
            Sectors = [];
        }
        _selected = target;
        var rows = _history.Where(d => d.InstrumentId == Item?.Id).ToArray();
        Accounts = rows.Select(x => new MonitoringAccount(x.AccountKey, x.AccountAlias)).DistinctBy(x => x.Key).ToArray();
        _account = Accounts.FirstOrDefault(x => x.Key == key) ?? Accounts.FirstOrDefault();
        var decision = rows.FirstOrDefault(x => x.AccountKey == _account?.Key);
        if (changed || decision?.DecisionId != Decision?.DecisionId)
        {
            Validation = "";
            _publishedFrame = !Frozen && decision != null
                ? MonitoringData.Replay(decision, _journal.Snapshot(decision.DecisionId)) : null;
            Focus = null;
            _changes.Clear();
        }
        Decision = decision;
        Evidence = decision?.Evidence.Select((e, i) => new EvidenceRow(i + 1, e)).ToArray() ?? [];
        if (IsFuture)
        {
            Comparisons = Instruments.Where(x => x.Instrument.Id != Item?.Id)
                .OrderByDescending(x => x.Instrument.Exchange == Item?.Exchange &&
                    x.Instrument.BaseProductCode != null && x.Instrument.BaseProductCode == Item?.BaseProductCode &&
                    string.CompareOrdinal(x.Instrument.ContractMonth, Item?.ContractMonth) > 0)
                .ThenBy(x => x.Instrument.ContractMonth).ToArray();
            _other = Comparisons.FirstOrDefault(x => !changed && x.Instrument.Id == _other?.Instrument.Id) ?? Comparisons.FirstOrDefault();
        }
        _dirty = true;
        OnPropertyChanged(string.Empty);
        _loading = false;
    }

    internal void Freeze(MonitoringDecision d, MonitoringFrame frame, MonitoringMarket live)
    {
        Frozen = true;
        _now = d.PublishedAtUtc;
        _history = [d, .. live._history.Where(x => x.PublishedAtUtc < d.PublishedAtUtc && x.AccountKey == d.AccountKey &&
            x.InstrumentId == d.InstrumentId)];
        Instruments = [new(d.Instrument)];
        Select(Instruments[0], d.AccountKey);
        _interval = frame.Minutes == 1440 ? "일봉" : frame.Minutes + "분";
        Status = "이력 고정";
        _frame = frame;
        _publishedFrame = frame;
        if (frame.Research?.Sectors.FirstOrDefault() is { } sector)
        {
            Sectors = [sector];
            _sector = sector;
        }
        Draw();
    }

    private void PanelChanged()
    {
        Focus = null;
        _dirty = true;
        if (Live && Item is { } item && _query != null)
        {
            _ = LoadStoredAsync(item, Minutes, _now, _query.Token);
            if (!IsPreview) _nextQuery = _now.AddMilliseconds(500);
        }
        OnPropertyChanged(nameof(Comparing));
        if (Frozen) Draw();
        else _refresh();
    }

    internal void Highlight(EvidenceRow? row)
    {
        if (row != null && row.Source.InstrumentId == Item?.Id)
        {
            switch (row.Source.Series)
            {
                case "price": Main = MainOptions[0]; break;
                case "flow": Lower = LowerOptions[0]; break;
                case "breadth" when !IsFuture: Lower = "시장 상승 비율"; break;
                case "relative" when !IsFuture: Lower = "업종 대비 강도"; break;
                case "program" when !IsFuture: Aux = "프로그램"; break;
                case "investor" when !IsFuture: Aux = "외국인"; break;
                case "book": Aux = IsFuture ? "5단 잔량" : "10단 잔량"; break;
            }
        }
        Focus = row;
    }

    internal void Stop()
    {
        _query?.Cancel();
        _query?.Dispose();
        _query = null;
        _nextQuery = default;
        _queryStatus = "";
        _auctionRequest?.Cancel();
        _auctionRequest = null;
        Auction = "";
        _peerQuery?.Cancel();
        _peerQuery?.Dispose();
        _peerQuery = null;
        _queryPeer = null;
    }

    internal void RefreshHistory(DateTimeOffset now)
    {
        if (Live && Item is { } item && _query != null)
            _ = LoadStoredAsync(item,Minutes,now,_query.Token);
    }

    private async Task LoadStoredAsync(SupervisorInstrument item, int minutes, DateTimeOffset now, CancellationToken token)
    {
        var generation = ++_historyGeneration;
        var panels = new[] { Main, Lower, Aux };
        var sector = Sector?.Code is { Length: > 0 } code ? code : null;
        try
        {
            var history = await Task.Run(() => _data.StoredChartAsync(item, minutes, now, token, panels, sector), token);
            if (token.IsCancellationRequested || Item?.Id != item.Id || Minutes != minutes || generation != _historyGeneration) return;
            if (history?.Reason != "StorageError" || _stored == null) _stored = history;
            _dirty = true;
            if (IsPreview) _ = _data.PrefetchAsync(_upcoming,minutes,now,token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && generation == _historyGeneration)
            {
                _queryStatus = "저장 이력 조회 실패";
                OnPropertyChanged(nameof(ReadStatus));
            }
            System.Diagnostics.Trace.TraceWarning("Monitoring history: {0}", ex.GetType().Name);
        }
    }

    public bool CanRequestDetails => Live && !IsPreview;
    internal Task RequestDetailsAsync()
    {
        if (!CanRequestDetails || _query==null || Item==null || _queryStatus=="조회 중")
            return Task.CompletedTask;
        return QueryAsync(Item,Minutes,_query.Token,true);
    }

    private async Task QueryAsync(SupervisorInstrument item, int minutes, CancellationToken token,bool details=false)
    {
        _queryStatus = "조회 중";
        OnPropertyChanged(nameof(ReadStatus));
        try
        {
            await _data.QueryAsync(item, minutes, token, Sector?.Code is { Length: > 0 } code ? code : null,
                details ? null : [Main,Lower,Aux]);
            if (!token.IsCancellationRequested && Item?.Id == item.Id && Minutes == minutes)
                await LoadStoredAsync(item,minutes,_now,token);
            if (!token.IsCancellationRequested) _queryStatus = "";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Monitoring query: {0}", ex.GetType().Name);
            if (!token.IsCancellationRequested) _queryStatus = "조회 지연";
        }
        if (!token.IsCancellationRequested) OnPropertyChanged(nameof(ReadStatus));
    }

    private async Task LoadPeerAsync(SupervisorInstrument peer, CancellationToken token)
    {
        try { await _data.QueryAsync(peer, 5, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Monitoring peer: {0}", ex.GetType().Name); }
    }

    internal void Tick(DateTimeOffset now, CancellationToken token, SupervisorInstrument? peer = null)
    {
        _now = now;
        Status = _journal.Status(Decision, Market);
        var age = now - (Decision?.PublishedAtUtc ?? now);
        Elapsed = Decision == null ? "" : Published + "  ·  " + (age.TotalMinutes < 1 ? "방금" :
            age.TotalHours < 1 ? $"{age.Minutes}분 전" : age.TotalDays < 1 ? $"{age.Hours}시간 전" : $"{age.Days}일 전");
        var condition = Decision == null ? "" : _journal.RecheckStatus(Decision);
        Condition = condition;
        if (Item != null && now >= _nextQuery)
        {
            Stop();
            _query = CancellationTokenSource.CreateLinkedTokenSource(token);
            _nextQuery = now.AddMinutes(5);
            _ = LoadStoredAsync(Item, Minutes, now, _query.Token);
            // A five-second rotation must not initiate a full set of supplementary TRs.
            if (!IsPreview) _ = QueryAsync(Item, Minutes, _query.Token);
        }
        var next = Item == null ? new MonitoringFrame(Minutes, new(), null) : _data.Read(Item, Minutes);
        var tape = next.Tape;
        var redraw = _dirty || next.Research != _frame.Research || tape.Latest != _frame.Tape.Latest ||
            tape.Book?.ReceivedAtUtc != _frame.Tape.Book?.ReceivedAtUtc || tape.Status != _frame.Tape.Status ||
            tape.BookStatus != _frame.Tape.BookStatus || tape.Session != _frame.Tape.Session;
        if (peer?.Id != _queryPeer || peer != null && now >= _peerDue)
        {
            _peerQuery?.Cancel();
            _peerQuery?.Dispose();
            _peerQuery = null;
            _queryPeer = peer?.Id;
            if (peer != null && !IsPreview)
            {
                _peerQuery = CancellationTokenSource.CreateLinkedTokenSource(token);
                _peerDue = now.AddMinutes(5);
                _ = LoadPeerAsync(peer, _peerQuery.Token);
            }
        }
        if (Item != null && peer != null)
        {
            var near = string.CompareOrdinal(Item.ContractMonth, peer.ContractMonth) <= 0 ? Item : peer;
            var far = near == Item ? peer : Item;
            var c = _data.Tape.Compare(near, far);
            Comparison = $"{far.Symbol} − {near.Symbol}  {Value(c.CalendarSpread)}  ·  원월물 비중 {Value(c.FarVolumePercent, "%")}" +
                $"  ·  5분 상관 {Value(c.Correlation)} ({c.Samples}쌍)  {Time(c.AtUtc)}";
            redraw = true;
        }
        else Comparison = "";
        if (!_dirty && redraw && tape.Candles.LastOrDefault(c => c.Complete) is { } closed &&
            closed.AtUtc != _frame.Tape.Candles.LastOrDefault(c => c.Complete)?.AtUtc)
            AddChange(closed.AtUtc, "완성봉", $"{Interval}  종가 {Value(closed.Close)}  거래량 {closed.Volume:N0}");
        if (next.Research != _frame.Research && next.Research?.SectorOptions is { Length: > 0 } options)
        {
            _loading = true;
            Sectors = [new("", "자동 업종", null, null, 0, false), ..options];
            _sector = Sectors.FirstOrDefault(x => x.Code == _sector?.Code) ?? Sectors[0];
            OnPropertyChanged(nameof(Sectors));
            OnPropertyChanged(nameof(Sector));
            _loading = false;
        }
        _frame = next;
        if (redraw) Draw(peer);
    }

    internal void MarkDelayed() => Status = "갱신 지연 · 이전 수신 시각 확인";

    private void Draw(SupervisorInstrument? peer = null)
    {
        var pins = _history.Where(x => x.InstrumentId == Item?.Id && x.AccountKey == Account?.Key).ToArray();
        Plot = MonitoringPlot.Create(this, _frame, pins, peer == null ? null : _data.Tape.Read(peer, Minutes), _stored, _publishedFrame);
        _dirty = false;
        foreach (var name in new[] { nameof(Price), nameof(PriceTitle), nameof(PriceTime), nameof(Metric), nameof(TapeStatus), nameof(ReadStatus), nameof(TradingStatus),
            nameof(MarketSummary), nameof(Details), nameof(After), nameof(Invalidation) }) OnPropertyChanged(name);
    }

    private void AddChange(DateTimeOffset at, string kind, string text)
    {
        _changes.Insert(0, new(at, Market, Target, kind, text));
        if (_changes.Count > 40) _changes.RemoveAt(40);
    }

    internal IEnumerable<MonitoringEvent> Timeline => _history.Select(x => new MonitoringEvent(x.PublishedAtUtc,
        Market, $"{x.Instrument.DisplayLabel} {x.ContractMonth} · {x.AccountAlias}", "AI 발표", $"{x.DirectionLabel}  {x.Summary}", x))
        .Concat(_changes)
        .Concat(Frozen ? [] : _journal.Events(Market).Select(x => new MonitoringEvent(x.AtUtc, Market,
            x.InstrumentId + (x.AccountKey.Length >= 6 ? " · 계좌 " + x.AccountKey[..6] : ""), x.Kind, x.Text)))
        .Concat(_history.Where(x => x.ExpiresAtUtc <= _now).Select(x => new MonitoringEvent(x.ExpiresAtUtc,
            Market, $"{x.Instrument.DisplayLabel} · {x.AccountAlias}", "만료", x.DirectionLabel, x)));
}
