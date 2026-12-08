using System.Reflection;
using System.Windows;

namespace DumbTrader.Views
{
    public partial class AboutWindow : Window
    {
        public AboutWindow()
        {
            InitializeComponent();
            ApplyAssemblyMetadata();
        }

        private void ApplyAssemblyMetadata()
        {
            var assembly = typeof(App).Assembly;
            var product = assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
            if (!string.IsNullOrWhiteSpace(product))
                ProductText.Text = product;

            var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var version = !string.IsNullOrWhiteSpace(infoVersion)
                ? infoVersion.Split('+')[0]
                : assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            VersionText.Text = $"Version {version}";

            var copyright = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
            if (!string.IsNullOrWhiteSpace(copyright))
                CopyrightText.Text = copyright;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
