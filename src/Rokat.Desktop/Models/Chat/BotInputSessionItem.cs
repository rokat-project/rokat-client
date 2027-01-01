using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Owns one private native form or addressed reply draft and freezes uncertain submissions for idempotent retry.</summary>
public sealed partial class BotInputSessionItem : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();

    internal BotChatAttempt Attempt { get; }
    internal BotInteractionDto Interaction { get; private set; }
    internal BotInteractionSubmitRequest? FrozenRequest { get; set; }
    internal string PresentationSignature { get; }
    private ViewModels.Chat.TextChatViewModel Owner { get; }
    internal CancellationToken LifetimeToken => _lifetime.Token;
    public IReadOnlyList<BotInputFieldItem> Fields { get; }
    public bool IsPrompt => Interaction.Prompt is not null;
    public string Title => Interaction.Form?.Title ?? Strings.Get("BotAddressedReply");
    public string PromptText => Interaction.Prompt?.Text ?? string.Empty;
    public string Placeholder => Interaction.Prompt?.Placeholder ?? string.Empty;

    public string SubmitLabel => Interaction.Form?.SubmitLabel ??
                                 Strings.Get(IsPrompt ? "BotSendAddressedReply" : "BotSubmitForm");

    public string AddressLabel =>
        string.Format(Strings.Culture, Strings.Get("BotInputAddress"), Interaction.BotDisplayName);

    [ObservableProperty] public partial string ReplyText { get; set; } = string.Empty;
    [ObservableProperty] public partial string Error { get; internal set; } = string.Empty;
    private bool _disposed;
    private bool _inputReleased;
    [ObservableProperty] public partial bool Available { get; private set; } = true;
    [ObservableProperty] public partial bool AllowFilePublication { get; set; }
    [ObservableProperty] public partial bool AllowInputPublication { get; set; }

    public bool Sending
    {
        get;
        internal set
        {
            if (SetProperty(ref field, value)) RefreshAvailability();
        }
    }

    public bool CanEdit => Available && !Sending && FrozenRequest is null;
    public bool CanSubmit => Available && !Sending && (FrozenRequest is not null || !HasFiles || AllowFileTransfer);
    public bool HasFiles => Fields.Any(input => input.Files.Count > 0);

    public bool AllowFileTransfer
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            if (!value) AllowFilePublication = false;
            OnPropertyChanged(nameof(CanSubmit));
        }
    }

    public IAsyncRelayCommand SubmitCommand { get; }
    public IAsyncRelayCommand CancelCommand { get; }

    internal BotInputSessionItem(ViewModels.Chat.TextChatViewModel owner, BotChatAttempt attempt,
        BotInteractionDto interaction)
    {
        Owner = owner;
        Attempt = attempt;
        Interaction = interaction;
        PresentationSignature = System.Text.Json.JsonSerializer.Serialize(
            new BotInputPresentationFingerprint(interaction.Form, interaction.Prompt),
            RokatDesktopJsonContext.Default.BotInputPresentationFingerprint);
        Fields = owner.CreateBotFormFields(interaction);
        foreach (var field in Fields) field.Changed = OnFieldsChanged;
        SubmitCommand = new AsyncRelayCommand(() => owner.SubmitBotInputAsync(this));
        CancelCommand = new AsyncRelayCommand(() => attempt.Row.CancelBotCommand.ExecuteAsync(null));
    }

    private void OnFieldsChanged()
    {
        Error = string.Empty;
        OnPropertyChanged(nameof(HasFiles));
        OnPropertyChanged(nameof(CanSubmit));
    }

    internal void Update(BotInteractionDto interaction)
    {
        Interaction = interaction;
        RefreshAvailability();
    }

    public void RefreshAvailability() => RefreshAvailability(forceRefresh: true);

    internal void PollAvailability() => RefreshAvailability(forceRefresh: false);

    private void RefreshAvailability(bool forceRefresh)
    {
        var available = !_disposed && Owner.IsBotInputCurrent(this) && Interaction.ExpiresAt > Owner.BotServerNow;
        if (forceRefresh || Available != available)
        {
            Available = available;
            if (!_inputReleased)
                foreach (var field in Fields) field.Enabled = CanEdit;
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanSubmit));
        }

        if (!_disposed && !Sending && Interaction.ExpiresAt <= Owner.BotServerNow) ReleaseInput();
        if (!available && !_disposed) Error = Strings.Get("BotInputExpired");
    }

    private void ReleaseInput()
    {
        if (_inputReleased) return;
        _inputReleased = true;
        foreach (var field in Fields)
        {
            field.Changed = null;
            field.Dispose();
        }
        ReplyText = string.Empty;
        AllowFileTransfer = AllowFilePublication = AllowInputPublication = false;
        FrozenRequest = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        ReleaseInput();
        RefreshAvailability();
    }
}
