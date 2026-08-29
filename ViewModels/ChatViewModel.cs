using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LocalCodingIntelligence.Models;
using LocalCodingIntelligence.Services;
using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence.ViewModels;

public partial class ChatMessageViewModel : ObservableObject
{
    [ObservableProperty] private string _content = string.Empty;
    public ChatRole Role { get; }
    public bool IsUser => Role == ChatRole.User;
    public bool IsAssistant => Role == ChatRole.Assistant;
    public bool IsStatus { get; }
    public string? StepKind { get; }

    public string RoleLabel => IsStatus ? string.Empty : Role switch
    {
        ChatRole.User => "You",
        ChatRole.Assistant => "Assistant",
        _ => Role.ToString()
    };

    /// <summary>Short uppercase label shown as a chip on a workflow-step line.</summary>
    public string StepLabel => StepKind switch
    {
        "prompt" => "PROMPT",
        "retrieval" => "RETRIEVE",
        "model-call" => "MODEL",
        "model-said" => "MODEL",
        "tool" => "TOOL",
        "observation" => "RESULT",
        "final" => "FINAL",
        "error" => "ERROR",
        _ => "STEP"
    };

    public ChatMessageViewModel(ChatRole role, string content, bool isStatus = false, string? stepKind = null)
    {
        Role = role;
        _content = content;
        IsStatus = isStatus;
        StepKind = stepKind;
    }
}

public partial class ChatViewModel : ObservableObject
{
    private readonly IChatOrchestrator _orchestrator;
    private readonly IChatStore _chatStore;
    private readonly IFoundryLocalService _foundry;
    private readonly IRepositoryService _repo;
    private readonly ISettingsService _settings;
    private readonly IPromptTraceLogger _trace;
    private readonly ILogger<ChatViewModel> _logger;

    private CancellationTokenSource? _cts;

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _input = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    private bool _isBusy;

    [ObservableProperty] private string _status = string.Empty;

    /// <summary>Provider for the currently active document path (set by MainViewModel).</summary>
    public Func<string?>? ActiveDocumentPathProvider { get; set; }

    public ChatViewModel(
        IChatOrchestrator orchestrator,
        IChatStore chatStore,
        IFoundryLocalService foundry,
        IRepositoryService repo,
        ISettingsService settings,
        IPromptTraceLogger trace,
        ILogger<ChatViewModel> logger)
    {
        _orchestrator = orchestrator;
        _chatStore = chatStore;
        _foundry = foundry;
        _repo = repo;
        _settings = settings;
        _trace = trace;
        _logger = logger;
    }

    public void LoadFromStore()
    {
        Messages.Clear();
        foreach (var m in _chatStore.Session.Messages.Where(m => !m.IsTransient))
            Messages.Add(new ChatMessageViewModel(m.Role, m.Content));
        // Repo just changed -> re-evaluate whether a prompt can be sent.
        SendCommand.NotifyCanExecuteChanged();
    }

    private bool CanSend() => !IsBusy && !string.IsNullOrWhiteSpace(Input) && _repo.Current is not null;

    private string? RepoDisplayName()
    {
        var root = _repo.Current?.RootPath;
        return string.IsNullOrEmpty(root)
            ? null
            : Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var userText = Input.Trim();
        if (string.IsNullOrEmpty(userText)) return;

        Input = string.Empty;
        IsBusy = true;

        Messages.Add(new ChatMessageViewModel(ChatRole.User, userText));
        _chatStore.Session.Messages.Add(new ChatMessage
        {
            Role = ChatRole.User,
            Content = userText,
            TokenEstimate = ChatMessage.EstimateTokens(userText)
        });

        _cts = new CancellationTokenSource();
        int genChars = 0;
        _trace.BeginTurn(RepoDisplayName(), _foundry.ActiveModel?.Alias, _foundry.DeviceLabel, userText);
        try
        {
            // Workflow steps stream in as their own lines; the final answer is added last.
            var answer = await _orchestrator.RunTurnAsync(
                userText,
                ActiveDocumentPathProvider?.Invoke(),
                token => Dispatch(() =>
                {
                    genChars += token.Length;
                    Status = $"Model generating... ({genChars} chars)";
                }),
                step =>
                {
                    _trace.Step(step.Kind, step.Text);
                    Dispatch(() =>
                    {
                        if (step.Kind == "model-call") genChars = 0;
                        Status = step.Text;
                        Messages.Add(new ChatMessageViewModel(
                            ChatRole.Assistant, step.Text, isStatus: true, stepKind: step.Kind));
                    });
                },
                _cts.Token);

            Status = string.Empty;
            Messages.Add(new ChatMessageViewModel(ChatRole.Assistant, answer));
            _trace.EndTurn("answered", answer);

            _chatStore.Session.Messages.Add(new ChatMessage
            {
                Role = ChatRole.Assistant,
                Content = answer,
                TokenEstimate = ChatMessage.EstimateTokens(answer)
            });

            await MaybeCompactAsync();
            await SaveAsync();
        }
        catch (OperationCanceledException)
        {
            Messages.Add(new ChatMessageViewModel(ChatRole.Assistant, "_(stopped)_"));
            _trace.EndTurn("stopped", string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Chat turn failed.");
            Messages.Add(new ChatMessageViewModel(ChatRole.Assistant, $"Error: {ex.Message}"));
            _trace.EndTurn("error", ex.Message);
        }
        finally
        {
            Status = string.Empty;
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private bool CanStop() => IsBusy;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _cts?.Cancel();

    [RelayCommand]
    private async Task NewConversationAsync()
    {
        if (_repo.Current is null) return;
        _chatStore.StartNew(_repo.Current.RepoId);
        Messages.Clear();
        await SaveAsync();
    }

    [RelayCommand]
    private async Task CompactAsync() => await MaybeCompactAsync(force: true);

    private async Task MaybeCompactAsync(bool force = false)
    {
        var session = _chatStore.Session;
        int budget = (int)(_settings.Defaults.ContextWindowTokens * _settings.Defaults.CompactionThresholdRatio);
        if (!force && session.TotalTokenEstimate < budget) return;
        if (session.Messages.Count <= 4) return;

        try
        {
            var toSummarize = session.Messages.Take(session.Messages.Count - 4).ToList();
            var transcript = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(session.RollingSummary))
                transcript.AppendLine("Previous summary:\n" + session.RollingSummary);
            foreach (var m in toSummarize)
                transcript.AppendLine($"{m.Role}: {m.Content}");

            var summaryPrompt = new List<ChatMessage>
            {
                new() { Role = ChatRole.System,
                    Content = "Summarize the following conversation concisely, preserving key facts, "
                        + "decisions, file paths, and unresolved tasks. Output only the summary." },
                new() { Role = ChatRole.User, Content = transcript.ToString() }
            };

            var sb = new StringBuilder();
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await foreach (var token in _foundry.StreamChatAsync(summaryPrompt, cts.Token))
                sb.Append(token);

            session.RollingSummary = sb.ToString().Trim();
            session.Messages.RemoveRange(0, toSummarize.Count);
            await SaveAsync();
            Dispatch(LoadFromStore);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Compaction failed.");
        }
    }

    private async Task SaveAsync()
    {
        if (_repo.Current is not null)
            await _chatStore.SaveAsync(_repo.Current.RepoId);
    }

    private static void Dispatch(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher.CheckAccess() ?? true) action();
        else app.Dispatcher.Invoke(action);
    }
}
