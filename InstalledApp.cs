using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace SysCenter.Models;

public class InstalledApp : INotifyPropertyChanged
{
    private ImageSource _icon;

    public string Name { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string Version { get; set; } = "";
    public string InstallLocation { get; set; } = "";
    public string UninstallString { get; set; } = "";
    public string QuietUninstallString { get; set; } = "";
    public string RegistryKeyPath { get; set; } = "";
    public int EstimatedSizeKb { get; set; }
    public bool IsGame { get; set; }

    internal IntPtr IconHandle { get; set; }

    public ImageSource Icon
    {
        get => _icon;
        set
        {
            _icon = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IconVisibility));
            OnPropertyChanged(nameof(PlaceholderVisibility));
        }
    }

    public Visibility IconVisibility => Icon == null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlaceholderVisibility => Icon == null ? Visibility.Visible : Visibility.Collapsed;

    public string InitialLetter =>
        string.IsNullOrWhiteSpace(Name) ? "?" : Name.Trim().Substring(0, 1).ToUpper();

    public string Subtitle
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Publisher)) parts.Add(Publisher.Trim());
            if (!string.IsNullOrWhiteSpace(Version)) parts.Add("v" + Version.Trim());
            return string.Join(" • ", parts);
        }
    }

    public string SizeText =>
        EstimatedSizeKb > 0 ? SizeFormat.Format(EstimatedSizeKb * 1024L) : "";

    public event PropertyChangedEventHandler PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}