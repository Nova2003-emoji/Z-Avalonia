using Avalonia.Controls;
using Avalonia.Threading;
using ZCode.ViewModels.Interaction;

namespace ZCode.App.Views;

public partial class AskUserWindow : Window
{
    public AskUserWindow()
    {
        InitializeComponent();
    }

    public AskUserWindow(AskUserViewModel viewModel) : this()
    {
        DataContext = viewModel;
        viewModel.Completed += _ => Close();
        Opened += (_, _) =>
        {
            // Focus the free-form box so the IME candidate window anchors correctly.
            Dispatcher.UIThread.Post(() => AnswerBox.Focus(), DispatcherPriority.Input);
        };
    }
}
