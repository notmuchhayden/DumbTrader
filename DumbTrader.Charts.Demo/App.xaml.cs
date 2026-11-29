using System.IO;
using System.Windows;

namespace DumbTrader.Charts.Demo;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 2 && e.Args[0] is "--verify" or "--benchmark")
        {
            var directory = Directory.CreateDirectory(e.Args[1]).FullName;
            try
            {
                var result = e.Args[0] == "--verify" ? ChartVerification.Run(directory) : ChartVerification.Benchmark();
                File.WriteAllText(Path.Combine(directory, "result.txt"), result);
                Shutdown();
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(directory, "result.txt"), ex.ToString());
                Shutdown(1);
            }
            return;
        }
        new MainWindow().Show();
    }
}
