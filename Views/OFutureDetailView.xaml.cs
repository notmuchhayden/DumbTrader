using System.Windows.Controls;
using System.Windows.Data;
using DumbTrader.ViewModels;

namespace DumbTrader.Views
{
    public partial class OFutureDetailView : UserControl
    {
        public OFutureDetailView()
        {
            InitializeComponent();
            CandidateManagement.SetBinding(StrategyEvolutionView.InstrumentProperty,
                new Binding($"DataContext.{nameof(OFutureDetailViewModel.CandidateInstrument)}") { Source = this });
            ResearchDetails.SetBinding(InstrumentResearchPanel.InstrumentProperty,
                new Binding($"DataContext.{nameof(OFutureDetailViewModel.SelectedOFutureContract)}") { Source = this });
            CandidateManagement.StrategySaved += file =>
            {
                if (DataContext is OFutureDetailViewModel detail)
                    detail.StrategyViewModel.AddMainStrategyFile(System.IO.Path.GetFileName(file.Path));
            };
            Unloaded += (_, _) =>
            {
                CandidateManagement.CancelGeneration();
                (DataContext as System.IDisposable)?.Dispose();
            };
        }
    }
}
