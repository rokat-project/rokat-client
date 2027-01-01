using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Files;

internal enum CatalogAction
{
    CreateFolder,
    Rename,
    Move,
    Delete
}

/// <summary>Edits one catalog entry or folder and owns the submit and confirmation state.</summary>
public sealed partial class CatalogEditorViewModel : ObservableObject, IDisposable
{
    private readonly CatalogAction _action;
    private readonly Func<CatalogAction, string, CatalogDestination?, CancellationToken, Task<TextValue>> _submit;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _isFolder;
    private readonly string _originalName;
    private bool _disposed;

    internal CatalogEditorViewModel(CatalogAction action, string name, bool isFolder, CatalogDestination? destination,
        IReadOnlyList<CatalogDestination> destinations, TextValue description,
        Func<CatalogAction, string, CatalogDestination?, CancellationToken, Task<TextValue>> submit,
        bool deleteBlocked = false)
    {
        _action = action;
        _submit = submit;
        _isFolder = isFolder;
        _originalName = name;
        IsDeleteBlocked = action == CatalogAction.Delete && isFolder && deleteBlocked;
        _nameLimit = isFolder ? 128 : 255;
        Name = name;
        Destination = destination;
        Destinations = destinations;
        Description = description;
    }

    public event Action? Closed;

    public bool IsCreatingFolder => _action == CatalogAction.CreateFolder;
    public bool IsRenaming => _action == CatalogAction.Rename;
    public bool IsMoving => _action == CatalogAction.Move;
    public bool HasUnavailableDestinations => IsMoving && Destinations.Any(item => item.IsUnavailable);
    public bool IsDeleting => _action == CatalogAction.Delete;
    public bool IsDeleteBlocked { get; }
    public TextValue CancelLabel => TextValue.Resource(IsDeleteBlocked ? "UiClose" : "Cancel");
    public int RenameSelectionLength => BaseNameLength(_originalName, _isFolder);
    public bool HasExtensionWarning => IsRenaming && !_isFolder &&
        !string.Equals(Extension(_originalName), Extension(Name ?? string.Empty), StringComparison.OrdinalIgnoreCase);

    private static string Extension(string name)
    {
        var start = BaseNameLength(name, false);
        return start == name.Length ? string.Empty : name[start..];
    }

    internal static int BaseNameLength(string name, bool isFolder)
    {
        var dot = name.LastIndexOf('.');
        return !isFolder && dot > 0 && dot < name.Length - 1 ? dot : name.Length;
    }
    public TextValue Description { get; }
    public IReadOnlyList<CatalogDestination> Destinations { get; }

    public TextValue Title => TextValue.Resource(_action switch
    {
        CatalogAction.CreateFolder => "UiCreateFolder",
        CatalogAction.Rename => "UiRename",
        CatalogAction.Move => "UiMove",
        CatalogAction.Delete when IsDeleteBlocked => "CatalogFolderNotEmpty",
        _ => "UiDeleteItem"
    });

    public TextValue SubmitText => TextValue.Resource(_action switch
    {
        CatalogAction.CreateFolder => "UiCreate",
        CatalogAction.Move => "UiMove",
        CatalogAction.Delete => "UiDelete",
        _ => "UiSave"
    });

    private readonly int _nameLimit;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NameError), nameof(HasNameError), nameof(HasExtensionWarning))]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial string Name { get; set; }

    public TextValue NameError
    {
        get
        {
            if ((!IsCreatingFolder && !IsRenaming) || string.IsNullOrEmpty(Name)) return string.Empty;
            var name = Name.Trim();
            if (name.Length == 0) return TextValue.Resource("CatalogNameRequired");
            if (name.Length > _nameLimit) return TextValue.Resource("UiCharacterLimit", _nameLimit);
            if (name is "." or "..") return TextValue.Resource("CatalogNameReserved");
            return name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl)
                ? TextValue.Resource("CatalogNameInvalidCharacters")
                : string.Empty;
        }
    }

    public bool HasNameError => !TextValue.IsEmpty(NameError);

    partial void OnNameChanged(string value) => ErrorText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand))]
    public partial CatalogDestination? Destination { get; set; }

    [ObservableProperty] public partial TextValue ErrorText { get; private set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitCommand), nameof(CancelCommand))]
    public partial bool Busy { get; private set; }

    private bool CanSubmit()
    {
        return !_disposed && !Busy && !IsDeleteBlocked && (IsDeleting || !string.IsNullOrWhiteSpace(Name) && !HasNameError) &&
               (!IsMoving || Destination is { IsUnavailable: false });
    }

    private bool CanCancel()
    {
        return !_disposed && !Busy;
    }

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private async Task SubmitAsync()
    {
        if (!CanSubmit()) return;
        Busy = true;
        ErrorText = string.Empty;
        var token = _lifetime.Token;
        try
        {
            var error = await _submit(_action, Name, Destination, token);
            if (token.IsCancellationRequested) return;
            ErrorText = error;
            if (TextValue.IsEmpty(error)) Closed?.Invoke();
        }
        finally
        {
            if (!_disposed) Busy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        Closed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        Closed = null;
    }
}
