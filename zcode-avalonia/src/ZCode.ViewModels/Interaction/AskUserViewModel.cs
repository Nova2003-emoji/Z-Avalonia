using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;

namespace ZCode.ViewModels.Interaction;

/// <summary>
/// AskUserQuestion dialog. Supports either fixed choices or a free-form answer; the free-form
/// field lives in the dialog window's TextBox (IME-safe, never a Flyout).
/// </summary>
public sealed partial class AskUserViewModel : ObservableObject
{
    public AskUserViewModel(PermissionRequest request, string? questionId = null)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        QuestionId = questionId ?? "answer";
        Options = request.Options;
        SelectedOption = Options.FirstOrDefault();
    }

    public PermissionRequest Request { get; }

    public string QuestionId { get; }

    public IReadOnlyList<PermissionOption> Options { get; }

    public string Question => Request.Question ?? "请补充信息";

    public bool HasOptions => Options.Count > 0;

    [ObservableProperty]
    public partial PermissionOption? SelectedOption { get; set; }

    [ObservableProperty]
    public partial string FreeText { get; set; } = string.Empty;

    public InteractionDecision? Decision { get; private set; }

    public event Action<AskUserViewModel>? Completed;

    public bool CanSubmit => !string.IsNullOrWhiteSpace(FreeText) || SelectedOption is not null;

    partial void OnFreeTextChanged(string value) => OnPropertyChanged(nameof(CanSubmit));

    [RelayCommand]
    private void Submit()
    {
        Dictionary<string, string> answers;
        if (!string.IsNullOrWhiteSpace(FreeText))
        {
            answers = new Dictionary<string, string>(StringComparer.Ordinal) { [QuestionId] = FreeText.Trim() };
        }
        else if (SelectedOption is { } option)
        {
            answers = new Dictionary<string, string>(StringComparer.Ordinal) { [QuestionId] = option.OptionId };
        }
        else
        {
            return;
        }

        Decision = new InteractionDecision(Request.Id, PermissionKind.UserInput, null, answers);
        Completed?.Invoke(this);
    }

    [RelayCommand]
    private void Cancel() => Dismiss();

    /// <summary>Close-without-answer (Esc / inline card answered elsewhere).</summary>
    public void Dismiss() => Decision = null;
}
