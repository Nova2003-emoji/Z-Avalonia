using Avalonia.Controls;
using ZCode.ViewModels.Interaction;

namespace ZCode.App.Views;

public partial class PermissionWindow : Window
{
    public PermissionWindow()
    {
        InitializeComponent();
    }

    public PermissionWindow(PermissionDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.Completed += _ => Close();
    }
}
