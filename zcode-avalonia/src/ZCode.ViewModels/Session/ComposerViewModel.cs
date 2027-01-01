using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;

namespace ZCode.ViewModels.Session;

/// <summary>
/// Composer state. IME rules (architecture §6.3/§6.5):
/// Enter submits only when the platform layer says no composition is in progress;
/// Shift+Enter inserts a newline. <see cref="IsComposing"/> is driven by the view so this type
/// stays Avalonia-free and the guard can be tested.
/// <para>
/// Model/mode switching is session-scoped: the shell answers <see cref="ModelSelected"/> with
/// <c>model.select {sessionId, providerId, modelId}</c> and <see cref="ModeChanged"/> with
/// <c>session.set {sessionId, mode}</c>.
/// </para>
/// </summary>
public sealed partial class ComposerViewModel : ObservableObject
{
    public const int MaxLength = 200_000;

    /// <summary>Submission modes the agent accepts on <c>session.set</c>.</summary>
    public static readonly string[] Modes = ["plan", "guarded", "build", "yolo"];

    private bool _suppressSelection;
    private bool _suppressCompletion;
    private int _caretIndex = -1;

    /// <summary>Raised after accepting a candidate so the view can place the caret right after the insertion.</summary>
    public event Action<int>? CaretMoveRequested;
    private ModelDescriptor? _confirmedModel;
    private string? _confirmedReasoningLevel;
    private string? _confirmedMode;
    private readonly ISessionGoalService? _goals;
    private readonly Func<string?> _sessionId;
    private readonly Func<string?> _workspacePath;
    private long _predictionRevision;
    private readonly Dictionary<string, SessionQueueState> _queuesBySession = new(StringComparer.Ordinal);
    private string? _activeQueueSessionId;

    private sealed class SessionQueueState
    {
        public List<QueuedMessageViewModel> Items { get; } = [];
        public bool IsPaused { get; set; }
        public string? PauseReason { get; set; }
    }

    public ComposerViewModel(Func<string?>? sessionId = null, Func<string?>? workspacePath = null,
        ISessionGoalService? goals = null)
    {
        _sessionId = sessionId ?? (() => null);
        _workspacePath = workspacePath ?? (() => null);
        _goals = goals;
    }

