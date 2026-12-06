using System.Windows.Controls;

namespace SubFloat.App.Features.ModelManager;

public partial class ModelManagerView : UserControl
{
    public ModelManagerView(ModelManagerViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
    }
}
