using System.Windows.Controls;

namespace SubFloat.App.Features.Overview;

/// <summary>Overview page displaying live status, quick controls, and fixed-width tabular latency metrics.</summary>
public partial class OverviewView : UserControl
{
    public OverviewView(OverviewViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        DataContext = viewModel;
        InitializeComponent();
    }
}
