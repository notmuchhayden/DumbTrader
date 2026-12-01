using System.Windows;
using System.Windows.Controls;
using DumbTrader.Models;
using DumbTrader.Services;
using DumbTrader.ViewModels;

namespace DumbTrader.Views;

internal partial class EvolutionReplayWindow : Window
{
    private sealed record Choice(StrategyCandidate Candidate, string Label);
    private readonly StrategyCandidateRepository _repository;
    private StrategySnapshot? _snapshot;
    private IReadOnlyList<StrategyReplayWindow> _replays = [];
    private int _selection;

    internal EvolutionReplayWindow(StrategyCandidateRepository repository, StrategyInstrument instrument)
    {
        InitializeComponent();
        _repository = repository;
        Title = $"{instrument.ContractName ?? instrument.Symbol} · 후보 백테스트 차트";
        Loaded += async (_, _) =>
        {
            try
            {
                var options = await Task.Run(() => repository.List(instrument.Market, instrument.Symbol)
                    .Where(item => item.Evaluation is { Windows.Count: > 0 })
                    .Select(item => new Choice(item,
                        $"{item.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  {item.CodeFileName ?? item.Id.ToString("N")}"))
                    .ToArray());
                if (!IsVisible) return;
                Candidates.ItemsSource = options;
                if (options.Length == 0) Status.Text = "이 종목에서 완료된 후보 백테스트가 없습니다.";
                else Candidates.SelectedIndex = 0;
            }
            catch (Exception ex) { Status.Text = ex.Message; }
        };
        Closed += (_, _) => _selection++;
    }

    private async void CandidateChanged(object sender, SelectionChangedEventArgs e)
    {
        var selection = ++_selection;
        _snapshot = null;
        _replays = [];
        Windows.ItemsSource = null;
        Chart.Data = null;
        if (Candidates.SelectedItem is not Choice choice) return;
        Status.Text = "평가 기록을 읽는 중입니다.";
        try
        {
            var (replays, snapshot) = await Task.Run(() =>
            {
                var windows = _repository.ReadEvaluationReplay(choice.Candidate.Id);
                return (windows, windows.Count > 0 ? _repository.ReadSnapshot(choice.Candidate.Id) : null);
            });
            if (selection != _selection) return;
            if (snapshot is null)
            {
                Status.Text = "이 후보의 백테스트에 저장된 봉별 판단 기록이 없습니다.";
                return;
            }
            _snapshot = snapshot;
            _replays = replays;
            Windows.ItemsSource = choice.Candidate.Evaluation!.Windows;
            Windows.SelectedIndex = Windows.Items.Count - 1;
        }
        catch (Exception ex)
        {
            if (selection == _selection) Status.Text = ex.Message;
        }
    }

    private void WindowChanged(object sender, SelectionChangedEventArgs e)
    {
        Chart.Data = null;
        if (_snapshot is null || Candidates.SelectedItem is not Choice choice || Windows.SelectedItem is not StrategyWindow window)
            return;
        try
        {
            var replay = _replays.Single(w => w.Name == window.Name);
            Chart.Data = EvolutionChartDataAdapter.Create(choice.Candidate, _snapshot, window, replay);
            Status.Text = $"{window.From:g} ~ {window.Through:g} · {window.Bars:N0}봉 · 진입 {window.Candidate.Entries}회 · 청산 {window.Candidate.Trades}회";
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
