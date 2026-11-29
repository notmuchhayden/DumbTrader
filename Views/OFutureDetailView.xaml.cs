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
            Unloaded += (_, _) =>
            {
                CandidateManagement.CancelGeneration();
                (DataContext as System.IDisposable)?.Dispose();
            };
        }
    }
}