    [ObservableProperty]
    public partial string Text { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsComposing { get; set; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string Placeholder { get; set; } = "输入消息，/ 命令，@ 引用文件（Enter 发送 · Shift+Enter 换行）";

    [ObservableProperty]
    public partial ModelDescriptor? SelectedModel { get; set; }

    [ObservableProperty]
    public partial string Mode { get; set; } = "build";

    [ObservableProperty]
    public partial bool IsModelSwitching { get; set; }

    public ObservableCollection<string> AvailableReasoningLevels { get; } = [];

    public ObservableCollection<ReasoningLevelOptionViewModel> ReasoningLevelOptions { get; } = [];

    [ObservableProperty]
    public partial string? SelectedReasoningLevel { get; set; }

    [ObservableProperty]
    public partial bool IsReasoningMenuOpen { get; set; }

    public bool HasReasoningLevels => AvailableReasoningLevels.Count > 0;

    public string ReasoningLevelLabel => FormatReasoningLevel(SelectedReasoningLevel);

    public string ReasoningLevelTooltip => AppStrings.IsEnglish
        ? $"Reasoning effort: {ReasoningLevelLabel} · Click to choose"
        : $"思考深度：{ReasoningLevelLabel} · 点击选择";

    public ObservableCollection<ModelDescriptor> Models { get; } = [];

    public ObservableCollection<ModelDescriptor> FilteredModels { get; } = [];

    [ObservableProperty]
    public partial string ModelSearchQuery { get; set; } = string.Empty;

    public bool HasModelSearchQuery => !string.IsNullOrWhiteSpace(ModelSearchQuery);

    [RelayCommand]
    private void ClearModelSearch() => ModelSearchQuery = string.Empty;

    partial void OnModelSearchQueryChanged(string value)
    {
        OnPropertyChanged(nameof(HasModelSearchQuery));
        RebuildFilteredModels();
    }

    private void RebuildFilteredModels()
    {
        var prevSuppress = _suppressSelection;
        var keep = SelectedModel;
        _suppressSelection = true;
        try
        {
            var query = ModelSearchQuery.Trim();
            FilteredModels.Clear();
            foreach (var model in Models)
            {
                if (query.Length == 0 ||
                    model.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    model.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    model.ProviderDisplayLabel.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    model.ProviderId.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    FilteredModels.Add(model);
                }
            }
            if (keep is not null && !Equals(SelectedModel, keep))
            {
                SelectedModel = keep;
            }
        }
        finally
        {
            _suppressSelection = prevSuppress;
        }
    }

    /// <summary>
    /// Inline `/` and `@` candidate list (never a Flyout: a Chinese IME preedit inside a Flyout
    /// loses focus on Linux/Windows and the candidate panel must stay in the main window).
    /// The view keeps focus in the composer; Up/Down/Tab/Enter are routed here.
    /// </summary>
    public ObservableCollection<ComposerCandidateViewModel> Candidates { get; } = [];

    [ObservableProperty]
    public partial bool IsCandidateListOpen { get; set; }

    [ObservableProperty]
    public partial string CandidateTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ComposerCandidateViewModel? SelectedCandidate { get; set; }

    /// <summary>Top input-prediction suggestion (M6.4), shown inline above the composer.</summary>
    [ObservableProperty]
    public partial string PredictionText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PredictionStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PredictionDecision { get; set; } = string.Empty;

    public bool HasPrediction => !string.IsNullOrWhiteSpace(PredictionText);

    /// <summary>True when the prediction status line has anything to say (visible feedback).</summary>
    public bool HasPredictionStatus => !string.IsNullOrWhiteSpace(PredictionStatus);

    /// <summary>M7.2: the compact `/goal` banner is folded into the composer's top strip.</summary>
    [ObservableProperty]
    public partial bool IsGoalEditorOpen { get; set; }

    [ObservableProperty]
    public partial bool IsModeMenuOpen { get; set; }

    /// <summary>Raised on every text change that leaves a `/`/`@` token at the caret end.</summary>
    public event Action<ComposerCompletionRequest>? CompletionRequested;

    /// <summary>Raised when the inline candidate list must close (token gone / dismissed).</summary>
    public event Action? CompletionDismissed;

    public bool HasCandidates => IsCandidateListOpen && Candidates.Count > 0;

    /// <summary>Committed uploads waiting to ride the next <c>session.send</c>.</summary>
    public ObservableCollection<AttachmentRefDto> PendingAttachments { get; } = [];

    /// <summary>Per-session FIFO queue projection for the currently active session.</summary>
    public ObservableCollection<QueuedMessageViewModel> QueuedMessages { get; } = [];

    public int QueuedCount => QueuedMessages.Count;

    public bool HasQueuedMessages => QueuedMessages.Count > 0;

    public string QueueHeaderLabel => AppStrings.IsEnglish
        ? $"Send queue ({QueuedCount})"
        : $"待发送队列 ({QueuedCount})";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQueuePausedBadge))]
    public partial bool IsQueuePaused { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(QueuePausedLabel))]
    public partial string? QueuePauseReason { get; set; }

    public bool ShowQueuePausedBadge => HasQueuedMessages && IsQueuePaused;

    public string QueuePausedLabel => string.IsNullOrWhiteSpace(QueuePauseReason)
        ? "已暂停"
        : QueuePauseReason!;

    /// <summary>Last reasoning level confirmed by the backend for the active session.</summary>
    public string? ConfirmedReasoningLevel => _confirmedReasoningLevel;

    public bool HasAttachments => PendingAttachments.Count > 0;

    public int AttachmentCount => PendingAttachments.Count;

    public bool CanSend => IsEnabled && !IsComposing &&
        (!string.IsNullOrWhiteSpace(Text) || HasAttachments);

    public int Length => Text.Length;

    /// <summary>Right-aligned counter; the view centres it on the toolbar's baseline.</summary>
    public string LengthLabel => AppStrings.IsEnglish ? $"{Length} chars" : $"{Length} 字";

    /// <summary>Human-readable collaboration / permission mode label.</summary>
    public string ModeLabel => Mode switch
    {
        "plan" => AppStrings.Pick("计划模式", "Plan"),
        "guarded" or "edit" => AppStrings.Pick("变更前确认", "Ask before edits"),
        "yolo" => AppStrings.Pick("完全访问", "Full access"),
        "build" or "default" => AppStrings.Pick("自主模式", "Autonomous"),
        _ => string.IsNullOrWhiteSpace(Mode) ? AppStrings.Pick("自主模式", "Autonomous") : Mode,
    };

    public bool IsPlanMode => Mode == "plan";
    public bool IsGuardedMode => Mode is "guarded" or "edit";
    public bool IsBuildMode => Mode is "build" or "default" or "";
    public bool IsYoloMode => Mode == "yolo";

    public string ModeHint => AppStrings.IsEnglish
        ? $"Mode: {ModeLabel} · Click to switch collaboration & permission mode"
        : $"当前模式：{ModeLabel} · 点击选择协作与权限模式";

    /// <summary>Small glyph shown next to the mode label.</summary>
    public string ModeGlyph => Mode switch
    {
        "plan" => "◫",
        "guarded" or "edit" => "◇",
        "yolo" => "⚡",
        _ => "◆",
    };

    public string ModelLabel => SelectedModel is null
        ? AppStrings.Pick("模型", "Model")
        : SelectedModel.DisplayName;

    public void RefreshLocalizedLabels()
    {
        for (var i = 0; i < ReasoningLevelOptions.Count; i++)
        {
            var prev = ReasoningLevelOptions[i];
            ReasoningLevelOptions[i] = new ReasoningLevelOptionViewModel(
                prev.Level,
                FormatReasoningLevel(prev.Level),
                FormatReasoningLevelDescription(prev.Level))
            {
                IsSelected = prev.IsSelected,
            };
        }
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeHint));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(ReasoningLevelLabel));
        OnPropertyChanged(nameof(ReasoningLevelTooltip));
        OnPropertyChanged(nameof(QueueHeaderLabel));
        OnPropertyChanged(nameof(LengthLabel));
        OnPropertyChanged(nameof(Placeholder));
    }

    public string[] AvailableModes => Modes;

    /// <summary>Ask the agent for a completion of the current draft (empty draft is allowed).</summary>
    public async Task<InputPredictionResult?> RequestPredictionAsync(string? draft = null,
        CancellationToken ct = default)
    {
        if (_goals is null || _sessionId() is not { Length: > 0 } sessionId)
        {
            PredictionText = string.Empty;
            PredictionStatus = "输入预测不可用（无活动会话）";
            return null;
        }

        // Capture the revision (and session) BEFORE the await: a session switch or a newer request
        // bumps the revision, and this stale response must then be dropped instead of overwriting
        // the fresh composer state.
        var rev = ++_predictionRevision;
        var sid = sessionId;
        PredictionText = string.Empty;
        PredictionStatus = "正在预测下一句…";
        InputPredictionResult result;
        try
        {
            result = await _goals.PredictAsync(sessionId, rev,
                draft ?? Text, workspacePath: _workspacePath(), ct: ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (_predictionRevision != rev || !string.Equals(_sessionId(), sid, StringComparison.Ordinal))
                return null;
            PredictionStatus = "输入预测失败：" + ex.Message;
            return null;
        }

        if (_predictionRevision != rev || !string.Equals(_sessionId(), sid, StringComparison.Ordinal))
        {
            return null;
        }

        var top = (result.Candidates ?? [])
            .OrderByDescending(candidate => candidate.Confidence)
            .FirstOrDefault();
        PredictionText = top?.Text ?? string.Empty;
        PredictionDecision = result.Decision;
        PredictionStatus = string.IsNullOrEmpty(PredictionText)
            ? $"无建议（{result.Decision}）"
            : $"建议（{result.Decision}，{result.TopConfidence:0.00}）";
        return result;
    }

    /// <summary>Append the suggestion to the draft and clear the hint.</summary>
    public bool AcceptPrediction()
    {
        if (string.IsNullOrEmpty(PredictionText)) return false;
        Text = string.IsNullOrEmpty(Text) ? PredictionText : Text + PredictionText;
        PredictionText = string.Empty;
        PredictionStatus = "已采纳输入预测";
        return true;
    }

    public void DismissPrediction()
    {
        PredictionText = string.Empty;
        PredictionStatus = "已忽略输入预测";
    }

    /// <summary>
    /// Drop the inline prediction (on session switch / last-task delete) and invalidate any
    /// in-flight prediction request so its late response can never repopulate the composer.
    /// </summary>
    public void ClearPrediction()
    {
        _predictionRevision++;
        PredictionText = string.Empty;
        PredictionStatus = string.Empty;
        PredictionDecision = string.Empty;
    }

    /// <summary>Button glue for the shell (prediction never lives in a Flyout).</summary>
    [RelayCommand]
    private async Task PredictInputAsync() => await RequestPredictionAsync();

    [RelayCommand]
    private void AcceptSuggestion() => AcceptPrediction();

    [RelayCommand]
    private void DismissSuggestion() => DismissPrediction();

    [RelayCommand]
    private void RemoveAttachmentRef(AttachmentRefDto? attachment) => RemoveAttachment(attachment);

    /// <summary>Cycle through permission modes.</summary>
    [RelayCommand]
    private void CycleMode()
    {
        var index = Array.IndexOf(Modes, Mode);
        Mode = Modes[(index + 1 + Modes.Length) % Modes.Length];
    }

    [RelayCommand]
    private void ToggleModeMenu() => IsModeMenuOpen = !IsModeMenuOpen;

    [RelayCommand]
    private void CloseModeMenu() => IsModeMenuOpen = false;

    [RelayCommand]
    private void SelectMode(string? mode)
    {
        IsModeMenuOpen = false;
        if (string.IsNullOrWhiteSpace(mode)) return;
        Mode = mode;
    }

    /// <summary>Open/close the inline `/goal` editor in the composer's top strip.</summary>
    [RelayCommand]
    private void ToggleGoalEditor() => IsGoalEditorOpen = !IsGoalEditorOpen;

    public event Action<string>? SendRequested;

    /// <summary>Raised when the user picks a model (never during a programmatic load).</summary>
    public event Action<ModelDescriptor>? ModelSelected;

    /// <summary>Raised when the user cycles or selects a reasoning/thought level for the active model.</summary>
    public event Action<ModelDescriptor, string>? ReasoningLevelChanged;

    /// <summary>Raised when the user switches the submission mode.</summary>
    public event Action<string>? ModeChanged;

    partial void OnTextChanged(string value)
    {
        if (_caretIndex > value.Length) _caretIndex = value.Length;
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(Length));
        OnPropertyChanged(nameof(LengthLabel));
        UpdateCompletion();
    }

    /// <summary>Keep the completion parser aligned with the TextBox caret (negative = end of text).</summary>
    public void UpdateCaretIndex(int caretIndex)
    {
        var clamped = caretIndex < 0 ? -1 : Math.Clamp(caretIndex, 0, Text.Length);
        if (_caretIndex == clamped) return;
        _caretIndex = clamped;
        UpdateCompletion();
    }

    partial void OnPredictionTextChanged(string value) => OnPropertyChanged(nameof(HasPrediction));

    partial void OnPredictionStatusChanged(string value) => OnPropertyChanged(nameof(HasPredictionStatus));

    partial void OnIsComposingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        // A composition start must not fight the inline completion list: close it and let the IME
        // own the keyboard until the preedit commits.
        if (value) DismissCandidates();
    }

    partial void OnIsEnabledChanged(bool value) => OnPropertyChanged(nameof(CanSend));

    partial void OnSelectedModelChanged(ModelDescriptor? value)
    {
        OnPropertyChanged(nameof(ModelLabel));
        SyncReasoningLevelsFromModel(value);
        if (_suppressSelection || value is null) return;
        ModelSelected?.Invoke(value);
    }

    partial void OnSelectedReasoningLevelChanged(string? value)
    {
        OnPropertyChanged(nameof(ReasoningLevelLabel));
        OnPropertyChanged(nameof(ReasoningLevelTooltip));
        UpdateReasoningLevelSelection(value);
        if (_suppressSelection || SelectedModel is null || string.IsNullOrWhiteSpace(value)) return;
        ReasoningLevelChanged?.Invoke(SelectedModel, value);
    }

    [RelayCommand]
    public void ToggleReasoningMenu()
    {
        if (!HasReasoningLevels) return;
        IsReasoningMenuOpen = !IsReasoningMenuOpen;
    }

    [RelayCommand]
    public void SelectReasoningLevel(string? level)
    {
        IsReasoningMenuOpen = false;
        if (string.IsNullOrWhiteSpace(level) || !AvailableReasoningLevels.Contains(level)) return;
        SelectedReasoningLevel = level;
    }

    [RelayCommand]
    public void CycleReasoningLevel()
    {
        if (AvailableReasoningLevels.Count == 0 || SelectedModel is null) return;
        var idx = SelectedReasoningLevel is null ? -1 : AvailableReasoningLevels.IndexOf(SelectedReasoningLevel);
        var next = AvailableReasoningLevels[(idx + 1) % AvailableReasoningLevels.Count];
        SelectedReasoningLevel = next;
    }

    private void SyncReasoningLevelsFromModel(ModelDescriptor? model)
    {
        var prevSuppress = _suppressSelection;
        _suppressSelection = true;
        try
        {
            IsReasoningMenuOpen = false;
            AvailableReasoningLevels.Clear();
            ReasoningLevelOptions.Clear();
            if (model?.ReasoningLevels is { Count: > 0 } levels)
            {
                foreach (var lv in levels)
                {
                    if (!string.IsNullOrWhiteSpace(lv) && !AvailableReasoningLevels.Contains(lv))
                    {
                        AvailableReasoningLevels.Add(lv);
                        ReasoningLevelOptions.Add(new ReasoningLevelOptionViewModel(
                            lv,
                            FormatReasoningLevel(lv),
                            FormatReasoningLevelDescription(lv)));
                    }
                }
            }

            if (AvailableReasoningLevels.Count > 0)
            {
                var preferred = model?.CurrentReasoningLevel;
                SelectedReasoningLevel = !string.IsNullOrWhiteSpace(preferred) && AvailableReasoningLevels.Contains(preferred)
                    ? preferred
                    : AvailableReasoningLevels[^1];
            }
            else
            {
                SelectedReasoningLevel = null;
            }
            _confirmedReasoningLevel = SelectedReasoningLevel;
            UpdateReasoningLevelSelection(SelectedReasoningLevel);
            OnPropertyChanged(nameof(HasReasoningLevels));
            OnPropertyChanged(nameof(ReasoningLevelLabel));
            OnPropertyChanged(nameof(ReasoningLevelTooltip));
        }
        finally
        {
            _suppressSelection = prevSuppress;
        }
    }

    private void UpdateReasoningLevelSelection(string? activeLevel)
    {
        foreach (var opt in ReasoningLevelOptions)
        {
            opt.IsSelected = !string.IsNullOrWhiteSpace(activeLevel) &&
                             string.Equals(opt.Level, activeLevel, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string FormatReasoningLevel(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "disabled" or "none" or "off" => AppStrings.Pick("关闭", "Off"),
        "enabled" => AppStrings.Pick("开启", "On"),
        "minimal" => AppStrings.Pick("极简", "Minimal"),
        "low" => AppStrings.Pick("低", "Low"),
        "medium" => AppStrings.Pick("中", "Medium"),
        "high" => AppStrings.Pick("高", "High"),
        "max" or "xhigh" => AppStrings.Pick("最大", "Max"),
        null or "" => AppStrings.Pick("默认", "Default"),
        _ => level!,
    };

    public static string FormatReasoningLevelDescription(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "disabled" or "none" or "off" => AppStrings.Pick("直接回复，不启用深度推理。", "Reply directly without extended reasoning."),
        "enabled" => AppStrings.Pick("启用模型推理过程。", "Enable model reasoning."),
        "minimal" => AppStrings.Pick("轻量思考，最快响应。", "Light reasoning for fastest replies."),
        "low" => AppStrings.Pick("简短推理，适合常规问题。", "Brief reasoning for everyday tasks."),
        "medium" => AppStrings.Pick("平衡推理深度与响应速度。", "Balanced depth and speed."),
        "high" => AppStrings.Pick("深度思考，适合复杂任务。", "Deep reasoning for complex work."),
        "max" or "xhigh" => AppStrings.Pick("充分推理，追求最高质量。", "Maximum reasoning for hardest problems."),
        _ => AppStrings.Pick("使用该思考深度档位。", "Use this reasoning level."),
    };

    partial void OnModeChanged(string value)
    {
        OnPropertyChanged(nameof(ModeLabel));
        OnPropertyChanged(nameof(ModeHint));
        OnPropertyChanged(nameof(ModeGlyph));
        OnPropertyChanged(nameof(IsPlanMode));
        OnPropertyChanged(nameof(IsGuardedMode));
        OnPropertyChanged(nameof(IsBuildMode));
        OnPropertyChanged(nameof(IsYoloMode));
        if (_suppressSelection || string.IsNullOrWhiteSpace(value)) return;
        ModeChanged?.Invoke(value);
    }

    /// <summary>Replace the catalog without echoing a <c>model.select</c>.</summary>
    public void SetModels(IReadOnlyList<ModelDescriptor> models, string? currentModel = null)
    {
        _suppressSelection = true;
        try
        {
            Models.Clear();
            foreach (var model in models) Models.Add(model);
            RebuildFilteredModels();
            var selected = models.FirstOrDefault(model => model.Selected)
                           ?? (currentModel is null
                               ? null
                               : models.FirstOrDefault(model =>
                                   string.Equals($"{model.ProviderId}/{model.ModelId}", currentModel,
                                       StringComparison.Ordinal)));
            SelectedModel = selected ?? models.FirstOrDefault();
            _confirmedModel = SelectedModel;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    /// <summary>Set the mode from state (snapshot <c>config.mode</c>) without emitting an RPC.</summary>
    public void SetMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        _suppressSelection = true;
        try
        {
            Mode = mode;
            _confirmedMode = mode;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    /// <summary>The agent accepted the switch: the current selection becomes the fallback.</summary>
    public void ConfirmModelSelection()
    {
        _confirmedModel = SelectedModel;
        _confirmedReasoningLevel = SelectedReasoningLevel;
    }

    public void RevertReasoningLevel()
    {
        _suppressSelection = true;
        try
        {
            SelectedReasoningLevel = _confirmedReasoningLevel;
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    /// <summary>The switch failed: show the model the session really uses again (no RPC echo).</summary>
    public void RevertModelSelection()
    {
        var savedReasoning = _confirmedReasoningLevel;
        _suppressSelection = true;
        try
        {
            SelectedModel = _confirmedModel;
            if (!string.IsNullOrWhiteSpace(savedReasoning) && AvailableReasoningLevels.Contains(savedReasoning))
            {
                SelectedReasoningLevel = savedReasoning;
                _confirmedReasoningLevel = savedReasoning;
            }
        }
        finally
        {
            _suppressSelection = false;
        }
    }

    public void ConfirmMode() => _confirmedMode = Mode;

    public void RevertMode()
    {
        if (string.IsNullOrWhiteSpace(_confirmedMode)) return;
        SetMode(_confirmedMode);
    }

    /// <summary>
    /// Restore a reasoning level into the composer draft (e.g. when editing a queued item) without
    /// emitting an immediate <c>model.select</c> RPC.
    /// </summary>
    public void RestoreReasoningLevel(string? level)
    {
        if (string.IsNullOrWhiteSpace(level)) return;
        if (AvailableReasoningLevels.Count > 0 && !AvailableReasoningLevels.Contains(level)) return;

        var prevSuppress = _suppressSelection;
        _suppressSelection = true;
        try
        {
            SelectedReasoningLevel = level;
        }
        finally
        {
            _suppressSelection = prevSuppress;
        }
    }

    /// <summary>Update the confirmed reasoning level after a queued item's level was applied on dispatch.</summary>
    public void SetReasoningLevelConfirmed(string? level)
    {
        if (string.IsNullOrWhiteSpace(level)) return;
        var prevSuppress = _suppressSelection;
        _suppressSelection = true;
        try
        {
            SelectedReasoningLevel = level;
            _confirmedReasoningLevel = level;
        }
        finally
        {
            _suppressSelection = prevSuppress;
        }
    }

    // ── Per-session Input Queue ────────────────────────────────────────────────────────────

    /// <summary>Upper bound on queued messages per session to prevent unbounded memory growth.</summary>
    public const int MaxQueuedMessagesPerSession = 50;

    private string? ResolveActiveQueueSessionId() =>
        !string.IsNullOrWhiteSpace(_activeQueueSessionId)
            ? _activeQueueSessionId
            : _sessionId();

    /// <summary>True when <paramref name="sessionId"/> has capacity for another queued message.</summary>
    public bool CanEnqueueForSession(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && GetQueuedCount(sessionId) < MaxQueuedMessagesPerSession;

    /// <summary>Switch the visible queue projection to <paramref name="sessionId"/> without losing other sessions' queues.</summary>
    public void SyncActiveSession(string? sessionId)
    {
        _activeQueueSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId;
        SyncActiveQueueProjection();
    }

    /// <summary>Capture the current composer draft (text, cloned attachments, reasoning level) and enqueue it for the active session.</summary>
    public QueuedMessageViewModel? EnqueueCurrentInput(string? sessionId = null)
    {
        var targetSessionId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : ResolveActiveQueueSessionId();
        if (string.IsNullOrWhiteSpace(targetSessionId) || !CanSend) return null;
        if (!CanEnqueueForSession(targetSessionId)) return null;

        var text = Text.Trim();
        var attachments = PendingAttachments.ToArray();
        if (text.Length == 0 && attachments.Length == 0) return null;

        var reasoningLevel = SelectedReasoningLevel;
        Text = string.Empty;
        ClearAttachments();

        return EnqueueMessage(targetSessionId, text, attachments, reasoningLevel);
    }

    /// <summary>Append an immutable queued message snapshot to <paramref name="sessionId"/>'s queue.</summary>
    public QueuedMessageViewModel EnqueueMessage(
        string sessionId,
        string text,
        IReadOnlyList<AttachmentRefDto>? attachments = null,
        string? reasoningLevel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var trimmed = (text ?? string.Empty).Trim();
        var hasAttachments = attachments is { Count: > 0 };
        if (trimmed.Length == 0 && !hasAttachments)
        {
            throw new ArgumentException("text or an attachment is required", nameof(text));
        }

        if (!_queuesBySession.TryGetValue(sessionId, out var state))
        {
            state = new SessionQueueState();
            _queuesBySession[sessionId] = state;
        }

        if (state.Items.Count >= MaxQueuedMessagesPerSession)
        {
            throw new InvalidOperationException($"Queue limit ({MaxQueuedMessagesPerSession}) reached for session '{sessionId}'.");
        }

        var item = new QueuedMessageViewModel(sessionId, trimmed, attachments, reasoningLevel);
        state.Items.Add(item);
        RefreshOrderIndices(state.Items);

        if (IsActiveQueueSession(sessionId))
        {
            _activeQueueSessionId = sessionId;
            SyncActiveQueueProjection();
        }

        return item;
    }

    /// <summary>FIFO dequeue from <paramref name="sessionId"/>'s queue.</summary>
    public bool TryDequeueForSession(string sessionId, out QueuedMessageViewModel item)
    {
        item = null!;
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        if (!_queuesBySession.TryGetValue(sessionId, out var state) || state.Items.Count == 0) return false;

        item = state.Items[0];
        state.Items.RemoveAt(0);
        if (state.Items.Count == 0)
        {
            state.IsPaused = false;
            state.PauseReason = null;
            _queuesBySession.Remove(sessionId);
        }
        else
        {
            RefreshOrderIndices(state.Items);
        }

        if (IsActiveQueueSession(sessionId))
        {
            SyncActiveQueueProjection();
        }

        return true;
    }

    /// <summary>Put a previously dequeued item back at the front of its session queue (e.g. on send failure).</summary>
    public void RequeueAtFront(QueuedMessageViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!_queuesBySession.TryGetValue(item.SessionId, out var state))
        {
            state = new SessionQueueState();
            _queuesBySession[item.SessionId] = state;
        }

        state.Items.Insert(0, item);
        RefreshOrderIndices(state.Items);

        if (IsActiveQueueSession(item.SessionId))
        {
            SyncActiveQueueProjection();
        }
    }

    /// <summary>Pause automatic FIFO dispatch for <paramref name="sessionId"/> without discarding queued items.</summary>
    public void PauseQueue(string sessionId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (!_queuesBySession.TryGetValue(sessionId, out var state) || state.Items.Count == 0) return;

        state.IsPaused = true;
        state.PauseReason = string.IsNullOrWhiteSpace(reason) ? "已暂停" : reason.Trim();

        if (IsActiveQueueSession(sessionId))
        {
            SyncActiveQueueProjection();
        }
    }

    /// <summary>Clear the paused state for <paramref name="sessionId"/>.</summary>
    public void ResumeQueue(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        if (!_queuesBySession.TryGetValue(sessionId, out var state)) return;

        state.IsPaused = false;
        state.PauseReason = null;

        if (IsActiveQueueSession(sessionId))
        {
            SyncActiveQueueProjection();
        }
    }

    public bool IsSessionQueuePaused(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        _queuesBySession.TryGetValue(sessionId, out var state) &&
        state.IsPaused;

    public int GetQueuedCount(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        _queuesBySession.TryGetValue(sessionId, out var state)
            ? state.Items.Count
            : 0;

    /// <summary>Move a queued item up by one position toward the front of its session queue.</summary>
    public bool MoveQueuedMessageUp(QueuedMessageViewModel? item)
    {
        if (item is null) return false;
        if (!_queuesBySession.TryGetValue(item.SessionId, out var state)) return false;

        var index = state.Items.IndexOf(item);
        if (index <= 0) return false;

        state.Items.RemoveAt(index);
        state.Items.Insert(index - 1, item);
        RefreshOrderIndices(state.Items);

        if (IsActiveQueueSession(item.SessionId))
        {
            SyncActiveQueueProjection();
        }

        return true;
    }

    /// <summary>Remove a single queued item from its session queue.</summary>
    public bool RemoveQueuedMessage(QueuedMessageViewModel? item)
    {
        if (item is null) return false;
        if (!_queuesBySession.TryGetValue(item.SessionId, out var state)) return false;

        if (!state.Items.Remove(item)) return false;

        if (state.Items.Count == 0)
        {
            state.IsPaused = false;
            state.PauseReason = null;
            _queuesBySession.Remove(item.SessionId);
        }
        else
        {
            RefreshOrderIndices(state.Items);
        }

        if (IsActiveQueueSession(item.SessionId))
        {
            SyncActiveQueueProjection();
        }

        return true;
    }

    /// <summary>
    /// Move a queued item back into the composer input, restoring its text, cloned attachments,
    /// and reasoning level, and removing it from the queue. If the composer already contains an
    /// unsent draft, swap it back into the same queue slot so no draft content is silently lost.
    /// </summary>
    public bool EditQueuedMessage(QueuedMessageViewModel? item)
    {
        if (item is null) return false;
        if (!_queuesBySession.TryGetValue(item.SessionId, out var state)) return false;

        var index = state.Items.IndexOf(item);
        if (index < 0) return false;

        var existingDraftText = Text.Trim();
        var existingDraftAttachments = PendingAttachments.ToArray();
        var existingDraftReasoning = SelectedReasoningLevel;
        var hasExistingDraft = existingDraftText.Length > 0 || existingDraftAttachments.Length > 0;

        state.Items.RemoveAt(index);
        if (hasExistingDraft)
        {
            var displaced = new QueuedMessageViewModel(
                item.SessionId,
                existingDraftText,
                existingDraftAttachments,
                existingDraftReasoning);
            state.Items.Insert(index, displaced);
        }

        if (state.Items.Count == 0)
        {
            state.IsPaused = false;
            state.PauseReason = null;
            _queuesBySession.Remove(item.SessionId);
        }
        else
        {
            RefreshOrderIndices(state.Items);
        }

        if (IsActiveQueueSession(item.SessionId))
        {
            SyncActiveQueueProjection();
        }

        Text = item.Text;
        PendingAttachments.Clear();
        foreach (var attachment in item.CloneAttachments())
        {
            PendingAttachments.Add(attachment);
        }
        RaiseAttachmentState();
        RestoreReasoningLevel(item.ReasoningLevel);
        CaretMoveRequested?.Invoke(Text.Length);
        return true;
    }

    /// <summary>Inserts a generated prompt snippet into the Composer and moves caret/focus to its end.</summary>
    public void InsertPromptAndFocus(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        var snippet = prompt.Trim();
        Text = string.IsNullOrWhiteSpace(Text)
            ? snippet
            : Text.TrimEnd() + "\n\n" + snippet;
        CaretMoveRequested?.Invoke(Text.Length);
    }

    /// <summary>Clear all queued items for <paramref name="sessionId"/> (or the active session).</summary>
    public int ClearQueue(string? sessionId = null)
    {
        var target = !string.IsNullOrWhiteSpace(sessionId) ? sessionId : ResolveActiveQueueSessionId();
        if (string.IsNullOrWhiteSpace(target)) return 0;
        if (!_queuesBySession.TryGetValue(target, out var state)) return 0;

        var count = state.Items.Count;
        _queuesBySession.Remove(target);

        if (IsActiveQueueSession(target))
        {
            SyncActiveQueueProjection();
        }

        return count;
    }

    /// <summary>Remove any stored queue state for a deleted or closed session.</summary>
    public void RemoveSessionQueue(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var removed = _queuesBySession.Remove(sessionId);
        if (removed && IsActiveQueueSession(sessionId))
        {
            SyncActiveQueueProjection();
        }
    }

    private bool IsActiveQueueSession(string sessionId)
    {
        var active = ResolveActiveQueueSessionId();
        return !string.IsNullOrWhiteSpace(active) &&
               string.Equals(active, sessionId, StringComparison.Ordinal);
    }

    private static void RefreshOrderIndices(List<QueuedMessageViewModel> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            items[i].OrderIndex = i + 1;
        }
    }

    private void SyncActiveQueueProjection()
    {
        var active = ResolveActiveQueueSessionId();
        QueuedMessages.Clear();

        if (!string.IsNullOrWhiteSpace(active) && _queuesBySession.TryGetValue(active, out var state))
        {
            RefreshOrderIndices(state.Items);
            foreach (var item in state.Items)
            {
                QueuedMessages.Add(item);
            }
            IsQueuePaused = state.IsPaused;
            QueuePauseReason = state.PauseReason;
        }
        else
        {
            IsQueuePaused = false;
            QueuePauseReason = null;
        }

        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueuedMessages));
        OnPropertyChanged(nameof(QueueHeaderLabel));
        OnPropertyChanged(nameof(ShowQueuePausedBadge));
        OnPropertyChanged(nameof(QueuePausedLabel));
    }

    /// <summary>Command used by the Send button; no-ops while composing.</summary>
    [RelayCommand]
    private void Send()
    {
        if (!TryTake(out var text)) return;
        SendRequested?.Invoke(text);
    }

    /// <summary>Returns false (and leaves the text untouched) during IME composition.</summary>
    public bool TryTake(out string text)
    {
        text = string.Empty;
        if (!CanSend) return false;

        text = Text.Trim();
        if (text.Length == 0 && !HasAttachments) return false;

        Text = string.Empty;
        return true;
    }

    public void AddAttachment(AttachmentRefDto attachment)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        PendingAttachments.Add(attachment);
        RaiseAttachmentState();
    }

    public void RemoveAttachment(AttachmentRefDto? attachment)
    {
        if (attachment is null) return;
        if (PendingAttachments.Remove(attachment)) RaiseAttachmentState();
    }

    public void ClearAttachments()
    {
        if (PendingAttachments.Count == 0) return;
        PendingAttachments.Clear();
        RaiseAttachmentState();
    }

    private void RaiseAttachmentState()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(AttachmentCount));
        OnPropertyChanged(nameof(CanSend));
    }

    public void Clear()
    {
        Text = string.Empty;
        ClearAttachments();
        ClearPrediction();
    }

    public void InsertNewline()
    {
        if (Text.Length >= MaxLength) return;
        Text += Environment.NewLine;
    }

    // ── inline completion (`/` slash commands, `@` mentions) ────────────────────────────────

    private int EffectiveCaretIndex =>
        _caretIndex >= 0 ? Math.Min(_caretIndex, Text.Length) : Text.Length;

    /// <summary>Parse the token at the current caret and ask the shell for candidates (or close the list).</summary>
    private void UpdateCompletion()
    {
        if (_suppressCompletion) return;
        if (!ComposerCompletion.TryParse(Text, EffectiveCaretIndex, out var request) || IsComposing)
        {
            DismissCandidates();
            return;
        }

        CompletionRequested?.Invoke(request);
    }

    /// <summary>Replace the inline list with a fresh result set. Keeps the first row selected.</summary>
    public void SetCandidates(ComposerCompletionKind kind,
        IEnumerable<ComposerCandidateViewModel> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var previous = SelectedCandidate?.InsertText;
        Candidates.Clear();
        foreach (var candidate in candidates) Candidates.Add(candidate);
        CandidateTitle = kind == ComposerCompletionKind.Slash ? "斜杠命令" : "@ 引用";
        IsCandidateListOpen = Candidates.Count > 0;
        OnPropertyChanged(nameof(HasCandidates));
        var restored = previous is null
            ? null
            : Candidates.FirstOrDefault(candidate =>
                string.Equals(candidate.InsertText, previous, StringComparison.Ordinal));
        SelectedCandidate = restored ?? Candidates.FirstOrDefault();
    }

    public void DismissCandidates()
    {
        if (!IsCandidateListOpen && Candidates.Count == 0) return;
        IsCandidateListOpen = false;
        Candidates.Clear();
        SelectedCandidate = null;
        OnPropertyChanged(nameof(HasCandidates));
        CompletionDismissed?.Invoke();
    }

    /// <summary>Up (-1) / Down (+1) inside the inline list; wraps at both ends.</summary>
    public void MoveCandidateSelection(int delta)
    {
        if (Candidates.Count == 0) return;
        var index = SelectedCandidate is null ? -1 : Candidates.IndexOf(SelectedCandidate);
        var next = index + delta;
        if (next < 0) next = Candidates.Count - 1;
        if (next >= Candidates.Count) next = 0;
        SelectedCandidate = Candidates[next];
    }

    /// <summary>Click-to-accept a specific candidate row from the inline completion list.</summary>
    [RelayCommand]
    public void AcceptCandidate(ComposerCandidateViewModel? candidate) =>
        TryAcceptCandidate(candidate);

    /// <summary>Select and accept <paramref name="candidate"/> if it is in the active candidate list.</summary>
    public bool TryAcceptCandidate(ComposerCandidateViewModel? candidate)
    {
        if (candidate is null || !HasCandidates || !Candidates.Contains(candidate)) return false;
        SelectedCandidate = candidate;
        return TryAcceptSelectedCandidate();
    }

    /// <summary>
    /// Insert the selected candidate's text in place of the active token at the caret. Returns
    /// false when there is nothing to accept (the caller then handles the key normally).
    /// </summary>
    public bool TryAcceptSelectedCandidate()
    {
        if (!HasCandidates || SelectedCandidate is not { } candidate) return false;
        if (!ComposerCompletion.TryParse(Text, EffectiveCaretIndex, out var request)) return false;

        var insert = string.IsNullOrEmpty(candidate.InsertText)
            ? candidate.Label
            : candidate.InsertText!;
        var head = Text[..request.Start];
        var tailStart = Math.Min(request.Start + request.Length, Text.Length);
        var tail = Text[tailStart..];
        var needsTrailingSpace = !insert.EndsWith(' ') && (tail.Length == 0 || !char.IsWhiteSpace(tail[0]));
        var inserted = needsTrailingSpace ? insert + " " : insert;
        var combined = head + inserted + tail;
        var clamped = combined.Length > MaxLength ? combined[..MaxLength] : combined;
        var nextCaret = Math.Min(head.Length + inserted.Length, clamped.Length);
        DismissCandidates();
        _suppressCompletion = true;
        try
        {
            if (_caretIndex >= 0) _caretIndex = nextCaret;
            Text = clamped;
        }
        finally
        {
            _suppressCompletion = false;
        }
        CaretMoveRequested?.Invoke(nextCaret);
        return true;
    }

    /// <summary>Close the list without touching the text (Esc).</summary>
    public bool TryDismissCandidates()
    {
        if (!IsCandidateListOpen) return false;
        DismissCandidates();
        return true;
    }
}

public enum ComposerCompletionKind
{
    /// <summary>`/` at the start of a line: the agent's slash-command catalog.</summary>
    Slash,

    /// <summary>`@` anywhere after whitespace: workspace files, skills and plugins.</summary>
    Mention,
}

/// <summary>One inline candidate row. Bound directly by the composer's inline panel.</summary>
public sealed partial class ComposerCandidateViewModel : ObservableObject
{
    public ComposerCandidateViewModel(string kind, string label, string? description,
        string? insertText)
    {
        Kind = kind;
        Label = label;
        Description = description ?? string.Empty;
        InsertText = insertText;
    }

    /// <summary>`file` | `skill` | `plugin` | `pluginItem` | `command`.</summary>
    public string Kind { get; }

    public string Label { get; }

    public string Description { get; }

    public string? InsertText { get; }

    public string KindLabel => Kind switch
    {
        "file" => "文件",
        "skill" => "技能",
        "plugin" => "插件",
        "pluginItem" => "插件条目",
        "command" => "命令",
        _ => Kind,
    };

    public string HintLabel => string.IsNullOrWhiteSpace(Description)
        ? InsertText ?? string.Empty
        : Description;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>What the shell should query after the composer sees a `/`/`@` token.</summary>
public readonly record struct ComposerCompletionRequest(
    ComposerCompletionKind Kind,
    string Query,
    int Start,
    int Length);

/// <summary>
/// Trailing-token parser for composer completion. Rules (mirroring the desktop composer):
/// <list type="bullet">
/// <item>`/` only starts a command when it is the first character of the text or follows a newline,
/// and the token contains no whitespace (so a path like <c>a/b</c> never opens the command list);</item>
/// <item>`@` must follow the start or whitespace and the token contains no whitespace;</item>
/// <item>completion always applies to the token at the end of the text (the composer has no caret
/// API in the view model, and the view only asks after typing).</item>
/// </list>
/// </summary>
public static class ComposerCompletion
{
    public static bool TryParse(string text, out ComposerCompletionRequest request) =>
        TryParse(text, text?.Length ?? 0, out request);

    public static bool TryParse(string text, int caretIndex, out ComposerCompletionRequest request)
    {
        request = default;
        if (string.IsNullOrEmpty(text)) return false;

        var caret = Math.Clamp(caretIndex, 0, text.Length);
        var start = 0;
        for (var i = caret - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(text[i])) continue;
            start = i + 1;
            break;
        }

        // Caret must sit inside or at the end of a non-empty token (at least after the sigil).
        if (caret <= start) return false;

        var end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;

        var sigil = text[start];
        var query = text[(start + 1)..caret];
        var tokenLength = end - start;
        if (sigil == '/')
        {
            // Only line-leading command tokens, and never the second slash of a path/URL.
            var lineStart = start == 0 || text[start - 1] == '\n' || text[start - 1] == '\r';
            if (!lineStart) return false;
            request = new ComposerCompletionRequest(ComposerCompletionKind.Slash,
                query, start, tokenLength);
            return true;
        }

        if (sigil == '@')
        {
            request = new ComposerCompletionRequest(ComposerCompletionKind.Mention,
                query, start, tokenLength);
            return true;
        }

        return false;
    }
}

/// <summary>One selectable reasoning effort option inside the composer reasoning popover.</summary>
public sealed partial class ReasoningLevelOptionViewModel(string level, string label, string description) : ObservableObject
{
    public string Level { get; } = level;

    public string Label { get; } = label;

    public string Description { get; } = description;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}
